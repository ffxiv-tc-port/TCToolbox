using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace TCToolbox.Core;

/// <summary><see cref="TcMarketPrice.State"/> 的值。跨插件契約：只能新增，不能改既有數字的意思。</summary>
public static class MarketPriceState
{
    /// <summary>還在查（已排進批次或正在送）；下次呼叫再問。</summary>
    public const int Pending = 0;

    /// <summary>有資料。個別價格欄仍可能是 null（本世界沒掛單或沒成交）。</summary>
    public const int Ok = 1;

    /// <summary>查過了，Universalis 對本世界沒有這件的任何資料。</summary>
    public const int NoData = 2;

    /// <summary>最近一次查詢失敗（網路／HTTP），冷卻後會自動重查。</summary>
    public const int Failed = 3;

    /// <summary>遊戲資料標明不能交易或不能上市場；永遠不查。</summary>
    public const int NotMarketable = 4;

    /// <summary>現在查不了（例如角色沒登入、家世界不明）。</summary>
    public const int Unavailable = 5;
}

/// <summary>
/// <c>TCToolbox.Market.GetPrices</c> 每件道具的回傳值。
/// </summary>
/// <remarks>
/// 🔴🔴 成員名是跨插件契約：呼叫端宣告成員名逐字相同的鏡像型別，Dalamud 走 JSON 轉換。
/// 改名＝對方那一欄靜默變 null／0；要改型別就換新端點名。
/// 價格欄 null＝不知道或沒有，不是 0 Gil；時間欄 0＝不知道。
/// </remarks>
public sealed class TcMarketPrice
{
    public uint ItemId { get; set; }

    /// <summary>見 <see cref="MarketPriceState"/>。</summary>
    public int State { get; set; }

    /// <summary>這份價格屬於哪個世界（呼叫當下角色的家世界）；0＝不明。</summary>
    public uint WorldId { get; set; }

    /// <summary>本世界普通品最低掛單單價。</summary>
    public double? MinListingNq { get; set; }

    /// <summary>本世界普通品近期成交均價（Universalis 依近期成交紀錄算）。</summary>
    public double? AverageSaleNq { get; set; }

    /// <summary>本世界普通品每日成交件數。</summary>
    public double? DailySaleVelocityNq { get; set; }

    public double? MinListingHq { get; set; }

    public double? AverageSaleHq { get; set; }

    /// <summary>本世界最近一筆成交的時間（普通品與高品質取較新者，Unix 毫秒）。</summary>
    public long LastSaleAtUnixMs { get; set; }

    /// <summary>本世界這件道具最後一次有人上傳市場資料（Unix 毫秒）。台服資料普遍偏舊，呼叫端要看這欄。</summary>
    public long UploadedAtUnixMs { get; set; }

    /// <summary>TCToolbox 向 Universalis 查到這份資料的時間（Unix 毫秒）。</summary>
    public long FetchedAtUnixMs { get; set; }
}

/// <summary>聚合端點某件道具在某世界的完整行情（普通品＋高品質）。</summary>
public readonly record struct MarketPriceRecord(
    double? MinListingNq,
    double? AverageSaleNq,
    double? DailySaleVelocityNq,
    double? MinListingHq,
    double? AverageSaleHq,
    long LastSaleAtUnixMs,
    long UploadedAtUnixMs)
{
    public bool HasAnyData =>
        MinListingNq != null || AverageSaleNq != null || MinListingHq != null || AverageSaleHq != null
        || LastSaleAtUnixMs > 0 || UploadedAtUnixMs > 0;
}

/// <summary>查價快取存檔的一件（世界, 道具）。只有世界與道具編號、行情與時間，不含角色資料。</summary>
public sealed class MarketPriceSnapshotEntry
{
    public uint World { get; set; }
    public uint Item { get; set; }
    public MarketPriceRecord? Data { get; set; }
    public bool NoData { get; set; }
    public bool LastFailed { get; set; }
    public long FetchedAtMs { get; set; }
    public long RetryAtMs { get; set; }
}

