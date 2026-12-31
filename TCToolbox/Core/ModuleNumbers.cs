using System;
using System.Collections.Generic;

namespace TCToolbox.Core;

/// <summary>每個模組的固定編號（主視窗列上的 <c>#12</c>、搜尋框打編號直接找到）。</summary>
/// <remarks>
/// 🔴 契約：編過的號永不改；模組刪掉後那一行<b>留在表裡</b>（號碼作廢、不重用）；新模組取表內最大號＋1。
/// 鍵是 <see cref="TcModule.InternalName"/>（存檔用、本來就不能改），不是顯示名或類別名。
/// 表裡有、這一版沒有的模組名是正常的（已移除的模組）；反過來就是漏編，由 <see cref="Validate"/> 報 Error。
/// </remarks>
public static class ModuleNumbers
{
    /// <summary>查不到或編號重複時列上顯示的字：「不知道」要看得見，不畫成 0 或空白。</summary>
    public const string UnknownLabel = "#?";

    private static readonly (string InternalName, int Number)[] Table =
    [
        ("AutoInventoryTransfer", 1),
        ("AutoMerge", 2),
        ("CurrencyCapAlert", 3),
        ("OpenAllCoffers", 4),
        ("LetterCollectAll", 5),
        ("AutoMateriaRetrieveAll", 6),
        ("AutoMaterialize", 7),
        ("RepairAllContainers", 8),
        ("MoveGearsNotInSet", 9),
        ("OptimizedFreeCompanyChest", 10),
        ("ShopDefaults", 11),
        ("OptimizedFreeShop", 12),
        ("ShopDisplayRealItemIcon", 13),
        ("AutoShopPurchase", 14),
        ("DarkMatterRestockHint", 15),
        ("QuickSplitStacks", 16),
        ("QuickTrade", 17),
        ("CopyItemNameContextMenu", 18),
        ("HuijiWikiContextMenu", 19),
        ("GlamourSetRetrieve", 20),
        ("GlamourDuplicateCleanup", 21),
        ("GlamourStoreDuplicateGuard", 22),
        ("GlamourArmoireCleanup", 23),
        ("CabinetStoreAll", 24),
        ("TradeAllCollectables", 25),
        ("SaddlebagEntrustDuplicates", 26),
        ("InventoryDeclutter", 27),
        ("FastRetainerStore", 28),
        ("RetainerBatchRename", 29),
        ("RetainerBatchRetrieve", 30),
        ("CraftShoppingList", 31),
        ("TriadCardRecycle", 32),
        ("DiscardList", 33),
        ("OptimizedEnemyList", 34),
        ("OptimizedTargetInfo", 35),
        ("AutoRetarget", 36),
        ("NearbyEnemies", 37),
        ("FrontlineObjectivePanel", 38),
        ("DeepDungeonChestTarget", 39),
        ("AppraisalDiagnostics", 40),
        ("AutoCheckFoodUsage", 41),
        ("AutoRefocus", 42),
        ("MarkerInPartyList", 43),
        ("AutoPlayerCommend", 44),
        ("DutyAnnounce", 45),
        ("AutoClaimPVPRewards", 46),
        ("PvpFrontlineRecords", 47),
        ("OptimizedDutyFinderSetting", 48),
        ("WeeklyBingoClickToOpen", 49),
        ("WeeklyBingoAdvisor", 50),
        ("ContentFinderCommand", 51),
        ("FastContentsFinderRegister", 52),
        ("RouletteRoleBonusNotice", 53),
        ("AutoRefreshPartyFinder", 54),
        ("AutoJoinPartyFinder", 55),
        ("PFPageSizeCustomize", 56),
        ("PartyFinderFilter", 57),
        ("BetterPartyFinderSort", 58),
        ("NoAutoClosePartyFinder", 59),
        ("SelectableRecruitmentText", 60),
        ("FateTracker", 61),
        ("FateLevelSync", 62),
        ("QueueCombatTeleport", 63),
        ("BetterFateProgressUI", 64),
        ("HuntTrainOnMappy", 65),
        ("PalacePalOnMappy", 66), // 已移除：深層迷宮沒有遊戲地圖，標記放不上去
        ("AutoVeryEasyFirstBattle", 67),
        ("MovementSpeedMultiplier", 68),
        ("AutoFCWSDeliver", 69),
        ("FcActionAutoUse", 70),
        ("FastGrandCompanyExchange", 71),
        ("AutoGardensWork", 72),
        ("AutoGysahlGreens", 73),
        ("CustomDeliveriesOverview", 74),
        ("AutoCustomDeliveryResult", 75),
        ("AutoRequestItemSubmit", 76),
        ("AutoCrafterGathererManual", 77),
        ("ARSwitcher", 78),
        ("VentureValueAdvisor", 79),
        ("ExpertDeliveryUnlock", 80),
        ("SquadronRoutine", 81),
        ("CharacterOverview", 82),
        ("AutoHideBanners", 83),
        ("AutoHideNeedlessPopups", 84),
        ("AutoBlockTitleMovie", 85),
        ("OptimizedInteraction", 86),
        ("AutoQuestAccept", 87),
        ("AutoQTE", 88),
        ("AutoConstantlyClick", 89),
        ("AutoAntiAfk", 90),
        ("AutoIgnoreLoginLock", 91),
        ("AutoCountPlayers", 92),
        ("NearbyInteractables", 93),
        ("ClickToMove", 94),
        ("FlagCommands", 95),
        ("AchievementProgressTracker", 96),
        ("ChatCoordsOpenMap", 97),
        ("LoginCommands", 98),
        ("AetherCurrentTracker", 99),
        ("AutoDisplayMSQProgress", 100),
        ("AutoChangeKeyboardLayout", 101),
        ("LargerIMECandidates", 102),
        ("AutoNumericInputMax", 103),
        ("IconReference", 104),
        ("QuestionableStepOnMappy", 105),
        ("NearbyOnMinimap", 106),
        ("FleetEmergencyStop", 107),
        ("FleetControlWatch", 108),
        ("WorldTravelPanel", 109),
        ("PluginUpdateNotice", 110),
        ("DailyDutyTodo", 111),
        ("PluginConfigBackup", 112),
        ("NativeShortcutDock", 113),
        ("PluginToggleDtr", 114),
        ("RetainerEquipBest", 115),
        ("CharacterSettingsSync", 116),
        ("TradeFillGear", 117),
        ("LoginErrorNoExit", 118),
        ("RetainerStackConsolidate", 119),
        ("RegistrableItemUse", 120),
        ("DeepDungeonMovementAssist", 121),
        ("DeepDungeonHeightOffset", 122),
    ];

