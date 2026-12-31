using System;
using System.Collections.Generic;

namespace TCToolbox.Core;

/// <summary>主視窗的「用途領域」：跨分類的第二個維度，只影響篩選與排序，不影響模組行為與設定。</summary>
/// <remarks>
/// 🔴 零值是 <see cref="Unclassified"/>：領域表漏填的模組落在這裡、由 <see cref="ModuleDomains.Validate"/> 報 Error，
/// 列上與篩選列都看得到它，不會因為沒有領域而從畫面消失。
/// 數值只是列舉內部編號，順序以 <see cref="ModuleDomainInfo.DisplayOrder"/> 為準；領域不存檔。
/// </remarks>
public enum ModuleDomain
{
    Unclassified = 0,
    BagGlamour = 1,
    ShopTrade = 2,
    Retainer = 3,
    GuildLife = 4,
    Combat = 5,
    Duty = 6,
    PartyFinder = 7,
    Quest = 8,
    MoveMap = 9,
    UiInput = 10,
    System = 11,
}

/// <summary>領域的顯示資料（篩選列順序、標題、說明）。</summary>
public static class ModuleDomainInfo
{
    /// <summary>篩選列由左到右的順序，也是每個清單裡領域分組的固定順序（領域內再依固定編號排）。</summary>
    public static readonly ModuleDomain[] DisplayOrder =
    [
        ModuleDomain.BagGlamour,
        ModuleDomain.ShopTrade,
        ModuleDomain.Retainer,
        ModuleDomain.GuildLife,
        ModuleDomain.Combat,
        ModuleDomain.Duty,
        ModuleDomain.PartyFinder,
        ModuleDomain.Quest,
        ModuleDomain.MoveMap,
        ModuleDomain.UiInput,
        ModuleDomain.System,
        ModuleDomain.Unclassified,
    ];

    public static string Title(ModuleDomain domain) => domain switch
    {
        ModuleDomain.BagGlamour => "背包與投影",
        ModuleDomain.ShopTrade => "商店與交易",
        ModuleDomain.Retainer => "僱員與探險",
        ModuleDomain.GuildLife => "公會與生活",
        ModuleDomain.Combat => "戰鬥輔助",
        ModuleDomain.Duty => "副本與 PvP",
        ModuleDomain.PartyFinder => "招募板",
        ModuleDomain.Quest => "任務與進度",
        ModuleDomain.MoveMap => "移動與地圖",
        ModuleDomain.UiInput => "介面與輸入",
        ModuleDomain.System => "系統與艦隊",
        _ => "未分類",
    };

    /// <summary>排序鍵：<see cref="DisplayOrder"/> 內的位置；不在表內的排最後。</summary>
    public static int OrderOf(ModuleDomain domain)
    {
        for (var i = 0; i < DisplayOrder.Length; i++)
        {
            if (DisplayOrder[i] == domain) return i;
        }

        return DisplayOrder.Length;
    }
}

