using System;

namespace TCToolbox.Core;

// 本檔假設與契約：
// - 純受管理、不依賴 Dalamud（離線探針直接編這一份）。
// - 鬥志昂揚是五個不同的 Status（台服 7.30 Status 表 2131～2135＝鬥志昂揚I～V，MaxStacks 全 0），不是單一 id 帶層數。
// - 一份 recorder 只屬於「一次進區」：換區一律 Reset，結算時只交出同一區的值，上一場的層數不會掛到下一場。
// - 本類別不加鎖，呼叫端負責同一時間只有一條執行緒在用。

public static class FrontlineBattleHigh
{
    public const uint FirstStatusId = 2131;
    public const uint LastStatusId = 2135;
    public const int MaxLevel = (int)(LastStatusId - FirstStatusId + 1);

    /// <summary>鬥志昂揚I～V 回 1～5，其他狀態回 0。</summary>
    public static int LevelOf(uint statusId) =>
        statusId is >= FirstStatusId and <= LastStatusId ? (int)(statusId - FirstStatusId + 1) : 0;

    /// <summary>報表用：null＝「—」（舊紀錄或這場沒讀到自己）、0＝「沒有」、1～5＝I～V。</summary>
    public static string Label(int? level) => level switch
    {
        null => "—",
        0 => "沒有",
        >= 1 and <= MaxLevel => Roman[level.Value],
        _ => $"?{level}",
    };

    private static readonly string[] Roman = ["", "I", "II", "III", "IV", "V"];
}

/// <summary>一次進區的自己鬥志昂揚最高層數。</summary>
public sealed class FrontlineBattleHighRecorder
{
    private int max;
    private bool sampled;

    public uint Territory { get; private set; }

    public void Reset(uint territory)
    {
        Territory = territory;
        max = 0;
        sampled = false;
    }

    /// <summary>換區通知：區不同才 Reset（同區重複通知不清掉已記的值）。</summary>
    public void Enter(uint territory)
    {
        if (territory != Territory) Reset(territory);
    }

    /// <summary>記一次讀到的層數（0＝這次身上沒有）；事件所在的區和目前不同時先 Reset。</summary>
    public void Observe(uint territory, int level)
    {
        Enter(territory);
        sampled = true;
        if (level > max) max = Math.Min(level, FrontlineBattleHigh.MaxLevel);
    }

    /// <summary>結算當下交出的值；不是本區或這次進區從沒讀到自己＝null（報表顯示「—」）。</summary>
    public int? Snapshot(uint territory) => territory == Territory && sampled ? max : null;
}
