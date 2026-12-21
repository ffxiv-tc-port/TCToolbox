using System;
using System.Text;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using FFXIVClientStructs.FFXIV.Client.Game;

namespace TCToolbox.Core;

/// <summary>僱員裝備欄的原生小工具：在場守衛與唯一的搬移入口。</summary>
/// <remarks>
/// 🔴 契約：只在框架執行緒呼叫；out 出來的容器指標只在這一次呼叫內有效，不存欄位、不跨幀。
/// 🔴 <see cref="Move"/> 是本插件僱員換裝唯一呼叫 <c>MoveItemSlot</c> 的地方：同一次呼叫裡先跑完在場守衛，
/// <c>a6</c> 寫死 <see langword="true"/>（省略＝預設 false＝只改本機、不送封包）。
/// </remarks>
public static unsafe class RetainerGear
{
    /// <summary>「設定僱員裝備」視窗。</summary>
    public const string CharacterAddon = "RetainerCharacter";

    private static readonly string[] ConfirmAddons = ["SelectYesno", "SelectOk"];

    /// <summary>可以拿來給僱員穿的兵裝庫（不含腰帶與靈魂水晶）。</summary>
    public static readonly InventoryType[] ArmoryForRetainer =
    [
        InventoryType.ArmoryMainHand, InventoryType.ArmoryOffHand, InventoryType.ArmoryHead,
        InventoryType.ArmoryBody, InventoryType.ArmoryHands, InventoryType.ArmoryLegs,
        InventoryType.ArmoryFeets, InventoryType.ArmoryEar, InventoryType.ArmoryNeck,
        InventoryType.ArmoryWrist, InventoryType.ArmoryRings,
    ];

    /// <summary>玩家持有的全部裝備容器（判換下的珍稀物品收不收得回來）。</summary>
    public static readonly InventoryType[] PlayerHeldContainers =
    [
        InventoryType.Inventory1, InventoryType.Inventory2, InventoryType.Inventory3, InventoryType.Inventory4,
        InventoryType.EquippedItems,
        InventoryType.ArmoryMainHand, InventoryType.ArmoryOffHand, InventoryType.ArmoryHead,
        InventoryType.ArmoryBody, InventoryType.ArmoryHands, InventoryType.ArmoryLegs,
        InventoryType.ArmoryFeets, InventoryType.ArmoryEar, InventoryType.ArmoryNeck,
        InventoryType.ArmoryWrist, InventoryType.ArmoryRings, InventoryType.ArmorySoulCrystal,
    ];

    public static bool IsHq(InventoryItem* item) => (item->Flags & InventoryItem.ItemFlags.HighQuality) != 0;

    private static bool IsRetainerContainer(InventoryType type) =>
        type is >= InventoryType.RetainerPage1 and <= InventoryType.RetainerMarket;

    /// <summary>
    /// 取容器：僱員的容器要「已載入」（沒開僱員就是舊資料或空的），玩家自己的照 <c>CabinetStoreAll</c> 不看載入旗標。
    /// </summary>
    public static bool TryGetContainer(InventoryType type, out InventoryContainer* container)
    {
        var manager = InventoryManager.Instance();
        return IsRetainerContainer(type)
            ? InventoryScan.TryGet(manager, type, out container)
            : InventoryScan.TryGetIgnoringLoaded(manager, type, out container);
    }

    /// <summary>僱員裝備欄：已載入且至少有到靈魂水晶那格才算。</summary>
    public static bool TryGetEquipContainer(out InventoryContainer* container)
    {
        container = null;
        if (!TryGetContainer(InventoryType.RetainerEquippedItems, out var found)) return false;
        if (found->Size < RetainerGearRules.SlotCount) return false;

        container = found;
        return true;
    }

    /// <summary>讀一格的身分；容器沒載入或格號越界回 <see langword="false"/>，空格回 true 且 itemId＝0。</summary>
    public static bool TryReadSlot(InventoryType type, int slot, out uint itemId, out bool hq)
    {
        itemId = 0;
        hq = false;
        if (!TryGetContainer(type, out var container)) return false;
        if (slot < 0 || slot >= container->Size) return false;

        var item = container->GetInventorySlot(slot);
        if (item == null) return false;

        itemId = item->ItemId;
        hq = itemId != 0 && IsHq(item);
        return true;
    }

