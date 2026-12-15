namespace TCToolbox.Core;

/// <summary>忙碌旗標（讀圖／過場／任務事件）全部熄滅後，連續滿 <see cref="SettleMs"/> 毫秒才算真的空閒。</summary>
/// <remarks>
/// 單人任務戰進場時，任務事件旗標熄滅到開場過場旗標亮起之間有約 0.1 秒全部是滅的，只看當下的旗標會在那一刻搶跑。
/// <see cref="Observe"/> 必須每幀呼叫、放在任何輪詢節流之前，否則會漏看比輪詢間隔短的旗標。
/// </remarks>
internal sealed class BusySettleGate
{
    internal const long SettleMs = 1_000;

    // 從第一個「全滅」的幀起算；還沒看過全滅的幀＝Never（剛啟用時也一樣要等滿）。
    private long clearSinceMs = ElapsedGate.Never;

    internal void Reset() => clearSinceMs = ElapsedGate.Never;

    /// <returns>true＝已經連續空閒夠久，可以動作。</returns>
    internal bool Observe(bool busy, long nowMs)
    {
        if (busy)
        {
            clearSinceMs = ElapsedGate.Never;
            return false;
        }

        // 哨兵先判：Never 在 ElapsedGate.Due 裡代表「可以做」，這裡要的是「還沒開始計時」。
        if (clearSinceMs == ElapsedGate.Never) clearSinceMs = nowMs;
        return ElapsedGate.Due(nowMs, clearSinceMs, SettleMs);
    }
}
