namespace TCToolbox.Core;

/// <summary>「距上次夠久了沒」的節流判斷；時間戳用 <see cref="System.Environment.TickCount64"/> 毫秒。</summary>
public static class ElapsedGate
{
    /// <summary>從沒做過的哨兵值；欄位初值與重設一律用它。</summary>
    public const long Never = long.MinValue;

    /// <summary>從沒做過，或距上次至少 <paramref name="intervalMs"/> 毫秒。</summary>
    /// <remarks><c>now - Never</c> 會溢位成負數，所以哨兵要先判、不能直接相減。</remarks>
    public static bool Due(long nowMs, long lastMs, long intervalMs) =>
        lastMs == Never || nowMs - lastMs >= intervalMs;
}