    public static int CountEmptyBagSlots()
    {
        var count = 0;
        foreach (var bag in InventoryScan.PlayerBags)
        {
            if (!TryGetContainer(bag, out var container)) continue;
            for (var i = 0; i < container->Size; i++)
            {
                var item = container->GetInventorySlot(i);
                if (item != null && item->ItemId == 0) count++;
            }
        }

        return count;
    }

    /// <summary>在 <paramref name="types"/> 裡找第一件同 ItemId、同 HQ 的道具。</summary>
    public static bool TryFind(InventoryType[] types, uint itemId, bool hq, out InventoryType type, out int slot)
    {
        type = InventoryType.Invalid;
        slot = -1;
        foreach (var t in types)
        {
            if (!TryGetContainer(t, out var container)) continue;
            for (var i = 0; i < container->Size; i++)
            {
                var item = container->GetInventorySlot(i);
                if (item == null || item->ItemId != itemId || IsHq(item) != hq) continue;
                type = t;
                slot = i;
                return true;
            }
        }

        return false;
    }

    /// <summary>數 <paramref name="types"/> 裡同 ItemId、同 HQ 的件數；任一容器沒載入回 -1（不知道不畫成 0）。</summary>
    public static int Count(InventoryType[] types, uint itemId, bool hq)
    {
        var total = 0;
        foreach (var t in types)
        {
            if (!TryGetContainer(t, out var container)) return -1;
            for (var i = 0; i < container->Size; i++)
            {
                var item = container->GetInventorySlot(i);
                if (item != null && item->ItemId == itemId && IsHq(item) == hq) total += (int)item->Quantity;
            }
        }

        return total;
    }

    /// <summary>有沒有任何確認框開著（出現就整條停、不按）。</summary>
    public static bool TryGetOpenConfirm(out string name)
    {
        foreach (var addon in ConfirmAddons)
        {
            if (!UiHelper.IsAnyAddonReady(addon)) continue;
            name = addon;
            return true;
        }

        name = string.Empty;
        return false;
    }

    /// <summary>
    /// 任務搜尋器排到（確認視窗開著、或已確認在等其他人）：開始前不給開始、套用中暫停。
    /// 只在排隊中（InDutyQueue）不算：排隊時換裝實機成功過。
    /// </summary>
    public static bool TryGetDutyPopBlock(out string reason)
    {
        if (UiHelper.IsAnyAddonReady("ContentsFinderConfirm") || Svc.Condition[ConditionFlag.WaitingForDutyFinder] ||
            Svc.Condition[ConditionFlag.WaitingForDuty])
        {
            reason = "任務搜尋器的副本已排到（確認視窗開著或等待其他人確認）";
            return true;
        }

        reason = string.Empty;
        return false;
    }

    /// <summary>
    /// 在場守衛：①裝備視窗開著且就緒 ②在傳喚鈴前 ③僱員裝備欄已載入 ④這一幀物件表裡有這位僱員 ⑤選取的僱員就是清單上那位。
    /// </summary>
    /// <param name="expectedRetainerId">擬清單時的 <c>RetainerId</c>；0＝只問「現在有沒有僱員在場」。</param>
    /// <param name="diagnostic">第 ④ 條不成立時給 log 的細節（物件表裡看得到的僱員物件），其餘為空。</param>
    /// <remarks>
    /// 🔴 第 ④ 條是部署閘門：沒傳喚僱員時呼叫 <c>MoveItemSlot</c> 是攔不到的原生崩潰。判不出一律當不成立。
    /// 結果不快取：每次搬移前在同一幀重跑。
    /// </remarks>
    public static bool CheckPresence(ulong expectedRetainerId, out string reason, out string diagnostic)
    {
        diagnostic = string.Empty;
        try
        {
            return CheckPresenceCore(expectedRetainerId, out reason, out diagnostic);
        }
        catch (Exception ex)
        {
            reason = $"在場檢查失敗（{ex.GetType().Name}）";
            diagnostic = ex.Message;
            return false;
        }
    }