/// <summary>查價快取與每小時額度的存檔內容（插件重載後接續用）。</summary>
public sealed class MarketPriceSnapshot
{
    public const int CurrentVersion = 1;

    public int Version { get; set; } = CurrentVersion;
    public List<MarketPriceSnapshotEntry> Entries { get; set; } = [];

    /// <summary>滾動一小時內每個已送請求的時間（Unix 毫秒）。</summary>
    public List<long> RequestTimes { get; set; } = [];
}

/// <summary>
/// 查價 IPC 的快取與排程表（純邏輯，不碰 Dalamud；離線探針直接編譯本檔）。
/// </summary>
/// <remarks>
/// 契約：所有公開方法可從任何執行緒呼叫，全部在同一把鎖內完成，鎖內不做 I/O、不寫 log。
/// 每件（世界, 道具）同時最多一份在排隊或在路上；有舊資料時先回舊資料再背景更新。
/// </remarks>
public sealed class MarketPriceBook
{
    public const int BatchSize = 100;
    public const long FreshMs = 6 * 3_600_000L;
    public const long NoDataRecheckMs = 24 * 3_600_000L;
    public const long FailedRetryMs = 10 * 60_000L;
    public const int MaxQueued = 1000;
    public const int MaxRequestsPerHour = 60;
    public const long BudgetWindowMs = 3_600_000L;

    private sealed class Entry
    {
        public MarketPriceRecord? Data;
        public bool NoData;
        public bool LastFailed;
        public long FetchedAtMs;
        public long RetryAtMs;
        public bool Queued;
        public bool InFlight;
    }

    private readonly object gate = new();
    private readonly Dictionary<(uint World, uint Item), Entry> entries = [];
    private readonly LinkedList<(uint World, uint Item)> queue = new();
    private readonly Queue<long> requestTimes = new();

    public int QueuedCount
    {
        get { lock (gate) return queue.Count; }
    }

    /// <summary>查快取；缺的或過期的排進佇列。</summary>
    /// <param name="isMarketable">道具能不能上市場；false 的不排、回 <see cref="MarketPriceState.NotMarketable"/>。在鎖外先算好傳進來。</param>
    /// <param name="queuedAny">這次呼叫有沒有新排進佇列（呼叫端據此喚醒背景工作）。</param>
    public TcMarketPrice[] Lookup(uint worldId, IReadOnlyList<uint> itemIds, IReadOnlyList<bool> isMarketable, long nowMs, out bool queuedAny)
    {
        queuedAny = false;
        var result = new TcMarketPrice[itemIds.Count];
        lock (gate)
        {
            for (var i = 0; i < itemIds.Count; i++)
            {
                var itemId = itemIds[i];
                var r = new TcMarketPrice { ItemId = itemId, WorldId = worldId };
                result[i] = r;

                if (worldId == 0)
                {
                    r.State = MarketPriceState.Unavailable;
                    continue;
                }

                if (itemId == 0 || !isMarketable[i])
                {
                    r.State = MarketPriceState.NotMarketable;
                    continue;
                }

                var key = (worldId, itemId);
                if (!entries.TryGetValue(key, out var e))
                {
                    e = new Entry();
                    entries[key] = e;
                }

                if (NeedsQuery(e, nowMs) && TryEnqueue(key, e))
                    queuedAny = true;

                Fill(r, e);
            }
        }

        return result;
    }

    private static bool NeedsQuery(Entry e, long nowMs)
    {
        if (e.Queued || e.InFlight) return false;
        if (nowMs < e.RetryAtMs) return false;
        if (e.FetchedAtMs == 0) return true;
        var age = nowMs - e.FetchedAtMs;
        return e.NoData ? age > NoDataRecheckMs : age > FreshMs;
    }

    private bool TryEnqueue((uint, uint) key, Entry e)
    {
        if (queue.Count >= MaxQueued) return false;
        e.Queued = true;
        queue.AddLast(key);
        return true;
    }

