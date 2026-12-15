using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using TCToolbox.Core;
using TcUiKit;

namespace TCToolbox.Modules;

/// <summary>
/// 6級黑暗物質備料提示：有賣 6級黑暗物質的 NPC 商店開著時，照背包裡的黑暗物質晶簇算要備多少。
/// </summary>
/// <remarks>
/// 本檔契約：只讀背包與資料表，不買、不按任何東西（購買一律手動，和「商店快速購買」不自動花錢同一條線）。
/// 哪間商店有賣看 GilShopItem 資料表，不讀商店視窗版面；晶簇與黑暗物質的比例從魔導機械修理材料的配方讀，
/// 配方之間對不上就不估算。原生指標只在事件回呼與當幀用，不存。
/// </remarks>
public sealed unsafe class DarkMatterRestockHint : TcModule
{
    public const string ModuleInternalName = "DarkMatterRestockHint";

    public override string InternalName => ModuleInternalName;
    public override string DisplayName => "6級黑暗物質備料提示";

    public override string Description =>
        "開著有賣 6級黑暗物質的 NPC 商店、而且背包裡有黑暗物質晶簇時，在商店視窗上方提示："
        + "晶簇做成魔導機械修理材料要幾個 6級黑暗物質、身上有幾個、還缺幾個。只顯示，不會自動購買。";

    public override ModuleCategory Category => ModuleCategory.Inventory;

    internal const uint DarkMatterItemId = 10386;
    internal const uint ClusterItemId = 10335;
    internal const uint RepairMaterialItemId = 10373;

    private const string ShopAddon = "Shop";

    /// <summary>商店視窗開著（PostSetup 到 PreFinalize 之間）。</summary>
    private bool shopOpen;

    /// <summary>這次開著的商店有沒有賣 6級黑暗物質（判到商店編號後才定）。</summary>
    private bool shopSellsDarkMatter;

    /// <summary>這次開窗判商店編號的次數；判不到就在畫面上幾幀內重試，不靠 PostSetup 那一刻剛好就緒。</summary>
    private int resolveAttempts;

    private const int MaxResolveAttempts = 10;
    private bool loggedUnresolved;

    private string hintLine = string.Empty;
    private string hintTooltip = string.Empty;
    private bool hintVisible;

    private static HashSet<uint>? shopsSelling;
    private static DarkMatterMath.Ratio? ratio;
    private readonly HashSet<uint> loggedShops = [];

    /// <summary>純資料運算：不碰遊戲記憶體，可離線測。</summary>
    internal static class DarkMatterMath
    {
        /// <param name="Cluster">每份配方用幾個晶簇。</param>
        /// <param name="DarkMatter">每份配方用幾個 6級黑暗物質。</param>
        /// <param name="Consistent">所有配方的比例都一樣（不一樣就不估算）。</param>
        internal sealed record Ratio(int Cluster, int DarkMatter, int Recipes, bool Consistent);

        internal static Ratio ReadRatio(ExcelModule excel)
        {
            int? cluster = null, darkMatter = null;
            var recipes = 0;
            var consistent = true;

            foreach (var recipe in excel.GetSheet<Recipe>())
            {
                if (recipe.ItemResult.RowId != RepairMaterialItemId) continue;

                recipes++;
                int c = 0, d = 0;
                var slots = Math.Min(recipe.Ingredient.Count, recipe.AmountIngredient.Count);
                for (var i = 0; i < slots; i++)
                {
                    var id = recipe.Ingredient[i].RowId;
                    if (id == ClusterItemId) c += recipe.AmountIngredient[i];
                    else if (id == DarkMatterItemId) d += recipe.AmountIngredient[i];
                }

                if (c <= 0 || d <= 0 || (cluster is { } pc && pc != c) || (darkMatter is { } pd && pd != d)) consistent = false;
                cluster ??= c;
                darkMatter ??= d;
            }

            return new Ratio(cluster ?? 0, darkMatter ?? 0, recipes, consistent && recipes > 0);
        }

        /// <summary>有賣 <paramref name="itemId"/> 的 GilShop 列號。</summary>
        internal static HashSet<uint> ShopsSelling(ExcelModule excel, uint itemId)
        {
            var shops = new HashSet<uint>();
            foreach (var shop in excel.GetSubrowSheet<GilShopItem>())
            {
                foreach (var entry in shop)
                {
                    if (entry.Item.RowId != itemId) continue;

                    shops.Add(shop.RowId);
                    break;
                }
            }

            return shops;
        }

        /// <summary>晶簇全做成修理材料要幾個 6級黑暗物質、還缺幾個。比例不可用時回 null。</summary>
        internal static (long Need, long Missing)? Compute(long clusters, long owned, Ratio ratio)
        {
            if (!ratio.Consistent || ratio.Cluster <= 0 || ratio.DarkMatter <= 0 || clusters < 0) return null;

            var need = clusters / ratio.Cluster * ratio.DarkMatter;
            return (need, Math.Max(0, need - Math.Max(0, owned)));
        }
    }

    protected override void OnEnable()
    {
        shopOpen = false;
        shopSellsDarkMatter = false;
        Svc.AddonLifecycle.RegisterListener(AddonEvent.PostSetup, ShopAddon, OnShopSetup);
        Svc.AddonLifecycle.RegisterListener(AddonEvent.PreFinalize, ShopAddon, OnShopFinalize);
        Svc.PluginInterface.UiBuilder.Draw += Draw;
    }

