using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace TCToolbox.Core;

/// <summary>
/// 查價 IPC 的背景批次：合批、扣每小時額度、送 Universalis 聚合端點、寫回 <see cref="MarketPriceBook"/>。
/// </summary>
/// <remarks>
/// 只碰 <c>Svc.Log</c>（Serilog，執行緒安全）、不呼叫別的插件；時鐘與等待可注入，離線探針直接編本檔。
/// 🔴 每個 GET（含重試）都先扣 <see cref="MarketPriceBook.TryConsumeBudget"/>：批次第一次扣不到＝放回佇列等額度，
/// 重試扣不到＝這批算失敗、走 <see cref="MarketPriceBook.FailedRetryMs"/> 冷卻。
/// </remarks>
internal sealed class MarketPriceFetcher
{
    /// <summary>叫醒後先等這麼久再取一批：消費端逐件丟道具時併成一批。</summary>
    /// <remarks>ICE 轉盤有道具還在查時每秒再問一次、最多等 8 秒就照手動權重先選；2 秒合批＋一次回應仍在 8 秒內。上限 3 秒。</remarks>
    public const int DebounceMs = 2_000;
    public const int PaceMs = 300;
    private const string LogPrefix = "[MarketPriceIpc]";

    private readonly MarketPriceBook book;
    private readonly HttpClient http;
    private readonly Func<long> clock;
    private readonly Func<TimeSpan, CancellationToken, Task> delay;
    private readonly Action? persist;
    private int running;

    /// <param name="clock">現在時間（Unix 毫秒）；null＝系統時鐘。</param>
    /// <param name="delay">合批、批間、等額度的等待；null＝<see cref="Task.Delay(TimeSpan, CancellationToken)"/>。</param>
    /// <param name="persist">扣了額度、寫回一批之後呼叫（存檔）；在背景批次的執行緒上，同時只有一條。</param>
    public MarketPriceFetcher(MarketPriceBook book, HttpClient http,
                              Func<long>? clock = null, Func<TimeSpan, CancellationToken, Task>? delay = null,
                              Action? persist = null)
    {
        this.book = book;
        this.http = http;
        this.clock = clock ?? (static () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        this.delay = delay ?? Task.Delay;
        this.persist = persist;
    }

    /// <summary>佇列有東西時叫醒背景工作；已經在跑就什麼都不做。</summary>
    public void Wake(CancellationToken token)
    {
        if (Interlocked.CompareExchange(ref running, 1, 0) != 0) return;
        _ = Task.Run(() => RunLoop(token), token);
    }

    /// <summary>把佇列送到空為止（佇列空了就結束；之後有人排進來再由 <see cref="Wake"/> 叫醒）。</summary>
    internal async Task RunLoop(CancellationToken token)
    {
        try
        {
            while (true)
            {
                await delay(TimeSpan.FromMilliseconds(DebounceMs), token).ConfigureAwait(false);
                if (!book.TryTakeBatch(out var world, out var items))
                {
                    Interlocked.Exchange(ref running, 0);
                    // 放手之後才有人排進來的話，由這裡接手（對方的 Wake 看到 running=1 已經放棄）。
                    if (book.QueuedCount == 0 || Interlocked.CompareExchange(ref running, 1, 0) != 0) return;
                    continue;
                }

                var now = clock();
                if (!book.TryConsumeBudget(now, out var retryAt))
                {
                    book.Requeue(world, items);
                    var waitMs = Math.Clamp(retryAt - now, 1_000, MarketPriceBook.BudgetWindowMs);
                    Svc.Log.Information($"{LogPrefix} 一小時內已送 {MarketPriceBook.MaxRequestsPerHour} 個查價請求，暫停 {waitMs / 1000} 秒；佇列 {book.QueuedCount} 件");
                    await delay(TimeSpan.FromMilliseconds(waitMs), token).ConfigureAwait(false);
                    continue;
                }

                // 送之前就存：送到一半被卸載的話，這一批用掉的額度重載後仍算數。
                persist?.Invoke();
                await FetchBatch(world, items, token).ConfigureAwait(false);
                persist?.Invoke();
                await delay(TimeSpan.FromMilliseconds(PaceMs), token).ConfigureAwait(false);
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

    /// <summary>批次第一次 GET 的額度在 <see cref="RunLoop"/> 已經扣過；重試在這裡扣。</summary>
    private bool MayAttempt(int attempt) => attempt == 0 || book.TryConsumeBudget(clock(), out _);

    private async Task FetchBatch(uint world, uint[] items, CancellationToken token)
    {
        var url = $"https://universalis.app/api/v2/aggregated/{world}/{string.Join(',', items)}";
        var sw = Stopwatch.StartNew();
        IReadOnlyDictionary<uint, MarketPriceRecord>? parsed = null;
        string? error;
        try
        {
            var (payload, fetchError) = await UniversalisRetry.GetAsync(
                http, url, LogPrefix, $"世界 {world}，{items.Length} 件", token, mayAttempt: MayAttempt).ConfigureAwait(false);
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

        var (withData, noData) = book.Complete(world, items, parsed, clock());
        Svc.Log.Information(parsed != null
            ? $"{LogPrefix} Universalis 查價：世界 {world}，{items.Length} 件，耗時 {sw.ElapsedMilliseconds} ms，有資料 {withData} 件、沒資料 {noData} 件；佇列剩 {book.QueuedCount} 件"
            : $"{LogPrefix} Universalis 查價失敗：世界 {world}，{items.Length} 件，耗時 {sw.ElapsedMilliseconds} ms（{error ?? "未知錯誤"}），{MarketPriceBook.FailedRetryMs / 60_000} 分鐘後才重查這幾件");
    }
}