    private static readonly Dictionary<string, int> NumberByName = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, string> LabelByName = new(StringComparer.Ordinal);
    private static readonly List<string> TableProblems = [];

    static ModuleNumbers()
    {
        var namesByNumber = new Dictionary<int, List<string>>();
        var seenNames = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, number) in Table)
        {
            if (number <= 0)
            {
                TableProblems.Add($"{name} 的編號 {number} 不是正整數");
                continue;
            }

            if (!seenNames.Add(name))
            {
                TableProblems.Add($"{name} 在編號表裡出現不只一次");
                NumberByName.Remove(name);
                continue;
            }

            if (!namesByNumber.TryGetValue(number, out var names))
                namesByNumber[number] = names = [];
            names.Add(name);
            NumberByName[name] = number;
        }

        // 重複的號兩邊都不認：猜哪一個才是原主等於把錯的號顯示給使用者。
        foreach (var (number, names) in namesByNumber)
        {
            if (names.Count < 2) continue;
            TableProblems.Add($"編號 #{number} 重複：{string.Join("、", names)}");
            foreach (var name in names) NumberByName.Remove(name);
        }

        var max = 0;
        foreach (var (name, number) in NumberByName)
        {
            LabelByName[name] = $"#{number}";
            max = Math.Max(max, number);
        }

        WidestLabel = "#" + new string('0', Math.Max(3, max.ToString().Length));
    }

    /// <summary>量欄寬用的樣本字串（最大號的位數，至少三位）。</summary>
    public static string WidestLabel { get; }

    /// <summary>這個模組的固定編號；沒編或編號重複回 <see langword="false"/>。</summary>
    public static bool TryGet(string internalName, out int number) => NumberByName.TryGetValue(internalName, out number);

    /// <summary>列上顯示的編號字串（例 <c>#12</c>），查不到回 <see cref="UnknownLabel"/>。每幀可呼叫、不配置。</summary>
    public static string Label(string internalName) =>
        LabelByName.TryGetValue(internalName, out var label) ? label : UnknownLabel;

    /// <summary>啟動自檢：表本身的問題與漏編的模組各記一次 Error，回傳問題筆數。</summary>
    public static int Validate(IReadOnlyList<TcModule> modules)
    {
        var problems = 0;
        foreach (var problem in TableProblems)
        {
            Svc.Log.Error($"[TCToolbox] 模組編號表有誤：{problem}（列上改顯示 {UnknownLabel}）");
            problems++;
        }

        foreach (var module in modules)
        {
            if (IsInTable(module.InternalName)) continue;
            Svc.Log.Error($"[TCToolbox] 模組 {module.InternalName} 沒有固定編號（列上顯示 {UnknownLabel}）；請在 ModuleNumbers 表尾補上最大號＋1。");
            problems++;
        }

        return problems;

        static bool IsInTable(string name)
        {
            foreach (var (tableName, _) in Table)
            {
                if (string.Equals(tableName, name, StringComparison.Ordinal)) return true;
            }

            return false;
        }
    }
}
