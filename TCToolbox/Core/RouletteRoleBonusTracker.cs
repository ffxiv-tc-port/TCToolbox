using System;
using System.Collections.Generic;

namespace TCToolbox.Core;

// 本檔假設與契約：
// - 純邏輯，不碰任何 Dalamud 服務（離線探針直接連結本檔測）。
// - 輸入是 AgentContentsFinder.ContentRouletteRoleBonuses 的 11 個位元組；索引＝ContentRoulette.ContentRouletteRoleBonus 的列號
//   （遊戲寫入時拿這個欄位和迴圈索引比，索引 0 沒有隨機任務用）。
// - 值是 CS ContentsRouletteRole：遊戲先查 Role 表的 Type 再換算（Type 1→0、3→1、2→2、其他→3）才寫進來。

/// <summary>少數職能獎勵的格子值與顯示名稱。</summary>
public static class RouletteRole
{
    public const byte Tank = 0;
    public const byte Healer = 1;
    public const byte Dps = 2;
    public const byte None = 3;

    public const int SlotCount = 11;

    /// <summary>名稱照遊戲任務搜尋器的「少數職能獎勵：○○職業」用語。</summary>
    public static string Name(byte role) => role switch
    {
        Tank => "防護職業",
        Healer => "治療職業",
        Dps => "進攻職業",
        None => "無",
        _ => "?",
    };

    /// <summary>
    /// 有沒有收過伺服器的資料。代理人建構時把 11 格清成 0，而 0 剛好是「防護職業」：全 0 一律當成還沒收到，
    /// 否則一載入就會把每個隨機任務都報成缺防護職業。
    /// </summary>
    public static bool IsPopulated(ReadOnlySpan<byte> slots) => slots.Length >= SlotCount && slots.IndexOfAnyExcept((byte)0) >= 0;

    public static bool IsKnown(byte role) => role <= None;
}

/// <summary>要盯的一個隨機任務：ContentRoulette 列號與它在 11 格裡的位置。</summary>
public readonly record struct RouletteWatch(uint RouletteId, byte Slot);

/// <summary>某個隨機任務剛出現（或剛換成）使用者要的職能獎勵。</summary>
public readonly record struct RoleBonusHit(uint RouletteId, byte Role);

/// <summary>「狀態改變才提示」：同一個隨機任務的獎勵職能沒變就不再報。只在框架執行緒用。</summary>
public sealed class RouletteRoleBonusTracker
{
    private readonly Dictionary<uint, byte> lastRole = [];

    public void Reset() => lastRole.Clear();

    /// <param name="roleWanted">使用者勾了哪些職能（只會拿 0～2 來問）。</param>
    /// <returns>這次新出現的提示；沒收到資料（全 0）時一律空、也不更新記憶。</returns>
    public List<RoleBonusHit> Update(ReadOnlySpan<byte> slots, IReadOnlyList<RouletteWatch> watched, Func<byte, bool> roleWanted)
    {
        var hits = new List<RoleBonusHit>();
        if (!RouletteRole.IsPopulated(slots)) return hits;

        foreach (var w in watched)
        {
            if (w.Slot >= RouletteRole.SlotCount) continue;
            var role = slots[w.Slot];
            var seen = lastRole.TryGetValue(w.RouletteId, out var previous);
            lastRole[w.RouletteId] = role;
            if (seen && previous == role) continue;
            if (role is RouletteRole.Tank or RouletteRole.Healer or RouletteRole.Dps && roleWanted(role))
                hits.Add(new RoleBonusHit(w.RouletteId, role));
        }

        return hits;
    }
}
