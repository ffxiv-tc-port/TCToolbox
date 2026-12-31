using System;
using System.Collections.Generic;

namespace TCToolbox.Core;

/// <summary>
/// 深層迷宮移動類功能的共用閘門。本檔是純邏輯（不碰遊戲、不碰 Dalamud），離線探針直接編譯本檔；
/// 讀遊戲狀態的那一半在 <c>DeepDungeonGate.Capture.cs</c>，只在 framework 執行緒呼叫。
/// </summary>
/// <remarks>
/// 契約：任何一條判不出來（未知值）＝不通過。判定順序就是 <see cref="Evaluate"/> 的順序，結果只回第一個不通過的原因。
/// 「在深宮」＝遊戲有深宮 director <b>且</b>地圖的 TerritoryIntendedUse 是 31（遊戲資料，不寫死地圖清單）。
/// </remarks>
internal static partial class DeepDungeonGate
{
    /// <summary>TerritoryType.TerritoryIntendedUse 的「深層迷宮」值（台服 7.30 EXD：40 張地圖全是 31）。</summary>
    public const uint DeepDungeonIntendedUse = 31;

    /// <summary>在不在深宮：兩個來源都成立才算。</summary>
    public static bool IsDeepDungeon(bool directorPresent, uint intendedUse) =>
        directorPresent && intendedUse == DeepDungeonIntendedUse;

    /// <summary>首領層（每 10 層；各座的結算層也落在 10 的倍數）。0＝不知道，不算首領層但 <see cref="Evaluate"/> 會先擋掉。</summary>
    public static bool IsBossFloor(int floor) => floor > 0 && floor % 10 == 0;

    /// <summary>
    /// 樓層在不在白名單區間內。<paramref name="emptyMeansAll"/>＝清單空時算「整座都在」還是「都不在」。
    /// </summary>
    public static bool FloorAllowed(IReadOnlyList<DeepDungeonFloorRange>? ranges, bool emptyMeansAll, byte deepDungeonId, int floor)
    {
        if (deepDungeonId == 0 || floor <= 0) return false;
        if (ranges is null || ranges.Count == 0) return emptyMeansAll;

        foreach (var r in ranges)
        {
            if (r is null || r.DeepDungeonId != deepDungeonId) continue;
            var (lo, hi) = NormalizedRange(r);
            if (floor >= lo && floor <= hi) return true;
        }

        return false;
    }

    /// <summary>起迄夾在 1～255、寫反就對調。</summary>
    public static (int From, int To) NormalizedRange(DeepDungeonFloorRange r)
    {
        var a = Math.Clamp(r.FromFloor, 1, 255);
        var b = Math.Clamp(r.ToFloor, 1, 255);
        return a <= b ? (a, b) : (b, a);
    }

    public static DeepDungeonGateResult Evaluate(in DeepDungeonGateInput s, in DeepDungeonGateOptions o)
    {
        if (!s.LoggedIn) return DeepDungeonGateResult.NotLoggedIn;
        if (s.BetweenAreas) return DeepDungeonGateResult.Loading;
        if (!s.NativeReadOk) return DeepDungeonGateResult.Unknown;
        if (s.InPvP) return DeepDungeonGateResult.PvP;
        if (!IsDeepDungeon(s.DirectorPresent, s.IntendedUse)) return DeepDungeonGateResult.NotInDeepDungeon;
        if (s.DeepDungeonId == 0 || s.Floor == 0) return DeepDungeonGateResult.FloorUnknown;
        if (o.ExcludeBossFloors && IsBossFloor(s.Floor)) return DeepDungeonGateResult.BossFloor;
        if (!FloorAllowed(o.FloorRanges, o.EmptyRangesMeansAll, s.DeepDungeonId, s.Floor)) return DeepDungeonGateResult.OutsideFloorRange;

        // 「全隊都是自己人」判不出來 ⇒ 組隊一律不通過；-1（讀不到）同。
        if (o.SoloOnly && s.PartyMemberCount is < 0 or > 1) return DeepDungeonGateResult.InParty;
        if (!s.LocalAlive) return DeepDungeonGateResult.Dead;
        if (o.RequireIdle && s.CastingOrOccupied) return DeepDungeonGateResult.Busy;
        if (o.RequireOutOfCombat && s.InCombat) return DeepDungeonGateResult.InCombat;
        if (o.RequireNoOtherPlayers && s.OtherPlayers != 0) return DeepDungeonGateResult.OthersPresent;
        return DeepDungeonGateResult.Pass;
    }

