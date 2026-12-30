using System.Collections.Generic;

namespace TCToolbox.Core;

/// <summary>成就的「遺產／絕版」判定資料（給成就瀏覽的隱藏選項用）。</summary>
/// <remarks>
/// 出處：Aetherfolio（plumrain-io，MIT）的 achievement-availability.json，以台服 7.30 EXD 重新過濾：
/// 剔除台服沒有或是空列的 ID；台服客戶端最新一季的衝突賽季成就（第 16 季）刻意不列，可能仍在進行中。
/// 契約：只在「已確認未完成」時隱藏；完成狀態不知道或已完成的一律照顯示。
/// </remarks>
internal static class AchievementAvailability
{
    /// <summary>台服 <c>AchievementKind</c> 第 13 列「遺產」。</summary>
    public const uint LegacyKindId = 13;

    private static readonly HashSet<uint> OutOfPrint =
    [
        // 觸發任務已刪除
        1166,
        // 舊雲冠群島
        1419, 1420, 1421, 1422, 1423, 1424, 1425, 1426, 1427, 1428, 1429, 1430, 1431, 1432,
        1734, 1735, 1736, 1737, 1743, 1744, 1745, 1746,
        // 群狼盛宴專屬
        1540, 1541, 1542, 1543, 1544, 1545, 1546, 1547,
        1565, 1566, 1567, 1568, 1569, 1570, 1571, 1572,
        2007, 2008, 2009, 2010, 2011, 2012, 2110, 2111, 2112, 2113, 2114,
        // 重建計畫工匠排名
        2487, 2488, 2712, 2713, 2785, 2786,
        // 水晶衝突第 1～15 季
        3052, 3053, 3054, 3114, 3115, 3116, 3117, 3118, 3119,
        3218, 3219, 3220, 3221, 3222, 3223, 3270, 3271, 3272, 3273, 3274, 3275,
        3419, 3420, 3421, 3422, 3423, 3424, 3425, 3426, 3427,
        3578, 3579, 3580, 3582, 3583, 3584, 3585, 3586, 3587,
        3618, 3619, 3620, 3744, 3745, 3746,
    ];

    public static bool IsOutOfPrint(uint achievementId) => OutOfPrint.Contains(achievementId);

    public static int OutOfPrintCount => OutOfPrint.Count;
}
