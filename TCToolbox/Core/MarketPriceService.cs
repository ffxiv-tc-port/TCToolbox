using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Utility;
using Item = Lumina.Excel.Sheets.Item;

namespace TCToolbox.Core;

/// <summary>
/// 對其他插件開放的唯讀批量查價（前綴 <c>TCToolbox.Market.</c>）：回快取裡的家世界行情，缺的排進背景批次向 Universalis 聚合端點查。
/// </summary>
/// <remarks>
/// 🔴 外部網站紅線：只走 Universalis 聚合端點、一次最多 100 件、快取 6 小時、每小時最多 60 個請求、同件不重複送；網址只有世界與道具編號。
/// 🔴 端點不擋呼叫端：只在 <see cref="MarketPriceBook"/> 的鎖內查表，HTTP 一律在背景；「還在查」回 <see cref="MarketPriceState.Pending"/>，下次呼叫再拿。
/// 背景工作跑在執行緒池，不碰 Dalamud 服務（<c>Svc.Log</c> 是 Serilog，執行緒安全）、不呼叫別的插件。
/// </remarks>
internal sealed class MarketPriceService : IDisposable
{
    public const int ApiVersion = 1;
    private const string Prefix = "TCToolbox.Market.";
    private const string LogPrefix = "[MarketPriceIpc]";
    private const int DebounceMs = 250;
    private const int PaceMs = 300;
    private const int HttpTimeoutSeconds = 20;
    private const int ResponseSizeLimitBytes = 8 * 1024 * 1024;
    private const int MaxIdsPerCall = 500;

    private readonly MarketPriceBook book = new();
    private readonly HttpClient http;
    private readonly List<Action> unregister = [];
    private readonly object marketableGate = new();
    private readonly Dictionary<uint, bool> marketable = [];
    private CancellationTokenSource? cts = new();
    private int running;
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
        var tokenSource = cts;
        if (tokenSource == null) return;
        if (Interlocked.CompareExchange(ref running, 1, 0) != 0) return;
        var token = tokenSource.Token;
        _ = Task.Run(() => RunLoop(token), token);
    }

    private async Task RunLoop(CancellationToken token)
    {
        try
        {
            while (true)
            {
                await Task.Delay(DebounceMs, token).ConfigureAwait(false);
                if (!book.TryTakeBatch(out var world, out var items))
                {
                    Interlocked.Exchange(ref running, 0);
                    // 放手之後才有人排進來的話，由這裡接手（對方的 Wake 看到 running=1 已經放棄）。
                    if (book.QueuedCount == 0 || Interlocked.CompareExchange(ref running, 1, 0) != 0) return;
                    continue;
                }

                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                if (!book.TryConsumeBudget(now, out var retryAt))
                {
                    book.Requeue(world, items);
                    var waitMs = Math.Clamp(retryAt - now, 1_000, MarketPriceBook.BudgetWindowMs);
                    Svc.Log.Information($"{LogPrefix} 一小時內已送 {MarketPriceBook.MaxRequestsPerHour} 個查價請求，暫停 {waitMs / 1000} 秒；佇列 {book.QueuedCount} 件");
                    await Task.Delay(TimeSpan.FromMilliseconds(waitMs), token).ConfigureAwait(false);
                    continue;
                }

                await FetchBatch(world, items, token).ConfigureAwait(false);
                await Task.Delay(PaceMs, token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException && token.IsCancellationRequested)
        {
            // 卸載途中，不是錯誤。
        }
        catch (Exception ex)
        {
            Svc.Log.Information($"{LogPrefix} 背景查價中斷：{ex.GetType().Name} {ex.Message}");
            Interlocked.Exchange(ref running, 0);
        }
    }

    private async Task FetchBatch(uint world, uint[] items, CancellationToken token)
    {
        var url = $"https://universalis.app/api/v2/aggregated/{world}/{string.Join(',', items)}";
        var sw = Stopwatch.StartNew();
        IReadOnlyDictionary<uint, MarketPriceRecord>? parsed = null;
        string? error;
        try
        {
            var (payload, fetchError) = await UniversalisRetry.GetAsync(
                http, url, LogPrefix, $"世界 {world}，{items.Length} 件", token).ConfigureAwait(false);
            error = fetchError;
            if (payload != null)
            {
                if (MarketPriceBook.TryParseAggregated(payload, world, out var dict)) parsed = dict;
                else error = "回應形狀不對";
            }
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            // 一定要走到 Complete：不然這批永遠標在路上，呼叫端永遠拿到「還在查」。
            error = $"{ex.GetType().Name}：{ex.Message}";
        }
        finally
        {
            sw.Stop();
        }

        var (withData, noData) = book.Complete(world, items, parsed, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        Svc.Log.Information(parsed != null
            ? $"{LogPrefix} Universalis 查價：世界 {world}，{items.Length} 件，耗時 {sw.ElapsedMilliseconds} ms，有資料 {withData} 件、沒資料 {noData} 件；佇列剩 {book.QueuedCount} 件"
            : $"{LogPrefix} Universalis 查價失敗：世界 {world}，{items.Length} 件，耗時 {sw.ElapsedMilliseconds} ms（{error ?? "未知錯誤"}），{MarketPriceBook.FailedRetryMs / 60_000} 分鐘後才重查這幾件");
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
