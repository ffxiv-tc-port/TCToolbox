using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace TCToolbox.Core;

/// <summary>樞紐的兩個通道。</summary>
public enum UniversalisLane
{
    /// <summary>ICE 經 <c>TCToolbox.Market.GetPrices</c> 的背景查價：每小時上限在 <see cref="MarketPriceBook"/>，健康暫停時不送。</summary>
    Background = 0,

    /// <summary>使用者按下去的查價（探險收益、換 World 面板）：永遠先送、自己的每小時上限、不受健康暫停影響。</summary>
    Interactive = 1,
}

/// <summary>滾動一小時的請求額度。任何執行緒可呼叫（自帶鎖、鎖內不做 I/O）。</summary>
internal sealed class RollingBudget(int limit)
{
    public const long WindowMs = 3_600_000L;

    private readonly object gate = new();
    private readonly Queue<long> times = new();

    public int Limit { get; } = limit;

    public bool TryConsume(long nowMs, out long retryAtMs)
    {
        lock (gate)
        {
            Drop(nowMs);
            if (times.Count >= Limit)
            {
                retryAtMs = times.Peek() + WindowMs;
                return false;
            }

            times.Enqueue(nowMs);
            retryAtMs = 0;
            return true;
        }
    }

    /// <summary>額度用完時可再送的時間；還有額度回 0。</summary>
    public long RetryAt(long nowMs)
    {
        lock (gate)
        {
            Drop(nowMs);
            return times.Count >= Limit ? times.Peek() + WindowMs : 0;
        }
    }

    public List<long> Export(long nowMs)
    {
        lock (gate)
        {
            Drop(nowMs);
            return [.. times];
        }
    }

    /// <returns>讀回幾筆（未來的、一小時前的不收）。</returns>
    public int Import(IEnumerable<long> stamps, long nowMs)
    {
        var keep = new List<long>();
        foreach (var t in stamps)
        {
            if (t <= nowMs && nowMs - t < WindowMs) keep.Add(t);
        }

        lock (gate)
        {
            keep.AddRange(times);
            keep.Sort();
            times.Clear();
            foreach (var t in keep) times.Enqueue(t);
            return keep.Count;
        }
    }

    private void Drop(long nowMs)
    {
        while (times.Count > 0 && (nowMs - times.Peek() >= WindowMs || times.Peek() > nowMs + 60_000)) times.Dequeue();
    }
}

internal sealed class UniversalisHubOptions
{
    /// <summary>共用表與互動額度的存檔資料夾；null＝不存檔（探針）。</summary>
    public string? StateDir { get; init; }

    /// <summary>自己的請求結果要不要算進健康狀態（關掉只給舊探針用）。</summary>
    public bool TrackHealth { get; init; } = true;

    /// <summary>每分鐘檢查一次要不要吐小時行；探針關掉、自己呼叫 <see cref="UniversalisHub.FlushHourly"/>。</summary>
    public bool HourlyTimer { get; init; } = true;
}

/// <summary>
/// TCToolbox 對 Universalis 的唯一出口：一個 HttpClient、同時一個請求、任兩個 GET 至少隔 <see cref="PaceMs"/>，
/// 互動通道永遠先送；aggregated 結果寫進共用表（<see cref="Table"/>）。
/// </summary>
/// <remarks>
/// 只碰 <c>Svc.Log</c>，不呼叫別的插件；時鐘與等待可注入，離線探針直接編本檔。
/// 🔴 每次 GET（含重試）都先扣所屬通道的額度：互動在這裡扣 <see cref="InteractiveBudget"/>，背景由呼叫端傳 mayAttempt。
/// 🔴 等待互動的背景請求只等「互動工作做完」，互動工作是使用者按的、有限次數，不會永遠擋住背景。
/// </remarks>
internal sealed partial class UniversalisHub : IDisposable
{
    public const int PaceMs = 300;
    public const int InteractivePerHour = 240;
    public const long TableSaveIntervalMs = 120_000;
    public const string UserAgent = "TCToolbox/1.0 (+https://github.com/ffxiv-tc-port/TCToolbox)";
    private const int HttpTimeoutSeconds = 20;
    private const int ResponseSizeLimitBytes = 8 * 1024 * 1024;
    private const string LogPrefix = "[UniversalisHub]";

