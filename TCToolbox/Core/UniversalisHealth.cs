using System;
using System.Collections.Generic;

namespace TCToolbox.Core;

/// <summary>
/// Universalis 健康狀態（全艦隊共用）：短時間內多次暫時性失敗或 429 時，背景查詢暫停到某個時刻。
/// </summary>
/// <remarks>
/// 🔴 不變式：暫停到期時間一律 ≤ 設定當下＋<see cref="MaxPauseMs"/>，永遠會自己解除；只拿來延後背景，
/// 不拿來等任何人「做完」。任何呼叫者回報成功就立刻解除並歸零加倍。
/// 純邏輯、任何執行緒可呼叫（一把鎖、鎖內不做 I/O、不寫 log），離線探針直接編本檔。
/// </remarks>
public sealed class UniversalisHealth
{
    public const int OutcomeSuccess = 0;
    public const int OutcomeTransient = 1;
    public const int OutcomeRateLimited = 2;

    public const long WindowMs = 120_000;
    public const int TransientThreshold = 3;
    public const long BasePauseMs = 120_000;
    public const long MaxPauseMs = 600_000;
    public const long MinRateLimitPauseMs = 30_000;

    private readonly object gate = new();
    private readonly Queue<long> transient = new();
    private int doublings;
    private long pausedUntil;
    private int pauseStarts;
    private long pausedMs;

    /// <summary>背景要暫停到的時間（Unix 毫秒）；0＝健康。</summary>
    public long PausedUntil(long nowMs)
    {
        lock (gate)
        {
            // 時鐘倒退時也守住「最多再暫停 MaxPauseMs」。
            if (pausedUntil - nowMs > MaxPauseMs) pausedUntil = nowMs + MaxPauseMs;
            return pausedUntil > nowMs ? pausedUntil : 0;
        }
    }

    /// <returns>false＝<paramref name="outcome"/> 不是認得的值，沒有記。</returns>
    public bool Report(int outcome, int retryAfterSec, long nowMs)
    {
        lock (gate)
        {
            switch (outcome)
            {
                case OutcomeSuccess:
                    if (pausedUntil > nowMs)
                    {
                        pausedMs -= pausedUntil - nowMs;
                        pausedUntil = nowMs;
                    }

                    doublings = 0;
                    return true;
                case OutcomeTransient:
                    transient.Enqueue(nowMs);
                    while (transient.Count > 0 && nowMs - transient.Peek() >= WindowMs) transient.Dequeue();
                    if (transient.Count < TransientThreshold) return true;
                    transient.Clear();
                    Pause(nowMs, Math.Min(BasePauseMs << Math.Min(doublings, 8), MaxPauseMs));
                    doublings++;
                    return true;
                case OutcomeRateLimited:
                    Pause(nowMs, Math.Max(Math.Clamp((long)retryAfterSec, 0, MaxPauseMs / 1000) * 1000, MinRateLimitPauseMs));
                    return true;
                default:
                    return false;
            }
        }
    }

    /// <summary>取走並歸零這段期間的統計（暫停開始幾次、共暫停幾毫秒）。</summary>
    public (int Pauses, long PausedMs) TakeStats()
    {
        lock (gate)
        {
            var r = (pauseStarts, Math.Max(0, pausedMs));
            pauseStarts = 0;
            pausedMs = 0;
            return r;
        }
    }

    private void Pause(long nowMs, long durationMs)
    {
        var until = nowMs + Math.Min(durationMs, MaxPauseMs);
        if (until <= pausedUntil) return;
        if (pausedUntil <= nowMs) pauseStarts++;
        pausedMs += until - Math.Max(pausedUntil, nowMs);
        pausedUntil = until;
    }
}