/// <summary>每個模組歸屬的用途領域（InternalName → 領域）。</summary>
/// <remarks>
/// 🔴 契約：每個模組恰好一個領域；新增模組要在表尾補一行（漏填由 <see cref="Validate"/> 報 Error、列上歸「未分類」）。
/// 鍵是 <see cref="TcModule.InternalName"/>；表裡有、這一版沒有的名字是正常的（已移除的模組）。
/// 領域只決定主視窗的篩選與排序，不是設定鍵；改歸屬不影響使用者設定。
/// </remarks>
public static class ModuleDomains
{
    private static readonly (string InternalName, ModuleDomain Domain)[] Table =
    [
        ("AutoInventoryTransfer", ModuleDomain.BagGlamour),
        ("AutoMerge", ModuleDomain.BagGlamour),
        ("CurrencyCapAlert", ModuleDomain.BagGlamour),
        ("OpenAllCoffers", ModuleDomain.BagGlamour),
        ("LetterCollectAll", ModuleDomain.BagGlamour),
        ("AutoMateriaRetrieveAll", ModuleDomain.BagGlamour),
        ("AutoMaterialize", ModuleDomain.BagGlamour),
        ("RepairAllContainers", ModuleDomain.BagGlamour),
        ("MoveGearsNotInSet", ModuleDomain.BagGlamour),
        ("OptimizedFreeCompanyChest", ModuleDomain.GuildLife),
        ("ShopDefaults", ModuleDomain.GuildLife),
        ("OptimizedFreeShop", ModuleDomain.ShopTrade),
        ("ShopDisplayRealItemIcon", ModuleDomain.ShopTrade),
        ("AutoShopPurchase", ModuleDomain.ShopTrade),
        ("DarkMatterRestockHint", ModuleDomain.ShopTrade),
        ("QuickSplitStacks", ModuleDomain.BagGlamour),
        ("QuickTrade", ModuleDomain.ShopTrade),
        ("CopyItemNameContextMenu", ModuleDomain.BagGlamour),
        ("HuijiWikiContextMenu", ModuleDomain.BagGlamour),
        ("GlamourSetRetrieve", ModuleDomain.BagGlamour),
        ("GlamourDuplicateCleanup", ModuleDomain.BagGlamour),
        ("GlamourStoreDuplicateGuard", ModuleDomain.BagGlamour),
        ("GlamourArmoireCleanup", ModuleDomain.BagGlamour),
        ("CabinetStoreAll", ModuleDomain.BagGlamour),
        ("TradeAllCollectables", ModuleDomain.BagGlamour),
        ("SaddlebagEntrustDuplicates", ModuleDomain.BagGlamour),
        ("InventoryDeclutter", ModuleDomain.BagGlamour),
        ("FastRetainerStore", ModuleDomain.Retainer),
        ("RetainerBatchRename", ModuleDomain.Retainer),
        ("RetainerBatchRetrieve", ModuleDomain.Retainer),
        ("CraftShoppingList", ModuleDomain.ShopTrade),
        ("TriadCardRecycle", ModuleDomain.BagGlamour),
        ("DiscardList", ModuleDomain.BagGlamour),
        ("OptimizedEnemyList", ModuleDomain.Combat),
        ("OptimizedTargetInfo", ModuleDomain.Combat),
        ("AutoRetarget", ModuleDomain.Combat),
        ("NearbyEnemies", ModuleDomain.Combat),
        ("FrontlineObjectivePanel", ModuleDomain.Duty),
        ("DeepDungeonChestTarget", ModuleDomain.Duty),
        ("AppraisalDiagnostics", ModuleDomain.Duty),
        ("AutoCheckFoodUsage", ModuleDomain.Combat),
        ("AutoRefocus", ModuleDomain.Combat),
        ("MarkerInPartyList", ModuleDomain.Combat),
        ("AutoPlayerCommend", ModuleDomain.Duty),
        ("DutyAnnounce", ModuleDomain.Duty),
        ("AutoClaimPVPRewards", ModuleDomain.Duty),
        ("PvpFrontlineRecords", ModuleDomain.Duty),
        ("OptimizedDutyFinderSetting", ModuleDomain.Duty),
        ("WeeklyBingoClickToOpen", ModuleDomain.Duty),
        ("WeeklyBingoAdvisor", ModuleDomain.Duty),
        ("ContentFinderCommand", ModuleDomain.Duty),
        ("FastContentsFinderRegister", ModuleDomain.Duty),
        ("RouletteRoleBonusNotice", ModuleDomain.Duty),
        ("AutoRefreshPartyFinder", ModuleDomain.PartyFinder),
        ("AutoJoinPartyFinder", ModuleDomain.PartyFinder),
        ("PFPageSizeCustomize", ModuleDomain.PartyFinder),
        ("PartyFinderFilter", ModuleDomain.PartyFinder),
        ("BetterPartyFinderSort", ModuleDomain.PartyFinder),
        ("NoAutoClosePartyFinder", ModuleDomain.PartyFinder),
        ("SelectableRecruitmentText", ModuleDomain.PartyFinder),
        ("FateTracker", ModuleDomain.MoveMap),
        ("FateLevelSync", ModuleDomain.MoveMap),
        ("QueueCombatTeleport", ModuleDomain.MoveMap),
        ("BetterFateProgressUI", ModuleDomain.MoveMap),
        ("HuntTrainOnMappy", ModuleDomain.MoveMap),
        ("AutoVeryEasyFirstBattle", ModuleDomain.Quest),
        ("MovementSpeedMultiplier", ModuleDomain.MoveMap),
        ("AutoFCWSDeliver", ModuleDomain.GuildLife),
        ("FcActionAutoUse", ModuleDomain.GuildLife),
        ("FastGrandCompanyExchange", ModuleDomain.GuildLife),
        ("AutoGardensWork", ModuleDomain.GuildLife),
        ("AutoGysahlGreens", ModuleDomain.GuildLife),
        ("CustomDeliveriesOverview", ModuleDomain.GuildLife),
        ("AutoCustomDeliveryResult", ModuleDomain.GuildLife),
        ("AutoRequestItemSubmit", ModuleDomain.Quest),
        ("AutoCrafterGathererManual", ModuleDomain.GuildLife),
        ("ARSwitcher", ModuleDomain.Retainer),
        ("VentureValueAdvisor", ModuleDomain.Retainer),
        ("ExpertDeliveryUnlock", ModuleDomain.GuildLife),
        ("SquadronRoutine", ModuleDomain.GuildLife),
        ("CharacterOverview", ModuleDomain.GuildLife),
        ("AutoHideBanners", ModuleDomain.UiInput),
        ("AutoHideNeedlessPopups", ModuleDomain.UiInput),
        ("AutoBlockTitleMovie", ModuleDomain.UiInput),
        ("OptimizedInteraction", ModuleDomain.MoveMap),
        ("AutoQuestAccept", ModuleDomain.Quest),
        ("AutoQTE", ModuleDomain.Quest),
        ("AutoConstantlyClick", ModuleDomain.UiInput),
        ("AutoAntiAfk", ModuleDomain.System),
        ("AutoIgnoreLoginLock", ModuleDomain.System),
        ("AutoCountPlayers", ModuleDomain.UiInput),
        ("NearbyInteractables", ModuleDomain.UiInput),
        ("ClickToMove", ModuleDomain.MoveMap),
        ("FlagCommands", ModuleDomain.MoveMap),
        ("AchievementProgressTracker", ModuleDomain.Quest),
        ("ChatCoordsOpenMap", ModuleDomain.MoveMap),
        ("LoginCommands", ModuleDomain.System),
        ("AetherCurrentTracker", ModuleDomain.MoveMap),
        ("AutoDisplayMSQProgress", ModuleDomain.Quest),
        ("AutoChangeKeyboardLayout", ModuleDomain.UiInput),
        ("LargerIMECandidates", ModuleDomain.UiInput),
        ("AutoNumericInputMax", ModuleDomain.UiInput),
        ("IconReference", ModuleDomain.UiInput),
        ("QuestionableStepOnMappy", ModuleDomain.MoveMap),
        ("NearbyOnMinimap", ModuleDomain.MoveMap),
        ("FleetEmergencyStop", ModuleDomain.System),
        ("FleetControlWatch", ModuleDomain.System),
        ("WorldTravelPanel", ModuleDomain.MoveMap),
        ("PluginUpdateNotice", ModuleDomain.System),
        ("DailyDutyTodo", ModuleDomain.Quest),
        ("PluginConfigBackup", ModuleDomain.System),
        ("NativeShortcutDock", ModuleDomain.UiInput),
        ("PluginToggleDtr", ModuleDomain.UiInput),
        ("RetainerEquipBest", ModuleDomain.Retainer),
        ("CharacterSettingsSync", ModuleDomain.System),
        ("TradeFillGear", ModuleDomain.ShopTrade),
        ("LoginErrorNoExit", ModuleDomain.System),
        ("RetainerStackConsolidate", ModuleDomain.Retainer),
        ("RegistrableItemUse", ModuleDomain.BagGlamour),
        ("DeepDungeonMovementAssist", ModuleDomain.Duty),
        ("DeepDungeonHeightOffset", ModuleDomain.Duty),
    ];

