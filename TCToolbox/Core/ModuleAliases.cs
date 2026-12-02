using System;
using System.Collections.Generic;

namespace TCToolbox.Core;

/// <summary>模組改名前用過的顯示名：只給主視窗搜尋比對，畫面上不顯示。</summary>
/// <remarks>鍵是 <see cref="TcModule.InternalName"/>；改顯示名時把舊名加進來，已列的不刪。</remarks>
public static class ModuleAliases
{
    private static readonly Dictionary<string, string[]> FormerNames = new(StringComparer.Ordinal)
    {
        ["AutoInventoryTransfer"] = ["自動物品頁面轉移"],
        ["AutoMaterialize"] = ["自動精製魔晶石"],
        ["ShopDefaults"] = ["商店介面預設值"],
        ["OptimizedFreeShop"] = ["報酬界面最佳化"],
        ["AutoShopPurchase"] = ["商店快速購買（預設）"],
        ["QuickTrade"] = ["快速交易"],
        ["InventoryDeclutter"] = ["背包一鍵清倉"],
        ["FastRetainerStore"] = ["僱員存取加速（同款全部）"],
        ["OptimizedEnemyList"] = ["敵對列表界面最佳化"],
        ["OptimizedTargetInfo"] = ["目標情報界面最佳化"],
        ["DeepDungeonChestTarget"] = ["深宮寶箱鎖定"],
        ["AppraisalDiagnostics"] = ["寶藏鑑定紀錄（只記錄）"],
        ["OptimizedDutyFinderSetting"] = ["任務搜索器設置最佳化"],
        ["FastContentsFinderRegister"] = ["任務搜尋器快速登記"],
        ["AutoRequestItemSubmit"] = ["自動繳交道具"],
        ["ExpertDeliveryUnlock"] = ["稀有品繳交解鎖"],
        ["AutoConstantlyClick"] = ["自動重複點擊"],
        ["QuestionableStepOnMappy"] = ["任務進度顯示到地圖與資訊列"],
        ["NearbyOnMinimap"] = ["附近的寶箱與風脈泉顯示到小地圖"],
    };

    /// <summary>這個模組的舊名；沒有改過名回空陣列。</summary>
    public static IReadOnlyList<string> Get(string internalName) =>
        FormerNames.TryGetValue(internalName, out var names) ? names : [];
}
