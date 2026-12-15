using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TCToolbox.Core;

// 本檔假設與契約（跨插件 IPC 的處理函式，名稱與型別見 UniversalisHubIpc）：
// - 每個 Ipc* 方法整段 try/catch、永不擲例外：Dalamud 不替提供端接例外，擲出去就落到呼叫端。
// - 呼叫端那條執行緒上只做便宜的事：查表（鎖內只搬參考）、組 JSON、把發布本文放進有上限的佇列；
//   解析與寫表在本插件自己的背景工作（同時只有一條）。
// - 不寫逐次 log、不用共用節流器、不用執行緒區域儲存；統計只用 Interlocked 與一把小鎖，每小時彙總一行。
internal sealed partial class UniversalisHub
{
    public const int ApiVersionValue = 1;
    public const int MaxPublishQueued = 64;
    public const long MaxPublishQueuedChars = 16L * 1024 * 1024;
    public const long PublishSkewMs = 10 * 60_000L;

    private sealed record PublishItem(uint World, uint[] Ids, int Status, string? Body, long FetchedAtMs, string Caller);

    private sealed class CallerStats
    {
        public int Batches;
        public int Savable;
        public int FullHits;
        public int Other, Self, Unknown, EmptyExpired, NotListed, FullOther, FullSavable;
    }

    private const long DefaultCallerMaxAgeMs = 60 * 60_000L;