    private static bool CheckPresenceCore(ulong expectedRetainerId, out string reason, out string diagnostic)
    {
        diagnostic = string.Empty;

        if (!Svc.ClientState.IsLoggedIn || Svc.Condition[ConditionFlag.BetweenAreas] ||
            Svc.Condition[ConditionFlag.BetweenAreas51])
        {
            reason = "正在切換區域或尚未登入";
            return false;
        }

        if (!UiHelper.IsAddonReady(CharacterAddon))
        {
            reason = "僱員裝備視窗沒有開著";
            return false;
        }

        if (!Svc.Condition[ConditionFlag.OccupiedSummoningBell])
        {
            reason = "不在傳喚鈴前";
            return false;
        }

        if (!TryGetEquipContainer(out _))
        {
            reason = "僱員裝備欄尚未載入";
            return false;
        }

        var manager = RetainerManager.Instance();
        if (manager == null || !manager->IsReady)
        {
            reason = "僱員資料尚未就緒";
            return false;
        }

        var selected = manager->LastSelectedRetainerId;
        if (selected == 0 || (expectedRetainerId != 0 && selected != expectedRetainerId))
        {
            reason = "目前選取的僱員不是清單上那位";
            return false;
        }

        var objectId = manager->RetainerObjectId;
        var obj = Svc.Objects.SearchByEntityId(objectId);
        if (obj == null || obj.ObjectKind != ObjectKind.Retainer)
        {
            reason = "無法確認僱員在場";
            diagnostic = DescribeRetainerObjects(objectId);
            return false;
        }

        reason = string.Empty;
        return true;
    }

    /// <summary>在傳喚鈴前、物件表裡看得到選取的那位僱員（不要求裝備視窗）；只拿來判快照，不當搬移的閘門。</summary>
    public static bool TryGetSummonedRetainer(out ulong retainerId, out uint objectId)
    {
        retainerId = 0;
        objectId = 0;
        try
        {
            if (!Svc.ClientState.IsLoggedIn || !Svc.Condition[ConditionFlag.OccupiedSummoningBell] ||
                Svc.Condition[ConditionFlag.BetweenAreas] || Svc.Condition[ConditionFlag.BetweenAreas51]) return false;

            var manager = RetainerManager.Instance();
            if (manager == null || !manager->IsReady || manager->LastSelectedRetainerId == 0) return false;

            retainerId = manager->LastSelectedRetainerId;
            objectId = manager->RetainerObjectId;
            var obj = Svc.Objects.SearchByEntityId(objectId);
            return obj != null && obj.ObjectKind == ObjectKind.Retainer;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>給 log 的一行：RetainerObjectId 與這一幀物件表裡所有僱員物件的 EntityId。</summary>
    private static string DescribeRetainerObjects(uint objectId)
    {
        var sb = new StringBuilder();
        sb.Append("RetainerObjectId=0x").Append(objectId.ToString("X"));
        sb.Append("；物件表裡的僱員物件：");
        var any = false;
        foreach (var o in Svc.Objects)
        {
            if (o.ObjectKind != ObjectKind.Retainer) continue;
            if (any) sb.Append('、');
            sb.Append("0x").Append(o.EntityId.ToString("X"));
            any = true;
        }

        if (!any) sb.Append("（沒有）");
        return sb.ToString();
    }

    /// <summary>
    /// 本插件僱員換裝唯一的搬移入口：先在同一幀重跑在場守衛與確認框檢查，全部成立才呼叫 <c>MoveItemSlot(…, a6: true)</c>。
    /// </summary>
    /// <param name="result"><c>MoveItemSlot</c> 的回傳值；沒呼叫時為 -1。</param>
    /// <param name="reason">沒呼叫或呼叫失敗的原因（給聊天欄與 log）。</param>
    /// <returns>有呼叫且回傳 0。</returns>
    public static bool Move(
        ulong expectedRetainerId, InventoryType source, int sourceSlot, InventoryType destination, int destinationSlot,
        out int result, out string reason, out string diagnostic)
    {
        result = -1;
        if (!CheckPresence(expectedRetainerId, out reason, out diagnostic)) return false;

        if (TryGetOpenConfirm(out var confirm))
        {
            reason = $"出現確認框（{confirm}）";
            return false;
        }

        if (InventoryManager.MemberFunctionPointers.MoveItemSlot == null)
        {
            reason = "MoveItemSlot 特徵碼沒有解析出來";
            return false;
        }

        var manager = InventoryManager.Instance();
        if (manager == null)
        {
            reason = "取不到 InventoryManager";
            return false;
        }

        result = manager->MoveItemSlot(source, (ushort)sourceSlot, destination, (ushort)destinationSlot, a6: true);
        if (result != 0)
        {
            reason = $"MoveItemSlot 回傳 {result}";
            return false;
        }

        reason = string.Empty;
        return true;
    }
}
