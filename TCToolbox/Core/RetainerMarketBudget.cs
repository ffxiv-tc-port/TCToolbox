using System.Collections.Generic;

namespace TCToolbox.Core;

/// <summary>「僱員：批次取回」只取可上市場道具時的篩選與上限計算。</summary>
/// <remarks>
/// 本檔只有純資料與純函式：不讀遊戲記憶體、不碰 Dalamud，離線探針直接編這個檔。
/// 契約：上限一律以「格」計（一格上架一次）；回 <c>null</c>＝不知道，與 0（確定沒有空位）不同義。
/// </remarks>
public static class RetainerMarketBudget
{
    /// <summary>每位僱員的市場出售格數。</summary>
    public const int SlotsPerRetainer = 20;

    /// <summary>手動上限的範圍（10 位僱員各 20 格）。</summary>
    public const int ManualCapMin = 1;

    public const int ManualCapMax = 200;

    /// <summary>一位僱員的市場狀態（從原生結構抄出來的純量）。</summary>
    public readonly record struct RetainerMarketSlot(ulong RetainerId, bool Available, int Listed);

    /// <summary>這款道具能不能在市場布告板上架：有市場分類而且不是不可交易。</summary>
    public static bool IsMarketable(uint itemSearchCategory, bool isUntradable) =>
        itemSearchCategory != 0 && !isUntradable;

    /// <summary>所有可用僱員的市場空位合計。</summary>
    /// <returns>讀不到或數字不可信時回 <c>null</c> 並給原因；全滿合法回 0。</returns>
    public static int? SumFreeSlots(bool isReady, IReadOnlyList<RetainerMarketSlot> retainers, out int counted, out string reason)
    {
        counted = 0;
        reason = string.Empty;

        if (!isReady)
        {
            reason = "僱員資料還沒就緒";
            return null;
        }

        var free = 0;
        foreach (var r in retainers)
        {
            if (r.RetainerId == 0 || !r.Available) continue;

            // 超過 20 只可能是讀錯位置：整份不採信、退回手動，不拿錯值去算上限。
            if (r.Listed < 0 || r.Listed > SlotsPerRetainer)
            {
                reason = $"讀到的上架數 {r.Listed} 不合理";
                return null;
            }

            free += SlotsPerRetainer - r.Listed;
            counted++;
        }

        if (counted == 0)
        {
            reason = "沒有可用的僱員";
            return null;
        }

        return free;
    }

    /// <summary>手動上限夾進合法範圍。</summary>
    public static int ClampManual(int value) =>
        value < ManualCapMin ? ManualCapMin : value > ManualCapMax ? ManualCapMax : value;

    /// <summary>決定本次上限：自動讀得到就用自動，否則退回手動。</summary>
    /// <param name="fellBack">要自動卻讀不到而改用手動時為 <c>true</c>（呼叫端要在聊天欄說一次）。</param>
    public static int ResolveCap(bool useAuto, int? autoFree, int manual, out bool fellBack)
    {
        fellBack = useAuto && autoFree == null;
        return useAuto && autoFree is { } free ? free : ClampManual(manual);
    }

    /// <summary>上限扣掉已取的格數；整輪取回跨僱員共用同一個上限。</summary>
    public static int Remaining(int cap, int taken) => cap - taken < 0 ? 0 : cap - taken;
}