    protected override void OnDisable()
    {
        Svc.AddonLifecycle.UnregisterListener(OnShopSetup);
        Svc.AddonLifecycle.UnregisterListener(OnShopFinalize);
        Svc.PluginInterface.UiBuilder.Draw -= Draw;
        shopOpen = false;
        shopSellsDarkMatter = false;
        hintVisible = false;
    }

    private void OnShopSetup(AddonEvent type, AddonArgs args)
    {
        shopOpen = true;
        shopSellsDarkMatter = false;
        hintVisible = false;
        resolveAttempts = 0;
        Throttle.Reset("DarkMatterRestockHint-Resolve");
        Throttle.Reset("DarkMatterRestockHint-Refresh");
    }

    private void OnShopFinalize(AddonEvent type, AddonArgs args)
    {
        shopOpen = false;
        shopSellsDarkMatter = false;
        hintVisible = false;
    }

    /// <summary>判這次開著的商店有沒有賣 6級黑暗物質；判到編號或試滿次數就停。</summary>
    private void ResolveShop()
    {
        resolveAttempts++;
        try
        {
            var shopId = CurrentGilShopId();
            if (shopId == 0)
            {
                if (resolveAttempts >= MaxResolveAttempts && !loggedUnresolved)
                {
                    loggedUnresolved = true;
                    Svc.Log.Information($"[{InternalName}] 商店開著但讀不到 GilShop 編號（試了 {resolveAttempts} 次），這間不顯示備料提示；本次啟動只記這一次。");
                }

                return;
            }

            resolveAttempts = MaxResolveAttempts;
            shopsSelling ??= DarkMatterMath.ShopsSelling(Svc.Data.Excel, DarkMatterItemId);
            shopSellsDarkMatter = shopsSelling.Contains(shopId);
            if (shopSellsDarkMatter && loggedShops.Add(shopId))
                Svc.Log.Information($"[{InternalName}] 商店 {shopId} 有賣 6級黑暗物質（資料表共 {shopsSelling.Count} 間），開始顯示備料提示。");
        }
        catch (Exception ex)
        {
            resolveAttempts = MaxResolveAttempts;
            shopSellsDarkMatter = false;
            Svc.Log.Warning(ex, $"[{InternalName}] 判斷商店有沒有賣 6級黑暗物質時失敗，這次不顯示提示。");
        }
    }

    /// <summary>目前開著的 NPC 商店對應的 GilShop 列號；不是 GilShop（或讀不到）回 0。</summary>
    private static uint CurrentGilShopId()
    {
        var proxy = ShopEventHandler.AgentProxy.Instance();
        if (proxy == null || proxy->Handler == null) return 0;

        var id = proxy->Handler->EventHandler.Info.EventId;
        return id.ContentId == EventHandlerContent.Shop ? id.Id : 0;
    }

    private void Draw()
    {
        if (!shopOpen) return;

        var addon = UiHelper.GetAddon(ShopAddon);
        if (!UiHelper.IsReady(addon)) return;

        if (resolveAttempts < MaxResolveAttempts && Throttle.Pass("DarkMatterRestockHint-Resolve", 200)) ResolveShop();
        if (!shopSellsDarkMatter) return;

        if (Throttle.Pass("DarkMatterRestockHint-Refresh", 500)) Refresh();
        if (!hintVisible) return;

        if (UiHelper.BeginAboveAddon("###TCToolboxDarkMatterHint", addon))
        {
            ImGui.TextColored(new Vector4(1f, 0.85f, 0.35f, 1f), hintLine);
            if (ImGui.IsItemHovered()) TcUi.Tooltip(hintTooltip);
        }

        ImGui.End();
    }

    private void Refresh()
    {
        hintVisible = false;

        var inventory = InventoryManager.Instance();
        if (inventory == null) return;

        var clusters = (long)inventory->GetInventoryItemCount(ClusterItemId);
        if (clusters <= 0) return;

        try
        {
            ratio ??= DarkMatterMath.ReadRatio(Svc.Data.Excel);
        }
        catch (Exception ex)
        {
            Svc.Log.Warning(ex, $"[{InternalName}] 讀魔導機械修理材料配方失敗，不估算。");
            ratio = new DarkMatterMath.Ratio(0, 0, 0, false);
        }

        var owned = (long)inventory->GetInventoryItemCount(DarkMatterItemId);
        var cluster = ItemNames.Get(ClusterItemId);
        var darkMatter = ItemNames.Get(DarkMatterItemId);
        var result = DarkMatterMath.Compute(clusters, owned, ratio);

        hintLine = result is { } r
            ? $"{cluster} {clusters} → 需要 {r.Need} 個{darkMatter}，身上 {owned}，" + (r.Missing > 0 ? $"缺 {r.Missing}" : "已經夠了")
            : $"{cluster} {clusters} → 需要幾個{darkMatter}：?（配方資料對不上，不估算）";
        hintTooltip = (result != null
                          ? $"依據：魔導機械修理材料的配方是{cluster} {ratio.Cluster}＋{darkMatter} {ratio.DarkMatter}（遊戲資料共 {ratio.Recipes} 份配方，比例都一樣）。"
                          : $"魔導機械修理材料的配方（遊戲資料共 {ratio.Recipes} 份）裡，{cluster}和{darkMatter}的比例不一致或讀不到，所以不估算。")
                      + "\n只算背包裡的數量，不含僱員與陸行鳥鞍囊。這裡只提示，不會自動購買。";
        hintVisible = true;
    }
}