    /// <summary>TCToolbox 自己送的請求在共用表裡的寫入者名字。</summary>
    public const string SelfWriter = "TCToolbox";

    private sealed class Waiter(UniversalisLane lane)
    {
        public readonly UniversalisLane Lane = lane;
        public readonly TaskCompletionSource Tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly bool ownsHttp;
    private readonly UniversalisHubOptions options;
    private readonly object gate = new();
    private readonly LinkedList<Waiter> waiters = new();
    private readonly CancellationTokenSource cts = new();
    private readonly Timer? hourlyTimer;
    private bool busy;
    private int interactiveDemand;
    private long lastGetAtMs = long.MinValue / 2;

    private int bgSent, bgRetries, iaSent, iaRetries;
    private long windowStartMs;
    private int tableSaveScheduled;
    private long lastTableSaveMs = long.MinValue / 2;
    private int savedTableVersion;
    private int saveFailLogged;
    private int disposed;
    private int tableSaves;
    private long tableSaveAllocBytes;

    public UniversalisHub(HttpClient? http = null, Func<long>? clock = null,
                          Func<TimeSpan, CancellationToken, Task>? delay = null, UniversalisHubOptions? options = null)
    {
        this.options = options ?? new UniversalisHubOptions();
        Clock = clock ?? (static () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        Delay = delay ?? Task.Delay;
        if (http == null)
        {
            http = new HttpClient { Timeout = TimeSpan.FromSeconds(HttpTimeoutSeconds), MaxResponseContentBufferSize = ResponseSizeLimitBytes };
            // 沒有 User-Agent 的請求 Universalis 回 403。
            http.DefaultRequestHeaders.UserAgent.ParseAdd(UserAgent);
            ownsHttp = true;
        }

        Http = http;
        windowStartMs = Clock();
        if (this.options.HourlyTimer)
            hourlyTimer = new Timer(OnHourlyTimer, null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    public Func<long> Clock { get; }

    public Func<TimeSpan, CancellationToken, Task> Delay { get; }

    public HttpClient Http { get; }

    public UniversalisAggTable Table { get; } = new();

    public UniversalisHealth Health { get; } = new();

    public RollingBudget InteractiveBudget { get; } = new(InteractivePerHour);

    /// <summary>背景要暫停到的時間（Unix 毫秒）；0＝健康。</summary>
    public long BackgroundPausedUntil() => Health.PausedUntil(Clock());

    /// <summary>給使用者看的「本小時手動查價已達上限，N 分後可再查」；還有額度回 null。</summary>
    public string? InteractiveBlockedText()
    {
        var now = Clock();
        var at = InteractiveBudget.RetryAt(now);
        return at == 0 ? null : $"本小時手動查價已達上限，{Math.Max(1, (at - now + 59_999) / 60_000)} 分後可再查";
    }

    /// <summary>標記一段互動工作（例如探險收益一輪多個批次）：期間背景請求不取號。</summary>
    public IDisposable BeginInteractive()
    {
        lock (gate) interactiveDemand++;
        return new DemandScope(this);
    }

    private sealed class DemandScope(UniversalisHub hub) : IDisposable
    {
        private int done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref done, 1) != 0) return;
            lock (hub.gate)
            {
                hub.interactiveDemand--;
                hub.GrantNextLocked();
            }
        }
    }

