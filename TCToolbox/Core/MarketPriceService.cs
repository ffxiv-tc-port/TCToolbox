using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Threading;
using Dalamud.Utility;
using Item = Lumina.Excel.Sheets.Item;

namespace TCToolbox.Core;

/// <summary>
/// 對其他插件開放的唯讀批量查價（前綴 <c>TCToolbox.Market.</c>）：回快取裡的家世界行情，缺的排進背景批次向 Universalis 聚合端點查。
/// </summary>
/// <remarks>
/// 🔴 外部網站紅線：只走 Universalis 聚合端點、一次最多 100 件、快取 6 小時、每小時最多 60 個請求、同件不重複送；網址只有世界與道具編號。
/// 🔴 端點不擋呼叫端：只在 <see cref="MarketPriceBook"/> 的鎖內查表，HTTP 一律在背景；「還在查」回 <see cref="MarketPriceState.Pending"/>，下次呼叫再拿。
/// 背景批次在 <see cref="MarketPriceFetcher"/>（執行緒池，不碰 Dalamud 服務、不呼叫別的插件）。
/// </remarks>
internal sealed class MarketPriceService : IDisposable
{
    public const int ApiVersion = 1;
    private const string Prefix = "TCToolbox.Market.";
    private const string LogPrefix = "[MarketPriceIpc]";
    private const int HttpTimeoutSeconds = 20;
    private const int ResponseSizeLimitBytes = 8 * 1024 * 1024;
    private const int MaxIdsPerCall = 500;

    private readonly MarketPriceBook book = new();
    private readonly HttpClient http;
    private readonly MarketPriceFetcher fetcher;
    private readonly MarketPriceStore store;
    private readonly List<Action> unregister = [];
    private readonly object marketableGate = new();
    private readonly Dictionary<uint, bool> marketable = [];
    private CancellationTokenSource? cts = new();
    private uint lastHomeWorld;

    public MarketPriceService()
    {
        http = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(HttpTimeoutSeconds),
            MaxResponseContentBufferSize = ResponseSizeLimitBytes,
        };

        // 與 UniversalisPrices／UniversalisAggregated 同一個 User-Agent：沒有 User-Agent 的請求 Universalis 回 403。
        http.DefaultRequestHeaders.UserAgent.ParseAdd("TCToolbox/1.0 (+https://github.com/ffxiv-tc-port/TCToolbox)");
        // 建構子不在框架執行緒上（插件建構子跑在另開的執行緒），讀一個小檔可以；存檔只在背景批次。
        store = new MarketPriceStore(Path.Combine(Svc.PluginInterface.GetPluginConfigDirectory(), "MarketPriceCache", "prices.json"));
        var (entries, requests) = store.Load(book, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        if (entries > 0 || requests > 0)
            Svc.Log.Information($"{LogPrefix} 接續上次載入的查價快取 {entries} 件、這一小時已送 {requests} 個請求");
        fetcher = new MarketPriceFetcher(book, http,
            persist: () => store.Save(book, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));

        var version = Svc.PluginInterface.GetIpcProvider<int>(Prefix + "ApiVersion");
        version.RegisterFunc(() => ApiVersion);
        unregister.Add(version.UnregisterFunc);

        var get = Svc.PluginInterface.GetIpcProvider<uint[], TcMarketPrice[]>(Prefix + "GetPrices");
        get.RegisterFunc(GetPrices);
        unregister.Add(get.UnregisterFunc);
    }

    /// <summary>
    /// <c>TCToolbox.Market.GetPrices</c>：每件道具一筆，順序與輸入相同；超過 <see cref="MaxIdsPerCall"/> 件的部分回
    /// <see cref="MarketPriceState.Unavailable"/>。道具 ID 先照遊戲規則去掉 HQ／收藏品旗標再查（回傳的 ItemId 是去旗標後的），高品質行情在 <c>*Hq</c> 欄；事件道具回不能上市場。
    /// </summary>
    private TcMarketPrice[] GetPrices(uint[]? itemIds)
    {
        if (itemIds == null || itemIds.Length == 0 || cts == null) return [];

        var world = ResolveHomeWorld();
        var count = Math.Min(itemIds.Length, MaxIdsPerCall);
        if (count < itemIds.Length && Throttle.Pass("MarketPriceIpc-Oversize", 3_600_000))
            Svc.Log.Information($"{LogPrefix} 一次要了 {itemIds.Length} 件，超過上限 {MaxIdsPerCall} 件；後面 {itemIds.Length - count} 件回「現在查不了」，不會去查（這一行每小時最多一次）");
        var ids = new uint[count];
        var flags = new bool[count];
        for (var i = 0; i < count; i++)
        {
            ids[i] = ItemUtil.GetBaseId(itemIds[i]).ItemId;
            flags[i] = IsMarketable(ids[i]);
        }

        var found = book.Lookup(world, ids, flags, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), out var queuedAny);
        if (queuedAny) Wake();

        if (count == itemIds.Length) return found;

        var all = new TcMarketPrice[itemIds.Length];
        Array.Copy(found, all, count);
        for (var i = count; i < itemIds.Length; i++)
            all[i] = new TcMarketPrice { ItemId = ItemUtil.GetBaseId(itemIds[i]).ItemId, WorldId = world, State = MarketPriceState.Unavailable };
        return all;
    }

    /// <summary>家世界只在主執行緒上讀；別的執行緒用上一次讀到的值（從沒讀過＝0＝Unavailable）。</summary>
    private uint ResolveHomeWorld()
    {
        if (!Svc.Framework.IsInFrameworkUpdateThread) return Volatile.Read(ref lastHomeWorld);

        var world = Svc.PlayerState.IsLoaded ? Svc.PlayerState.HomeWorld.RowId : 0;
        Volatile.Write(ref lastHomeWorld, world);
        return world;
    }

    private bool IsMarketable(uint itemId)
    {
        lock (marketableGate)
        {
            if (marketable.TryGetValue(itemId, out var known)) return known;
        }

        var ok = itemId != 0
                 && Svc.Data.GetExcelSheet<Item>().TryGetRow(itemId, out var row)
                 && !row.IsUntradable
                 && row.ItemSearchCategory.RowId != 0;

        lock (marketableGate) marketable[itemId] = ok;
        return ok;
    }

    private void Wake()
    {
        if (cts is { } tokenSource) fetcher.Wake(tokenSource.Token);
    }

    public void Dispose()
    {
        foreach (var action in unregister)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                Svc.Log.Error(ex, $"{LogPrefix} 取消註冊 IPC 端點時發生例外");
            }
        }

        unregister.Clear();
        Interlocked.Exchange(ref cts, null)?.Cancel();
        http.Dispose();
    }
}