    private static void Fill(TcMarketPrice r, Entry e)
    {
        r.FetchedAtUnixMs = e.FetchedAtMs;
        if (e.Data is { } d)
        {
            r.State = MarketPriceState.Ok;
            r.MinListingNq = d.MinListingNq;
            r.AverageSaleNq = d.AverageSaleNq;
            r.DailySaleVelocityNq = d.DailySaleVelocityNq;
            r.MinListingHq = d.MinListingHq;
            r.AverageSaleHq = d.AverageSaleHq;
            r.LastSaleAtUnixMs = d.LastSaleAtUnixMs;
            r.UploadedAtUnixMs = d.UploadedAtUnixMs;
            return;
        }

        if (e.NoData)
            r.State = MarketPriceState.NoData;
        else if (e.LastFailed && !e.Queued && !e.InFlight)
            r.State = MarketPriceState.Failed;
        else
            r.State = MarketPriceState.Pending;
    }

    /// <summary>取出下一批（同一世界、最多 <see cref="BatchSize"/> 件），標成在路上；佇列空回 false。</summary>
    public bool TryTakeBatch(out uint worldId, out uint[] itemIds)
    {
        lock (gate)
        {
            worldId = 0;
            itemIds = [];
            if (queue.Count == 0) return false;

            worldId = queue.First!.Value.World;
            var taken = new List<uint>(Math.Min(BatchSize, queue.Count));
            var node = queue.First;
            while (node != null && taken.Count < BatchSize)
            {
                var next = node.Next;
                if (node.Value.World == worldId)
                {
                    var e = entries[node.Value];
                    e.Queued = false;
                    e.InFlight = true;
                    taken.Add(node.Value.Item);
                    queue.Remove(node);
                }

                node = next;
            }

            itemIds = [.. taken];
            return true;
        }
    }

    /// <summary>把一批放回佇列前端（例如額度用完、這一輪不送）。</summary>
    public void Requeue(uint worldId, IReadOnlyList<uint> itemIds)
    {
        lock (gate)
        {
            for (var i = itemIds.Count - 1; i >= 0; i--)
            {
                var key = (worldId, itemIds[i]);
                if (!entries.TryGetValue(key, out var e)) continue;
                e.InFlight = false;
                e.Queued = true;
                queue.AddFirst(key);
            }
        }
    }

    /// <summary>一批查完（成功或失敗）寫回快取。</summary>
    /// <param name="parsed">成功時解析到的道具；失敗時傳 null。</param>
    /// <returns>（有資料件數, 沒資料件數）。</returns>
    public (int WithData, int NoData) Complete(uint worldId, IReadOnlyList<uint> itemIds,
                                               IReadOnlyDictionary<uint, MarketPriceRecord>? parsed, long nowMs)
    {
        var withData = 0;
        var noData = 0;
        lock (gate)
        {
            foreach (var itemId in itemIds)
            {
                if (!entries.TryGetValue((worldId, itemId), out var e)) continue;
                e.InFlight = false;

                if (parsed == null)
                {
                    e.LastFailed = true;
                    e.RetryAtMs = nowMs + FailedRetryMs;
                    continue;
                }

                e.LastFailed = false;
                e.RetryAtMs = 0;
                e.FetchedAtMs = nowMs;
                if (parsed.TryGetValue(itemId, out var rec) && rec.HasAnyData)
                {
                    e.Data = rec;
                    e.NoData = false;
                    withData++;
                }
                else
                {
                    e.Data = null;
                    e.NoData = true;
                    noData++;
                }
            }
        }

        return (withData, noData);
    }