    private static readonly List<string> TableProblems = [];
    private static readonly Dictionary<string, ModuleDomain> ByName = Build();

    private static Dictionary<string, ModuleDomain> Build()
    {
        var map = new Dictionary<string, ModuleDomain>(Table.Length, StringComparer.Ordinal);
        foreach (var (name, domain) in Table)
        {
            if (domain == ModuleDomain.Unclassified)
                TableProblems.Add($"{name} 在領域表裡填了「未分類」");
            else if (!map.TryAdd(name, domain))
                TableProblems.Add($"{name} 在領域表裡出現不只一次");
        }

        return map;
    }

    /// <summary>這個模組的領域；表裡沒有回 <see cref="ModuleDomain.Unclassified"/>。</summary>
    public static ModuleDomain Get(string internalName) =>
        ByName.TryGetValue(internalName, out var domain) ? domain : ModuleDomain.Unclassified;

    /// <summary>啟動自檢：表本身的問題與漏填的模組各記一次 Error，回傳問題筆數。</summary>
    public static int Validate(IReadOnlyList<TcModule> modules)
    {
        var problems = 0;
        foreach (var problem in TableProblems)
        {
            Svc.Log.Error($"[TCToolbox] 模組領域表有誤：{problem}");
            problems++;
        }

        foreach (var module in modules)
        {
            if (ByName.ContainsKey(module.InternalName)) continue;
            Svc.Log.Error($"[TCToolbox] 模組 {module.InternalName} 沒有歸屬領域（主視窗歸「未分類」）；請在 ModuleDomains 表尾補一行。");
            problems++;
        }

        return problems;
    }
}
