using System;
using System.Collections.Generic;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.SubKinds;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.Game.InstanceContent;
using GroupManager = FFXIVClientStructs.FFXIV.Client.Game.Group.GroupManager;
using TerritoryType = Lumina.Excel.Sheets.TerritoryType;

namespace TCToolbox.Core;

internal static unsafe partial class DeepDungeonGate
{
    /// <summary>伺服器生成的角色都在物件表 0～199，之後是過場複製體。</summary>
    private const int CharacterSlots = 200;

    // 只在 framework 執行緒讀寫；資料表執行期不變。
    private static readonly Dictionary<uint, uint> IntendedUseByTerritory = [];

    /// <summary>抄一幀的深宮狀態。只在 framework 執行緒呼叫；指標用完即丟，不跨幀保存。</summary>
    /// <param name="scanOtherPlayers">要不要掃物件表數其他玩家（沒掃＝<c>OtherPlayers</c> 填 -1）。</param>
    public static DeepDungeonGateInput Capture(bool scanOtherPlayers)
    {
        var local = Svc.Objects.LocalPlayer;
        if (local == null || !Svc.ClientState.IsLoggedIn) return default;

        var betweenAreas = Svc.Condition[ConditionFlag.BetweenAreas] || Svc.Condition[ConditionFlag.BetweenAreas51];
        var castingOrOccupied = Svc.Condition[ConditionFlag.Casting] || Svc.Condition[ConditionFlag.Occupied];
        var inCombat = Svc.Condition[ConditionFlag.InCombat];
        var alive = !local.IsDead && local.CurrentHp > 0;
        var selfId = local.EntityId;
        var intendedUse = IntendedUseOf(Svc.ClientState.TerritoryType);

        var nativeOk = TryReadNative(out var inPvP, out var director, out var ddId, out var floor, out var party);
        var others = scanOtherPlayers && nativeOk ? CountOtherPlayers(selfId) : -1;

        return new DeepDungeonGateInput(
            LoggedIn: true,
            BetweenAreas: betweenAreas,
            NativeReadOk: nativeOk,
            InPvP: inPvP,
            DirectorPresent: director,
            IntendedUse: intendedUse,
            DeepDungeonId: ddId,
            Floor: floor,
            PartyMemberCount: party,
            LocalAlive: alive,
            CastingOrOccupied: castingOrOccupied,
            InCombat: inCombat,
            OtherPlayers: others);
    }

    /// <summary>CS 的 <c>Instance()</c> 解不出位址會擲（不是回 null）⇒ 包起來，擲＝讀不到＝閘門不通過。</summary>
    private static bool TryReadNative(out bool inPvP, out bool director, out byte deepDungeonId, out byte floor, out int partyCount)
    {
        inPvP = false;
        director = false;
        deepDungeonId = 0;
        floor = 0;
        partyCount = -1;
        try
        {
            inPvP = GameMain.IsInPvPArea();

            if (EventFramework.MemberFunctionPointers.GetInstanceContentDirector == null) return false;
            var eventFramework = EventFramework.Instance();
            if (eventFramework == null) return false;

            InstanceContentDeepDungeon* dd = eventFramework->GetInstanceContentDeepDungeon();
            if (dd != null)
            {
                director = true;
                deepDungeonId = dd->DeepDungeonId;
                floor = dd->Floor;
            }

            var groupManager = GroupManager.Instance();
            if (groupManager == null) return false;
            partyCount = groupManager->MainGroup.MemberCount;
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static int CountOtherPlayers(uint selfId)
    {
        var count = 0;
        var slots = Math.Min(CharacterSlots, Svc.Objects.Length);
        for (var i = 0; i < slots; i++)
        {
            if (Svc.Objects[i] is IPlayerCharacter player && player.EntityId != selfId) count++;
        }

        return count;
    }

    /// <summary>目前在哪座深宮第幾層（給設定頁「加入目前這層」用）；不在深宮或讀不到回 false。</summary>
    public static bool TryReadCurrentFloor(out byte deepDungeonId, out byte floor)
    {
        deepDungeonId = 0;
        floor = 0;
        if (Svc.Objects.LocalPlayer == null || !Svc.ClientState.IsLoggedIn) return false;
        if (IntendedUseOf(Svc.ClientState.TerritoryType) != DeepDungeonIntendedUse) return false;
        if (!TryReadNative(out _, out var director, out deepDungeonId, out floor, out _)) return false;
        return director && deepDungeonId != 0 && floor != 0;
    }

    /// <summary>地圖的 TerritoryIntendedUse；查不到回 0（不是深宮）。</summary>
    public static uint IntendedUseOf(uint territory)
    {
        if (territory == 0) return 0;
        if (IntendedUseByTerritory.TryGetValue(territory, out var cached)) return cached;

        var use = Svc.Data.GetExcelSheet<TerritoryType>().GetRowOrDefault(territory)?.TerritoryIntendedUse.RowId ?? 0u;
        IntendedUseByTerritory[territory] = use;
        return use;
    }

    /// <summary>DeepDungeon 表的台服名稱；查不到回「深宮 #id」。</summary>
    public static string DeepDungeonName(byte deepDungeonId)
    {
        if (deepDungeonId == 0) return "未知深宮";
        var name = Svc.Data.GetExcelSheet<Lumina.Excel.Sheets.DeepDungeon>().GetRowOrDefault(deepDungeonId)?.Name.ExtractText();
        return string.IsNullOrWhiteSpace(name) ? $"深宮 #{deepDungeonId}" : name;
    }
}