    /// <summary>
    /// 一批查完寫回（樞紐版）：<paramref name="parsed"/> 有的照行情、<paramref name="notListed"/> 有的算沒資料，
    /// 兩邊都沒有的算這次沒查到（失敗冷卻 <see cref="FailedRetryMs"/>），不當成沒資料。
    /// </summary>
    /// <param name="fetchedAt">每件資料實際取得的時間（從共用表拿的要用表裡的時間）；沒列的用 <paramref name="nowMs"/>。</param>
    /// <returns>（有資料件數, 沒資料件數, 沒查到件數）。</returns>
    public (int WithData, int NoData, int Missing) CompleteResponse(
        uint worldId, IReadOnlyList<uint> itemIds, IReadOnlyDictionary<uint, MarketPriceRecord> parsed,
        IReadOnlyCollection<uint> notListed, long nowMs, IReadOnlyDictionary<uint, long>? fetchedAt = null)
    {
        var withData = 0;
        var noData = 0;
        var missing = 0;
        lock (gate)
        {
            foreach (var itemId in itemIds)
            {
                if (!entries.TryGetValue((worldId, itemId), out var e)) continue;
                e.InFlight = false;

                var hasRecord = parsed.TryGetValue(itemId, out var rec);
                if (!hasRecord && !notListed.Contains(itemId))
                {
                    e.LastFailed = true;
                    e.RetryAtMs = nowMs + FailedRetryMs;
                    missing++;
                    continue;
                }

                e.LastFailed = false;
                e.RetryAtMs = 0;
                e.FetchedAtMs = fetchedAt != null && fetchedAt.TryGetValue(itemId, out var at) ? Math.Min(at, nowMs) : nowMs;
                if (hasRecord && rec.HasAnyData)
                {
                    e.Data = rec;
                    e.NoData = false;
                    withData++;
                }
                else
                {
                    e.Data = null;
                    e.NoData = true;
                    noData++;
                }
            }
        }

        return (withData, noData, missing);
    }

    /// <summary>送一個請求前先扣額度；滾動一小時內超過 <see cref="MaxRequestsPerHour"/> 回 false 並給出可再送的時間。</summary>
    public bool TryConsumeBudget(long nowMs, out long retryAtMs)
    {
        lock (gate)
        {
            while (requestTimes.Count > 0 && nowMs - requestTimes.Peek() >= BudgetWindowMs)
                requestTimes.Dequeue();

            if (requestTimes.Count >= MaxRequestsPerHour)
            {
                retryAtMs = requestTimes.Peek() + BudgetWindowMs;
                return false;
            }

            requestTimes.Enqueue(nowMs);
            retryAtMs = 0;
            return true;
        }
    }

    /// <summary>還在新鮮期的才值得留：有查到的 <see cref="FreshMs"/>、沒資料的 <see cref="NoDataRecheckMs"/>、失敗冷卻還沒到期的。</summary>
    private static bool WorthKeeping(bool noData, long fetchedAtMs, long retryAtMs, long nowMs)
    {
        // 時鐘倒退時「未來」的時間戳會一直被當成新鮮，留一分鐘誤差以外的一律丟。
        if (fetchedAtMs > nowMs + 60_000 || retryAtMs > nowMs + FailedRetryMs + 60_000) return false;
        if (retryAtMs > nowMs) return true;
        return fetchedAtMs > 0 && nowMs - fetchedAtMs <= (noData ? NoDataRecheckMs : FreshMs);
    }

    /// <summary>匯出還在新鮮期的快取與這一小時的請求時間。佇列與在路上的狀態不匯出（重載後照常重查）。</summary>
    public MarketPriceSnapshot ExportSnapshot(long nowMs)
    {
        var snapshot = new MarketPriceSnapshot();
        lock (gate)
        {
            foreach (var (key, e) in entries)
            {
                if (!WorthKeeping(e.NoData, e.FetchedAtMs, e.RetryAtMs, nowMs)) continue;
                snapshot.Entries.Add(new MarketPriceSnapshotEntry
                {
                    World = key.World,
                    Item = key.Item,
                    Data = e.Data,
                    NoData = e.NoData,
                    LastFailed = e.LastFailed,
                    FetchedAtMs = e.FetchedAtMs,
                    RetryAtMs = e.RetryAtMs,
                });
            }

            foreach (var t in requestTimes)
            {
                if (nowMs - t < BudgetWindowMs) snapshot.RequestTimes.Add(t);
            }
        }

        return snapshot;
    }