    /// <summary>給列上狀態與 log 用的繁中原因。</summary>
    public static string Describe(DeepDungeonGateResult r) => r switch
    {
        DeepDungeonGateResult.Pass => "條件符合",
        DeepDungeonGateResult.NotLoggedIn => "不在遊戲中",
        DeepDungeonGateResult.Loading => "讀取中",
        DeepDungeonGateResult.Unknown => "讀不到深宮狀態",
        DeepDungeonGateResult.PvP => "PvP 區域",
        DeepDungeonGateResult.NotInDeepDungeon => "不在深層迷宮",
        DeepDungeonGateResult.FloorUnknown => "樓層未知",
        DeepDungeonGateResult.BossFloor => "首領層",
        DeepDungeonGateResult.OutsideFloorRange => "樓層不在區間內",
        DeepDungeonGateResult.InParty => "組隊中（限單人）",
        DeepDungeonGateResult.Dead => "角色無法行動",
        DeepDungeonGateResult.Busy => "詠唱中或忙碌中",
        DeepDungeonGateResult.InCombat => "戰鬥中",
        DeepDungeonGateResult.OthersPresent => "附近有其他玩家",
        _ => "未知",
    };
}

/// <summary>卡住脫困微位移的幅度與次數規則（純函式，離線可測）。</summary>
internal static class DeepDungeonNudgeRules
{
    public const float StuckMoveThreshold = 1.5f;
    public const long StuckWindowMs = 6_000;
    public const float DefaultDistance = 1.5f;
    public const float HardMaxDistance = 3f;
    public const float MinDistance = 0.3f;
    public const float MaxHeightDelta = 0.5f;
    public const long CooldownMs = 60_000;
    public const int MaxPerFloor = 3;

    /// <summary>設定的單次距離；NaN、負值回預設，夾在 <see cref="MinDistance"/>～<see cref="HardMaxDistance"/>。</summary>
    public static float EffectiveDistance(float configured) =>
        float.IsFinite(configured) && configured > 0f ? Math.Clamp(configured, MinDistance, HardMaxDistance) : DefaultDistance;

    /// <summary>候選落點能不能用：水平位移在 <see cref="MinDistance"/>～<paramref name="maxDistance"/>、高度差 ≤<see cref="MaxHeightDelta"/>。</summary>
    public static bool AcceptTarget(float fromX, float fromY, float fromZ, float toX, float toY, float toZ, float maxDistance)
    {
        if (!float.IsFinite(toX) || !float.IsFinite(toY) || !float.IsFinite(toZ)) return false;
        var dx = toX - fromX;
        var dz = toZ - fromZ;
        var horizontal = MathF.Sqrt(dx * dx + dz * dz);
        var cap = MathF.Min(maxDistance, HardMaxDistance);
        return horizontal >= MinDistance && horizontal <= cap && MathF.Abs(toY - fromY) <= MaxHeightDelta;
    }

    /// <summary>次數與冷卻：每 <see cref="CooldownMs"/> 最多 1 次、每層最多 <see cref="MaxPerFloor"/> 次。</summary>
    /// <param name="lastNudgeMs">上一次的時間；從沒做過傳 <see cref="NeverNudged"/>。</param>
    public static bool CanNudge(long nowMs, long lastNudgeMs, int nudgesThisFloor) =>
        nudgesThisFloor < MaxPerFloor && (lastNudgeMs == NeverNudged || nowMs - lastNudgeMs >= CooldownMs);

    /// <summary>「從沒做過」的哨兵值；只拿來比相等，不做減法。</summary>
    public const long NeverNudged = long.MinValue;
}

/// <summary>一幀的深宮狀態快照（framework 執行緒抄下的值，不含任何指標）。</summary>
/// <param name="PartyMemberCount">小隊人數；-1＝讀不到。</param>
/// <param name="OtherPlayers">物件表裡自己以外的玩家數；-1＝沒掃或讀不到。</param>
internal readonly record struct DeepDungeonGateInput(
    bool LoggedIn,
    bool BetweenAreas,
    bool NativeReadOk,
    bool InPvP,
    bool DirectorPresent,
    uint IntendedUse,
    byte DeepDungeonId,
    byte Floor,
    int PartyMemberCount,
    bool LocalAlive,
    bool CastingOrOccupied,
    bool InCombat,
    int OtherPlayers);

/// <summary>每個功能各自的閘門選項。</summary>
internal readonly record struct DeepDungeonGateOptions(
    bool ExcludeBossFloors,
    bool SoloOnly,
    bool RequireIdle,
    bool RequireOutOfCombat,
    bool RequireNoOtherPlayers,
    IReadOnlyList<DeepDungeonFloorRange>? FloorRanges,
    bool EmptyRangesMeansAll);

internal enum DeepDungeonGateResult
{
    Unknown = 0,
    Pass,
    NotLoggedIn,
    Loading,
    PvP,
    NotInDeepDungeon,
    FloorUnknown,
    BossFloor,
    OutsideFloorRange,
    InParty,
    Dead,
    Busy,
    InCombat,
    OthersPresent,
}
