using FFXIVClientStructs.FFXIV.Client.Game;

namespace TCToolbox.Core;

/// <summary>取得背包類容器並判斷「能不能走訪」的唯一入口；本插件不在別處直接呼叫 <c>GetInventoryContainer</c>。</summary>
/// <remarks>
/// 🔴 判的是 <c>Items</c> 不是 <c>GetInventorySlot</c> 的回傳值：<c>Items</c> 為 null 而 <c>Size &gt; 0</c> 時，
/// <c>GetInventorySlot(i)</c> 回的是「null＋偏移」的非 null 假指標，判空一定通過，解參考就是攔不到的 AVE。
/// 🔴 契約：out 出來的指標只在這一次呼叫、這一幀內有效；不可存進欄位、不可跨 await 或延後工作。
/// <c>Size</c> 刻意不在這裡擋：走訪一律以 <c>Size</c> 為上界、單格存取各自判格號範圍；
/// 在這裡擋會把「空容器」改判成「讀不到」，回傳「不知道」的呼叫端語意會跟著變。
/// </remarks>
internal static unsafe class InventoryScan
{
    // 契約：順序固定（有呼叫端依這個順序走訪、取回或找空格）；陣列共用，呼叫端不可改寫內容。

    /// <summary>玩家背包四頁（不含水晶頁）。</summary>
    public static readonly InventoryType[] PlayerBags =
        [InventoryType.Inventory1, InventoryType.Inventory2, InventoryType.Inventory3, InventoryType.Inventory4];

    /// <summary>陸行鳥鞍囊四頁（含豪華鞍囊；沒訂閱的人後兩頁不會載入）。</summary>
    public static readonly InventoryType[] SaddleBags =
    [
        InventoryType.SaddleBag1, InventoryType.SaddleBag2,
        InventoryType.PremiumSaddleBag1, InventoryType.PremiumSaddleBag2,
    ];

    /// <summary>僱員的七個道具頁（不含僱員的水晶／貨幣／裝備欄／市場）。</summary>
    public static readonly InventoryType[] RetainerPages =
    [
        InventoryType.RetainerPage1, InventoryType.RetainerPage2, InventoryType.RetainerPage3,
        InventoryType.RetainerPage4, InventoryType.RetainerPage5, InventoryType.RetainerPage6,
        InventoryType.RetainerPage7,
    ];

    /// <summary>容器存在、已載入、格位陣列已配置才回 <see langword="true"/>。</summary>
    public static bool TryGet(InventoryManager* manager, InventoryType type, out InventoryContainer* container)
        => TryGetCore(manager, type, requireLoaded: true, out container);

    /// <summary>同 <see cref="TryGet"/> 但不看 <c>IsLoaded</c>：只給刻意要跟別的插件或既有判斷看同一份資料的呼叫端。</summary>
    public static bool TryGetIgnoringLoaded(InventoryManager* manager, InventoryType type, out InventoryContainer* container)
        => TryGetCore(manager, type, requireLoaded: false, out container);

    /// <summary>純判斷，不呼叫任何原生函式；<paramref name="container"/> 為 null 時不解參考。</summary>
    internal static bool IsWalkable(InventoryContainer* container, bool requireLoaded)
    {
        if (container == null) return false;
        if (requireLoaded && !container->IsLoaded) return false;
        return container->Items != null;
    }

    /// <summary>依 <paramref name="types"/> 的順序找第一個空格；容器判法同 <see cref="TryGet"/>。找不到回 false、<paramref name="type"/>＝Invalid、<paramref name="slot"/>＝-1。</summary>
    public static bool TryFindEmptySlot(InventoryManager* manager, InventoryType[] types, out InventoryType type, out int slot)
    {
        type = InventoryType.Invalid;
        slot = -1;

        foreach (var candidate in types)
        {
            if (!TryGet(manager, candidate, out var container)) continue;

            for (var i = 0; i < container->Size; i++)
            {
                var item = container->GetInventorySlot(i);
                if (item == null || item->ItemId != 0) continue;

                type = candidate;
                slot = i;
                return true;
            }
        }

        return false;
    }

    private static bool TryGetCore(InventoryManager* manager, InventoryType type, bool requireLoaded, out InventoryContainer* container)
    {
        container = null;
        if (manager == null) return false;

        var found = manager->GetInventoryContainer(type);
        if (!IsWalkable(found, requireLoaded)) return false;

        container = found;
        return true;
    }
}