    /// <summary>讀回存檔：照同一套新鮮期規則挑，已在表裡的（世界, 道具）不蓋掉。</summary>
    /// <returns>（讀回件數, 讀回的請求數）。</returns>
    public (int Entries, int Requests) ImportSnapshot(MarketPriceSnapshot snapshot, long nowMs)
    {
        if (snapshot.Version != MarketPriceSnapshot.CurrentVersion) return (0, 0);

        var imported = 0;
        var times = new List<long>();
        foreach (var t in snapshot.RequestTimes)
        {
            if (t <= nowMs && nowMs - t < BudgetWindowMs) times.Add(t);
        }

        times.Sort();
        lock (gate)
        {
            foreach (var s in snapshot.Entries)
            {
                if (s == null || s.World == 0 || s.Item == 0) continue;
                if (!WorthKeeping(s.NoData, s.FetchedAtMs, s.RetryAtMs, nowMs)) continue;
                if (entries.ContainsKey((s.World, s.Item))) continue;
                entries[(s.World, s.Item)] = new Entry
                {
                    Data = s.Data,
                    NoData = s.NoData,
                    LastFailed = s.LastFailed,
                    FetchedAtMs = s.FetchedAtMs,
                    RetryAtMs = s.RetryAtMs,
                };
                imported++;
            }

            var merged = new List<long>(requestTimes);
            merged.AddRange(times);
            merged.Sort();
            requestTimes.Clear();
            foreach (var t in merged) requestTimes.Enqueue(t);
        }

        return (imported, times.Count);
    }

    /// <summary>解析 Universalis <c>/api/v2/aggregated/{世界}/{道具…}</c>，取該世界的普通品與高品質。</summary>
    /// <param name="items">回應裡有出現的道具（含本世界全空的，<see cref="MarketPriceRecord.HasAnyData"/> 為 false）。</param>
    /// <returns>false＝回應形狀不對。</returns>
    public static bool TryParseAggregated(ReadOnlySpan<byte> utf8, uint worldId, out Dictionary<uint, MarketPriceRecord> items)
    {
        items = [];
        if (!UniversalisAgg.TryParse(utf8, out var results, out _)) return false;
        foreach (var e in results) items[e.ItemId] = Project(e.Raw, worldId);
        return true;
    }

    /// <summary>原始 result 元素 → 本世界的普通品與高品質行情；元素壞了回全空（＝沒資料）。</summary>
    public static MarketPriceRecord Project(byte[] raw, uint worldId) =>
        UniversalisAgg.Project(raw, r =>
        {
            r.TryGetProperty("nq", out var nq);
            r.TryGetProperty("hq", out var hq);
            var lastSale = Math.Max(WorldLong(nq, "recentPurchase", "timestamp"), WorldLong(hq, "recentPurchase", "timestamp"));
            return new MarketPriceRecord(
                WorldPositive(nq, "minListing", "price"),
                WorldPositive(nq, "averageSalePrice", "price"),
                WorldPositive(nq, "dailySaleVelocity", "quantity"),
                WorldPositive(hq, "minListing", "price"),
                WorldPositive(hq, "averageSalePrice", "price"),
                lastSale,
                UniversalisAgg.WorldUploadTime(r, worldId));
        }, default);

    private static double? WorldPositive(JsonElement quality, string group, string field) =>
        UniversalisAgg.TryWorld(quality, group, field, out var v) && v.TryGetDouble(out var d) && double.IsFinite(d) && d > 0 ? d : null;

    private static long WorldLong(JsonElement quality, string group, string field) =>
        UniversalisAgg.TryWorld(quality, group, field, out var v) && v.TryGetInt64(out var l) && l > 0 ? l : 0;
}
