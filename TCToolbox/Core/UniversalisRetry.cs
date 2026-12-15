using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace TCToolbox.Core;

/// <summary>一次 Universalis GET（含重試）的結果。</summary>
/// <param name="Payload">成功時的回應本文；失敗為 null。</param>
/// <param name="Error">失敗時可直接顯示的原因；成功為 null。</param>
/// <param name="Status">最後一次的 HTTP 狀態碼；0＝沒有收到回應（連線失敗、逾時、沒送出）。</param>
internal readonly record struct UniversalisReply(byte[]? Payload, string? Error, int Status);

/// <summary>Universalis GET 的共用退避重試：429／5xx／連線失敗／逾時才重試，有 Retry-After 就照它，其他狀態碼直接失敗。</summary>
/// <remarks>
/// 跑在背景執行緒，不碰 Dalamud 服務（<c>Svc.Log</c> 是 Serilog，執行緒安全）；不用共用的 <see cref="Throttle"/>。
/// 我們的 token 被取消時照樣擲 <see cref="OperationCanceledException"/>，由呼叫端當成停用處理。
/// </remarks>
internal static class UniversalisRetry
{
    public const int MaxRetries = 3;
    public const int MaxBackoffMs = 60_000;

    /// <param name="logPrefix">重試記錄行開頭，例如 <c>[VentureValue]</c>。</param>
    /// <param name="logContext">重試記錄行括號裡的查詢描述。</param>
    /// <param name="mayAttempt">送出前問一下（參數 0＝第一次，之後是重試）；回 false＝不送、整個查詢就此失敗。null＝一律送。</param>
    /// <param name="budgetError">mayAttempt 回 false 時的原因；null＝「請求額度已用完」。</param>
    /// <param name="beforeSend">每次真的要送之前等一下（節奏器）；在背景執行緒上。</param>
    /// <param name="onAttempt">每送出一次 GET 前呼叫（參數同 <paramref name="mayAttempt"/>）。</param>
    /// <param name="onOutcome">每次送出後的結果（<see cref="UniversalisHealth"/> 的 outcome 值, Retry-After 秒數）；429／5xx 以外的 4xx 不呼叫。</param>
    /// <param name="delay">重試間的等待；null＝<see cref="Task.Delay(int, CancellationToken)"/>。</param>
    public static async Task<UniversalisReply> SendAsync(
        HttpClient http, string url, string logPrefix, string logContext, CancellationToken token,
        Func<int, bool>? mayAttempt = null, Func<string>? budgetError = null,
        Func<int, CancellationToken, Task>? beforeSend = null, Action<int>? onAttempt = null,
        Action<int, int>? onOutcome = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        var error = "未知錯誤";
        var status = 0;
        for (var attempt = 0; attempt <= MaxRetries; attempt++)
        {
            if (mayAttempt != null && !mayAttempt(attempt))
            {
                var reason = budgetError?.Invoke() ?? "請求額度已用完";
                error = attempt == 0 ? $"{reason}，沒有送出" : $"{error}；{reason}，不再重試";
                Svc.Log.Information($"{logPrefix} Universalis {error}（{logContext}）");
                return new UniversalisReply(null, error, attempt == 0 ? 0 : status);
            }

            if (beforeSend != null) await beforeSend(attempt, token).ConfigureAwait(false);

            int? retryAfterMs = null;
            try
            {
                onAttempt?.Invoke(attempt);
                using var response = await http.GetAsync(url, token).ConfigureAwait(false);
                status = (int)response.StatusCode;
                if (response.IsSuccessStatusCode)
                {
                    var body = await response.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
                    onOutcome?.Invoke(UniversalisHealth.OutcomeSuccess, 0);
                    return new UniversalisReply(body, null, status);
                }

                error = $"HTTP {status}";
                var limited = status == (int)HttpStatusCode.TooManyRequests;
                if (!limited && status < 500) return new UniversalisReply(null, error, status);
                if (response.Headers.RetryAfter?.Delta is { } d) retryAfterMs = (int)Math.Clamp(d.TotalMilliseconds, 0, MaxBackoffMs);
                onOutcome?.Invoke(limited ? UniversalisHealth.OutcomeRateLimited : UniversalisHealth.OutcomeTransient,
                                  (retryAfterMs ?? 0) / 1000);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !token.IsCancellationRequested)
            {
                status = 0;
                error = $"{ex.GetType().Name}：{ex.Message}";
                onOutcome?.Invoke(UniversalisHealth.OutcomeTransient, 0);
            }

            if (attempt == MaxRetries) break;
            var waitMs = retryAfterMs ?? Math.Min(2000 << attempt, MaxBackoffMs);
            Svc.Log.Information($"{logPrefix} Universalis {error}，{waitMs / 1000.0:0.#} 秒後重試（{logContext}，第 {attempt + 1} 次）");
            if (delay != null) await delay(TimeSpan.FromMilliseconds(waitMs), token).ConfigureAwait(false);
            else await Task.Delay(waitMs, token).ConfigureAwait(false);
        }

        return new UniversalisReply(null, error, status);
    }
}