    /// <summary>送一個 GET（含重試）。等輪到自己、照節奏送，結束一定釋放。</summary>
    /// <param name="mayAttempt">背景通道的額度（每次 GET 前問）；互動通道忽略它、改扣 <see cref="InteractiveBudget"/>。</param>
    public async Task<UniversalisReply> SendAsync(
        UniversalisLane lane, string url, string logPrefix, string logContext, CancellationToken token,
        Func<int, bool>? mayAttempt = null, Action<int>? onAttempt = null)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, cts.Token);
        var t = linked.Token;
        using var demand = lane == UniversalisLane.Interactive ? BeginInteractive() : null;
        await AcquireAsync(lane, t).ConfigureAwait(false);
        try
        {
            var interactive = lane == UniversalisLane.Interactive;
            return await UniversalisRetry.SendAsync(
                Http, url, logPrefix, logContext, t,
                mayAttempt: interactive ? ConsumeInteractive : mayAttempt,
                budgetError: interactive ? () => InteractiveBlockedText() ?? "本小時手動查價已達上限" : null,
                beforeSend: Pace,
                onAttempt: attempt =>
                {
                    CountAttempt(lane, attempt);
                    onAttempt?.Invoke(attempt);
                },
                onOutcome: options.TrackHealth ? (o, ra) => Health.Report(o, ra, Clock()) : null,
                delay: Delay).ConfigureAwait(false);
        }
        finally
        {
            Release();
        }
    }

    private bool ConsumeInteractive(int attempt)
    {
        if (!InteractiveBudget.TryConsume(Clock(), out _)) return false;
        // 送之前就存：送到一半被卸載的話，用掉的額度重載後仍算數。
        SaveBudget();
        return true;
    }

    private void CountAttempt(UniversalisLane lane, int attempt)
    {
        if (lane == UniversalisLane.Interactive)
        {
            Interlocked.Increment(ref iaSent);
            if (attempt > 0) Interlocked.Increment(ref iaRetries);
        }
        else
        {
            Interlocked.Increment(ref bgSent);
            if (attempt > 0) Interlocked.Increment(ref bgRetries);
        }
    }

    private async Task Pace(int attempt, CancellationToken token)
    {
        var wait = Volatile.Read(ref lastGetAtMs) + PaceMs - Clock();
        if (wait > 0) await Delay(TimeSpan.FromMilliseconds(wait), token).ConfigureAwait(false);
        Volatile.Write(ref lastGetAtMs, Clock());
    }

    private Task AcquireAsync(UniversalisLane lane, CancellationToken token)
    {
        Waiter w;
        lock (gate)
        {
            if (!busy && (lane == UniversalisLane.Interactive || interactiveDemand == 0))
            {
                busy = true;
                return Task.CompletedTask;
            }

            w = new Waiter(lane);
            waiters.AddLast(w);
        }

        if (token.CanBeCanceled)
        {
            var reg = token.Register(() =>
            {
                lock (gate)
                {
                    if (!waiters.Remove(w)) return;
                }

                w.Tcs.TrySetCanceled(token);
            });
            _ = w.Tcs.Task.ContinueWith(static (_, r) => ((CancellationTokenRegistration)r!).Dispose(), reg,
                                        CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        return w.Tcs.Task;
    }

    private void Release()
    {
        lock (gate)
        {
            busy = false;
            GrantNextLocked();
        }
    }

    /// <summary>互動的排隊者永遠先拿；沒有互動工作在進行時才輪到背景。</summary>
    private void GrantNextLocked()
    {
        if (busy) return;
        LinkedListNode<Waiter>? pick = null;
        for (var n = waiters.First; n != null; n = n.Next)
        {
            if (n.Value.Lane != UniversalisLane.Interactive) continue;
            pick = n;
            break;
        }

        if (pick == null && interactiveDemand == 0) pick = waiters.First;
        if (pick == null) return;
        waiters.Remove(pick);
        busy = true;
        pick.Value.Tcs.TrySetResult();
    }

    /// <summary>
    /// 解析一份 aggregated 成功回應並寫進共用表（只收 <paramref name="requested"/> 裡的道具）。
    /// </summary>
    /// <param name="writer">記進表的寫入者（量測用）；預設是 TCToolbox 自己的請求。</param>
    /// <returns>false＝回應形狀不對，什麼都沒寫。</returns>
    public bool RecordAggregated(uint worldId, IReadOnlyCollection<uint> requested, byte[] payload, long fetchedAtMs,
                                 out List<UniversalisAggElement> results, out List<uint> failedItems, string writer = SelfWriter)
    {
        if (!UniversalisAgg.TryParse(payload, out results, out failedItems)) return false;
        if (Table.Put(worldId, results, failedItems, fetchedAtMs, new HashSet<uint>(requested), writer) > 0) ScheduleTableSave();
        return true;
    }

    /// <summary>單件查詢回 400：標成「不在可上市清單」。多件的 400 不採信（可能是一件壞編號就拒整批）。</summary>
    public void RecordNotListed(uint worldId, uint itemId, long atMs, string writer = SelfWriter)
    {
        if (Table.MarkNotListed(worldId, itemId, atMs, writer)) ScheduleTableSave();
    }

    // ── 存檔 ──────────────────────────────────────────────────────────

    private string? TablePath => options.StateDir == null ? null : Path.Combine(options.StateDir, "aggregated-v1.json");

    private string? BudgetPath => options.StateDir == null ? null : Path.Combine(options.StateDir, "budget-v1.json");

    /// <summary>載入時呼叫：互動額度同步讀（小檔），共用表在背景讀（最大約 10 MB）。</summary>
    public void LoadState()
    {
        if (BudgetPath is { } budgetPath && File.Exists(budgetPath))
        {
            try
            {
                var times = JsonSerializer.Deserialize<List<long>>(File.ReadAllBytes(budgetPath));
                if (times != null) InteractiveBudget.Import(times, Clock());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
            {
                Svc.Log.Information($"{LogPrefix} 讀不到上次的手動查價額度，從頭算：{ex.GetType().Name}");
            }
        }

        if (TablePath is not { } tablePath) return;
        var token = cts.Token;
        _ = Task.Run(() =>
        {
            try
            {
                if (!File.Exists(tablePath)) return;
                var n = Table.Import(File.ReadAllBytes(tablePath), Clock());
                savedTableVersion = Table.Version;
                Svc.Log.Information(n >= 0
                    ? $"{LogPrefix} 接續上次的共用查價表 {n} 件"
                    : $"{LogPrefix} 共用查價表存檔版本不對或讀不懂，從空的開始");
            }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested)
                    Svc.Log.Information($"{LogPrefix} 讀不到上次的共用查價表，從空的開始：{ex.GetType().Name} {ex.Message}");
            }
        }, token);
    }

    private void SaveBudget()
    {
        if (BudgetPath is not { } path) return;
        WriteAtomic(path, JsonSerializer.SerializeToUtf8Bytes(InteractiveBudget.Export(Clock())));
    }

    /// <summary>共用表有變動：最多每 <see cref="TableSaveIntervalMs"/> 存一次，排在背景。</summary>
    private void ScheduleTableSave()
    {
        if (TablePath == null || Volatile.Read(ref disposed) != 0) return;
        if (Interlocked.CompareExchange(ref tableSaveScheduled, 1, 0) != 0) return;
        var token = cts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                // 存檔間隔用真時鐘：注入的等待會推動探針的虛擬時鐘。
                var wait = Volatile.Read(ref lastTableSaveMs) + TableSaveIntervalMs - Environment.TickCount64;
                if (wait > 0) await Task.Delay(TimeSpan.FromMilliseconds(wait), token).ConfigureAwait(false);
                Interlocked.Exchange(ref tableSaveScheduled, 0);
                SaveTableNow();
            }
            catch (Exception ex)
            {
                Interlocked.Exchange(ref tableSaveScheduled, 0);
                if (!token.IsCancellationRequested && Interlocked.Exchange(ref saveFailLogged, 1) == 0)
                    Svc.Log.Information($"{LogPrefix} 共用查價表存檔中斷：{ex.GetType().Name} {ex.Message}");
            }
        }, token);
    }

    /// <summary>立刻存共用表（沒變動就不存）。背景執行緒呼叫；序列化與寫檔都在表的鎖外。</summary>
    public void SaveTableNow()
    {
        if (TablePath is not { } path) return;
        // 存檔自己一把鎖（不是表的鎖）：同時兩個存檔會搶同一個暫存檔。
        lock (saveGate)
        {
            var version = Table.Version;
            if (version == Volatile.Read(ref savedTableVersion)) return;
            Volatile.Write(ref lastTableSaveMs, Environment.TickCount64);
            // 存檔在這條執行緒上同步跑完，前後相減＝這次存檔的配置量（小時行用）。
            var allocBefore = GC.GetAllocatedBytesForCurrentThread();
            try
            {
                var now = Clock();
                if (WriteAtomic(path, fs => Table.Export(fs, now))) Volatile.Write(ref savedTableVersion, version);
            }
            finally
            {
                Interlocked.Increment(ref tableSaves);
                Interlocked.Add(ref tableSaveAllocBytes, GC.GetAllocatedBytesForCurrentThread() - allocBefore);
            }
        }
    }

    private readonly object saveGate = new();

    /// <summary>測試用：寫檔前呼叫（模擬慢磁碟）。</summary>
    internal Action? BeforeWriteForTest { get; set; }

    private bool WriteAtomic(string path, byte[] bytes) => WriteAtomicCore(path, tmp => File.WriteAllBytes(tmp, bytes));

    /// <summary>邊產生邊寫進暫存檔，寫完才換上；不先在記憶體組出整份。</summary>
    private bool WriteAtomic(string path, Action<Stream> write) => WriteAtomicCore(path, tmp =>
    {
        // 不另加緩衝：寫的一方已經一次交出一大段。
        using var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.Read, bufferSize: 0);
        write(fs);
    });

    private bool WriteAtomicCore(string path, Action<string> writeTmp)
    {
        var tmp = path + ".tmp";
        try
        {
            BeforeWriteForTest?.Invoke();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            writeTmp(tmp);
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            if (Interlocked.Exchange(ref saveFailLogged, 1) == 0)
                Svc.Log.Warning(ex, $"{LogPrefix} 存檔失敗（本次載入只記這一次）：{Path.GetFileName(path)}");
            return false;
        }
    }

    // ── 每小時記帳 ────────────────────────────────────────────────────

    private void OnHourlyTimer(object? _)
    {
        // 執行緒池回呼：漏出例外＝遊戲結束。
        try
        {
            if (Volatile.Read(ref disposed) == 0) FlushHourly(false);
        }
        catch (Exception ex)
        {
            if (Interlocked.Exchange(ref saveFailLogged, 1) == 0)
                Svc.Log.Information($"{LogPrefix} 小時記帳失敗：{ex.GetType().Name} {ex.Message}");
        }
    }

    private readonly object flushGate = new();

    /// <summary>滿一小時（或 <paramref name="force"/>）就寫一行 Information 並歸零；整段沒有動靜不寫。回傳寫出的那行。</summary>
    public string? FlushHourly(bool force)
    {
        lock (flushGate)
        {
            var now = Clock();
            var elapsed = now - windowStartMs;
            if (!force && elapsed < RollingBudget.WindowMs) return null;
            windowStartMs = now;

            var bg = Interlocked.Exchange(ref bgSent, 0);
            var bgR = Interlocked.Exchange(ref bgRetries, 0);
            var ia = Interlocked.Exchange(ref iaSent, 0);
            var iaR = Interlocked.Exchange(ref iaRetries, 0);
            var (pauses, pausedMs) = Health.TakeStats();
            var (extra, split) = TakeExternalStats();
            var saves = Interlocked.Exchange(ref tableSaves, 0);
            var saveAlloc = Interlocked.Exchange(ref tableSaveAllocBytes, 0);
            if (bg + ia + pauses + saves == 0 && extra == null) return null;

            // 新欄位只往行尾加：已有腳本照位置與字樣解析前面那段。
            var span = elapsed >= RollingBudget.WindowMs ? "本小時" : $"近 {Math.Max(1, elapsed / 60_000)} 分";
            var line = $"{LogPrefix} {span}：TCToolbox 背景 {bg}／互動 {ia}（重試 {bgR + iaR}）"
                       + (extra ?? string.Empty)
                       + $"；健康暫停 {pauses} 次共 {pausedMs / 1000} 秒"
                       + (split ?? string.Empty)
                       + $"；共用表存檔 {saves} 次、配置共 {saveAlloc / 1048576.0:F1} MB";
            Svc.Log.Information(line);
            return line;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        hourlyTimer?.Dispose();
        try
        {
            FlushHourly(true);
        }
        catch (Exception ex)
        {
            Svc.Log.Information($"{LogPrefix} 卸載時記帳失敗：{ex.GetType().Name}");
        }

        cts.Cancel();
        lock (gate)
        {
            foreach (var w in waiters) w.Tcs.TrySetCanceled();
            waiters.Clear();
        }

        if (ownsHttp) Http.Dispose();
    }
}