    /// <summary>呼叫者宣告的新鮮期（量測「先問表能省幾件」用，不影響行為）；沒列的用 60 分鐘。</summary>
    private static readonly Dictionary<string, long> CallerMaxAgeMs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["PriceInsight"] = 90 * 60_000L,
        ["Marketbuddy"] = 30 * 60_000L,
        ["InventoryTools"] = DefaultCallerMaxAgeMs,
    };

    /// <summary>
    /// 呼叫者對「空結果」只信多久；沒列的同上表。PriceInsight 空結果 10 分鐘就重查；
    /// Marketbuddy 的「查不到」也是 30 分鐘；InventoryTools 不分空結果，同它的新鮮期。
    /// </summary>
    private static readonly Dictionary<string, long> CallerEmptyMaxAgeMs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["PriceInsight"] = 10 * 60_000L,
        ["Marketbuddy"] = 30 * 60_000L,
        ["InventoryTools"] = DefaultCallerMaxAgeMs,
    };

    private const int MaxDistinctCallers = 8;
    private const string OtherCaller = "其他";

    private readonly object publishGate = new();
    private readonly Queue<PublishItem> publishQueue = new();
    private readonly Dictionary<string, CallerStats> callerStats = new(StringComparer.OrdinalIgnoreCase);
    private long publishQueuedChars;
    private int publishRunning;
    private int publishDropped, publishBadBody, peekItems, peekHits, handlerErrors;

    /// <summary>測試用：背景處理完一份發布後呼叫。</summary>
    internal Action? AfterPublishForTest { get; set; }

    public int IpcApiVersion() => ApiVersionValue;

    /// <summary><c>Agg.Peek.v1</c>：只查表，不連網、不排隊、不扣額度。</summary>
    public string IpcPeek(uint worldId, uint[]? itemIds, long maxAgeMs, string? caller)
    {
        var now = 0L;
        try
        {
            now = Clock();
            var ids = itemIds ?? [];
            var (json, hits) = worldId == 0 ? Table.BuildPeek(0, [], 0, now) : Table.BuildPeek(worldId, ids, maxAgeMs, now);
            Interlocked.Add(ref peekItems, Math.Min(ids.Length, UniversalisAgg.MaxItemsPerRequest));
            Interlocked.Add(ref peekHits, hits);
            return json;
        }
        catch (Exception ex)
        {
            Interlocked.Increment(ref handlerErrors);
            try
            {
                return UniversalisAggTable.BuildPeekError(worldId, now, ex.GetType().Name);
            }
            catch
            {
                return "{\"results\":[],\"failedItems\":[],\"tc\":{\"v\":1,\"error\":\"internal\"}}";
            }
        }
    }

    /// <summary>
    /// <c>Agg.Publish.v1</c>：消費端把自己抓到的 aggregated/{世界} 回應交進來。只收 200（完整本文）與單件的 400；
    /// 其他狀態碼回 false 並算一次健康回報。
    /// </summary>
    public bool IpcPublish(uint worldId, uint[]? requestedIds, int httpStatus, string? body, long fetchedAtUnixMs, string? caller)
    {
        try
        {
            if (Volatile.Read(ref disposed) != 0 || worldId == 0 || requestedIds is not { Length: > 0 }
                || requestedIds.Length > UniversalisAgg.MaxItemsPerRequest)
                return false;

            switch (httpStatus)
            {
                case 200:
                    if (string.IsNullOrEmpty(body)) return false;
                    Health.Report(UniversalisHealth.OutcomeSuccess, 0, Clock());
                    break;
                case 400:
                    if (requestedIds.Length != 1) return false;
                    body = null;
                    break;
                default:
                    if (httpStatus == 429) Health.Report(UniversalisHealth.OutcomeRateLimited, 0, Clock());
                    else if (httpStatus is 0 or 408 or >= 500) Health.Report(UniversalisHealth.OutcomeTransient, 0, Clock());
                    return false;
            }

            var chars = body?.Length ?? 0;
            var item = new PublishItem(worldId, (uint[])requestedIds.Clone(), httpStatus, body, fetchedAtUnixMs, NormalizeCaller(caller));
            lock (publishGate)
            {
                if (publishQueue.Count >= MaxPublishQueued || publishQueuedChars + chars > MaxPublishQueuedChars)
                {
                    Interlocked.Increment(ref publishDropped);
                    return false;
                }

                publishQueue.Enqueue(item);
                publishQueuedChars += chars;
            }

            WakePublishWorker();
            return true;
        }
        catch
        {
            Interlocked.Increment(ref handlerErrors);
            return false;
        }
    }

    /// <summary><c>Health.v1</c>：背景要暫停到的 Unix 毫秒；0＝健康。</summary>
    public long IpcHealth()
    {
        try
        {
            return Health.PausedUntil(Clock());
        }
        catch
        {
            Interlocked.Increment(ref handlerErrors);
            return 0;
        }
    }

    /// <summary><c>Health.Report.v1</c>：outcome 0 成功、1 暫時性失敗（5xx／逾時／連線斷）、2 是 429。</summary>
    public bool IpcHealthReport(int outcome, int retryAfterSec, string? caller)
    {
        try
        {
            return Volatile.Read(ref disposed) == 0 && Health.Report(outcome, retryAfterSec, Clock());
        }
        catch
        {
            Interlocked.Increment(ref handlerErrors);
            return false;
        }
    }

    private static string NormalizeCaller(string? caller)
    {
        var c = caller?.Trim() ?? string.Empty;
        if (c.Length == 0) return OtherCaller;
        foreach (var known in CallerMaxAgeMs.Keys)
        {
            if (known.Equals(c, StringComparison.OrdinalIgnoreCase)) return known;
        }

        return c.Length > 32 ? c[..32] : c;
    }

    private void WakePublishWorker()
    {
        if (Interlocked.CompareExchange(ref publishRunning, 1, 0) != 0) return;
        var token = cts.Token;
        _ = Task.Run(() =>
        {
            // 執行緒池上的工作：整段包住，漏出例外＝遊戲結束。
            try
            {
                while (!token.IsCancellationRequested)
                {
                    PublishItem? item;
                    lock (publishGate)
                    {
                        if (!publishQueue.TryDequeue(out item))
                        {
                            Interlocked.Exchange(ref publishRunning, 0);
                            return;
                        }

                        publishQueuedChars -= item.Body?.Length ?? 0;
                    }

                    try
                    {
                        ProcessPublish(item);
                    }
                    catch
                    {
                        Interlocked.Increment(ref handlerErrors);
                    }

                    AfterPublishForTest?.Invoke();
                }
            }
            catch
            {
                Interlocked.Increment(ref handlerErrors);
            }
            finally
            {
                // 卸載中斷或例外離開時也放手；放手後才排進來的由下一次 Wake 接手。
                Interlocked.Exchange(ref publishRunning, 0);
                bool more;
                lock (publishGate) more = publishQueue.Count > 0;
                if (more && !token.IsCancellationRequested) WakePublishWorker();
            }
        }, token);
    }

    private void ProcessPublish(PublishItem item)
    {
        var now = Clock();
        var at = Math.Clamp(item.FetchedAtMs, now - PublishSkewMs, now);
        var maxAge = CallerMaxAgeMs.TryGetValue(item.Caller, out var m) ? m : DefaultCallerMaxAgeMs;
        var emptyMaxAge = CallerEmptyMaxAgeMs.TryGetValue(item.Caller, out var e) ? e : maxAge;
        var split = Table.CountFreshBySource(item.World, item.Ids, item.Caller, maxAge, emptyMaxAge, now);
        lock (publishGate)
        {
            var key = callerStats.ContainsKey(item.Caller) || callerStats.Count < MaxDistinctCallers ? item.Caller : OtherCaller;
            if (!callerStats.TryGetValue(key, out var s)) callerStats[key] = s = new CallerStats();
            s.Batches++;
            s.Savable += split.Fresh;
            if (split.Fresh == item.Ids.Length) s.FullHits++;
            s.Other += split.Other;
            s.Self += split.Self;
            s.Unknown += split.Unknown;
            s.EmptyExpired += split.EmptyExpired;
            s.NotListed += split.NotListed;
            if (split.AllOther) s.FullOther++;
            if (split.AllSavable) s.FullSavable++;
        }

        if (item.Status == 400)
        {
            RecordNotListed(item.World, item.Ids[0], at, item.Caller);
            return;
        }

        if (!RecordAggregated(item.World, item.Ids, Encoding.UTF8.GetBytes(item.Body!), at, out _, out _, item.Caller))
            Interlocked.Increment(ref publishBadBody);
    }

    /// <summary>小時行的跨插件那一段（<c>Mid</c>）與行尾的可省拆分（<c>Tail</c>）；整段沒有動靜兩個都回 null。</summary>
    /// <remarks>
    /// 拆分欄位：別人＋自己＋不明＋空結果過期＝同一呼叫者前段的「可省」件數（一致性錨點）。
    /// 「整批可省 別人」只算整批都由別的插件寫入且未過期的批；「含自己與不明」是上界。
    /// </remarks>
    private (string? Mid, string? Tail) TakeExternalStats()
    {
        List<(string Caller, CallerStats S)> callers;
        lock (publishGate)
        {
            callers = callerStats.Select(kv => (kv.Key, kv.Value)).OrderBy(x => x.Key, StringComparer.Ordinal).ToList();
            callerStats.Clear();
        }

        var pItems = Interlocked.Exchange(ref peekItems, 0);
        var pHits = Interlocked.Exchange(ref peekHits, 0);
        var dropped = Interlocked.Exchange(ref publishDropped, 0);
        var bad = Interlocked.Exchange(ref publishBadBody, 0);
        var errors = Interlocked.Exchange(ref handlerErrors, 0);
        if (callers.Count == 0 && pItems == 0 && dropped + bad + errors == 0) return (null, null);

        var sb = new StringBuilder("；收到發布 ");
        sb.Append(callers.Count == 0
            ? "0 批"
            : string.Join("、", callers.Select(c => $"{c.Caller} {c.S.Batches} 批（可省 {c.S.Savable} 件、整批可省 {c.S.FullHits} 批）")));
        sb.Append($"；Peek {pItems} 件命中 {pHits}；發布佇列丟棄 {dropped}");
        if (bad > 0) sb.Append($"；發布本文讀不懂 {bad}");
        if (errors > 0) sb.Append($"；IPC 處理例外 {errors}");

        string? tail = null;
        if (callers.Count > 0)
        {
            tail = "；可省拆分 " + string.Join("、", callers.Select(c =>
                $"{c.Caller}（別人 {c.S.Other}／自己 {c.S.Self}／不明 {c.S.Unknown} 件、空結果過期 {c.S.EmptyExpired} 件、其中不在清單 {c.S.NotListed} 件；"
                + $"整批可省 別人 {c.S.FullOther}／含自己與不明 {c.S.FullSavable} 批）"));
        }

        return (sb.ToString(), tail);
    }
}
