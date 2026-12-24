using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Components;
using Dalamud.Interface.Windowing;
using TCToolbox.Core;
using TCToolbox.Modules;
using TcUiKit;

namespace TCToolbox.Windows;

public sealed class MainWindow : Window
{
    private readonly Plugin plugin;

    public MainWindow(Plugin plugin) : base("TC Toolbox###TCToolboxMain")
    {
        this.plugin = plugin;
    }

    public override void PreDraw()
    {
        SizeConstraints = UiScale.MinWindowSize(560, 320);
        base.PreDraw();
    }

    public override void Draw()
    {
        HelpText.Fold("台服雜項 QoL 模組集。每個模組獨立開關（預設關閉），變更即時生效並自動存檔。");
        DrawHotkeyConflicts();
        if (PluginConfigBackup.BannerText is { } backupBanner) ImGui.TextColored(NoticeWarnColor, backupBanner);
        DrawToolbar();
        DrawDomainBar();
        ImGui.Separator();
        ImGui.Spacing();

        numberColumnWidth = ImGui.CalcTextSize(ModuleNumbers.WidestLabel).X;

        if (!ImGui.BeginTabBar("##TCToolboxCategories")) return;

        try
        {
            // 🔴 順序即優先度：「常用」放最前面，因為它的存在理由就是「不必在分頁間找」。
            //    「啟動中」緊接在後：它回答的是「我現在到底開著什麼」，那是掃視型的問題。
            //    「手動觸發」與「全部」是跨分類的篩選，放在四個分類分頁的右邊。
            DrawFavoritesTab();
            DrawActiveTab();

            foreach (var category in ModuleCategoryInfo.DisplayOrder)
                DrawCategoryTab(category);

            DrawManualTab();
            DrawAllTab();
        }
        finally
        {
            ImGui.EndTabBar();
        }
    }

    /// <summary>一個分頁＋它的內容捲動區：與 <c>ImRaii.TabItem</c>＋<c>ImRaii.Child</c> 同樣的開關順序，但不配置結束物件。</summary>
    /// <remarks>分頁沒開時不開捲動區；開了就一定在 <see cref="Dispose"/> 依序關捲動區與分頁。</remarks>
    private readonly ref struct TabPage
    {
        private readonly bool tabOpen;

        public TabPage(string label, ImGuiTabItemFlags flags, string childId)
        {
            tabOpen = ImGui.BeginTabItem(label, flags);
            Visible = tabOpen && ImGui.BeginChild(childId, Vector2.Zero, false);
        }

        /// <summary>分頁選中而且捲動區看得到＝要畫內容。</summary>
        public bool Visible { get; }

        public void Dispose()
        {
            if (!tabOpen) return;
            ImGui.EndChild();
            ImGui.EndTabItem();
        }
    }

    /// <summary>帶計數的分頁標題（含 <c>###</c> 固定 id）：計數沒變就沿用上次組好的字串。</summary>
    private sealed class CountedTitle(Func<int, int, string> build)
    {
        private int first = -1;
        private int second = -1;
        private string text = string.Empty;

        public string Get(int a, int b)
        {
            if (a != first || b != second)
            {
                first = a;
                second = b;
                text = build(a, b);
            }

            return text;
        }
    }

    private readonly CountedTitle favoritesTitle = new(static (count, _) => count > 0 ? $"常用 ({count})###tab-Favorites" : "常用###tab-Favorites");
    private readonly CountedTitle activeTitle = new(static (count, _) => count > 0 ? $"啟動中 ({count})###tab-Active" : "啟動中###tab-Active");
    private readonly CountedTitle manualTitle = new(static (enabled, total) => $"手動觸發 ({enabled}/{total})###tab-Manual");
    private readonly CountedTitle allTitle = new(static (enabled, total) => $"全部 ({enabled}/{total})###tab-All");

    /// <summary>一個分類分頁用到的固定字串（分頁 id、捲動區 id、標題、「啟動中」頁上指回它的標籤）。</summary>
    private sealed class CategoryStrings
    {
        public CategoryStrings(ModuleCategory category)
        {
            var id = ModuleCategoryInfo.Id(category);
            var title = ModuleCategoryInfo.Title(category);
            TabId = $"tab-{id}";
            ChildId = $"##scroll-{id}";
            Title = new CountedTitle((enabled, total) => $"{title} ({enabled}/{total})###tab-{id}");
            TagLabel = $"［{title}］###tag-tab-{id}";
            TagTooltip = $"這個模組平常在「{title}」分頁上。點一下跳過去。";
        }

        public string TabId { get; }
        public string ChildId { get; }
        public CountedTitle Title { get; }
        public string TagLabel { get; }
        public string TagTooltip { get; }
    }

    private readonly Dictionary<ModuleCategory, CategoryStrings> categoryStrings = new();

    private CategoryStrings StringsFor(ModuleCategory category)
    {
        if (!categoryStrings.TryGetValue(category, out var strings))
            categoryStrings[category] = strings = new CategoryStrings(category);
        return strings;
    }

    /// <summary>
    /// 下一次要跳到哪一個分頁。<c>null</c>＝沒有人在要求跳頁。
    /// </summary>
    /// <remarks>
    /// 📌 存的是 <c>###</c> 後面那段<b>固定的英文 id</b>（例如 <c>tab-Inventory</c>），
    /// 不是分頁標題——標題帶著會變的數字。
    /// </remarks>
    private string? pendingTabId;

    /// <summary>這個分頁這一幀要不要被強制選取。</summary>
    /// <remarks>
    /// 🔴 <b>認領之後一定要清掉。</b>不清的話 <see cref="ImGuiTabItemFlags.SetSelected"/> 每幀都成立，
    /// 使用者會被黏在那一頁上、點別的分頁都跳不走，而且完全不會有錯誤訊息。
    /// </remarks>
    private ImGuiTabItemFlags FlagsFor(string tabId)
    {
        if (!string.Equals(pendingTabId, tabId, StringComparison.Ordinal))
            return ImGuiTabItemFlags.None;

        pendingTabId = null;
        return ImGuiTabItemFlags.SetSelected;
    }

    /// <summary>
    /// 「常用」分頁：使用者自己釘選的模組，不分分類。
    /// </summary>
    /// <remarks>
    /// 📌 <b>沒有釘選任何模組時這頁仍然存在</b>，裡面放一句怎麼釘的說明。
    /// 做成「有釘選才出現」的話，這個功能就只剩星號按鈕一個入口；空頁本身就是說明。
    /// </remarks>
    private void DrawFavoritesTab()
    {
        // 只數這一版真的存在的模組：設定檔裡可能留著舊版模組的名字，
        // 拿 Config 的集合大小當標題會出現「常用 (3)」但只畫得出 1 列。
        var count = 0;
        foreach (var module in plugin.Modules)
        {
            if (plugin.IsFavorite(module)) count++;
        }

        using var page = new TabPage(favoritesTitle.Get(count, 0), FlagsFor("tab-Favorites"), "##scroll-Favorites");
        if (!page.Visible) return;

        if (count == 0)
        {
            ImGui.Spacing();
            ImGui.TextDisabled("還沒有釘選任何模組。");
            HelpText.Fold(
                "在其他分頁上，點模組左邊那顆星號就會把它釘到這一頁，常用的功能就不必在分頁之間找。\n" +
                "釘選只影響這一頁的顯示，不會啟用或停用任何模組。",
                sameLine: true);
            return;
        }

        if (DrawSearchResults(RowFilter.Favorites)) return;

        DrawModuleList(RowFilter.Favorites);
    }

    /// <summary>
    /// 「啟動中」分頁：目前所有已啟用的模組，每一列標出它平常待在哪一頁。
    /// </summary>
    /// <remarks>
    /// 🔴 <b>這是篩選不是分類</b>，與「常用」「手動觸發」同一種東西：模組照樣留在原本的分類分頁上。
    /// 🔴 <b>分類不在 <see cref="ModuleCategoryInfo.DisplayOrder"/> 裡的模組不能被跳過。</b>
    /// 那種模組在所有分類分頁上都看不到（只有「全部」找得到），正是最需要被指出來的——
    /// 它的標籤會寫「未分類」而不是消失。
    /// </remarks>
    private void DrawActiveTab()
    {
        var count = 0;
        foreach (var module in plugin.Modules)
        {
            if (module.IsEnabled) count++;
        }

        // ⚠️ 與「常用」同一個慣例：0 的時候不寫數字。「啟動中 (0)」看起來像壞掉，
        //    「啟動中」看起來像還沒開任何東西——後者才是事實。
        using var page = new TabPage(activeTitle.Get(count, 0), FlagsFor("tab-Active"), "##scroll-Active");
        if (!page.Visible) return;

        if (count == 0)
        {
            ImGui.Spacing();
            ImGui.TextDisabled("目前沒有任何模組啟用中。");
            HelpText.Fold(
                "所有模組預設都是關的；在別的分頁上勾起來之後，它就會出現在這一頁。\n" +
                "每一列右邊會標出它平常待在哪一個分頁，點那個標籤就跳過去。",
                sameLine: true);
            return;
        }

        HelpText.Fold("目前開著的全部模組。灰色標籤＝它平常待的分頁，點一下就跳過去。");
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        if (DrawSearchResults(RowFilter.Active, showLocation: true)) return;

        // 單趟走訪整份排序清單：分類不在 DisplayOrder 裡的模組也照樣列出（不會從這頁消失）。
        DrawModuleList(RowFilter.Active, showLocation: true);
    }

    /// <summary>這個分類有沒有自己的分頁（＝有沒有被列進 <see cref="ModuleCategoryInfo.DisplayOrder"/>）。</summary>
    private static bool IsOnACategoryTab(ModuleCategory category)
    {
        foreach (var listed in ModuleCategoryInfo.DisplayOrder)
        {
            if (listed == category) return true;
        }

        return false;
    }

    /// <summary>
    /// 「手動觸發」分頁：核心行為是「按了才動一次」的模組。
    /// </summary>
    /// <remarks>
    /// 📌 這是<b>篩選</b>不是分類——這些模組在原本的分類分頁上照樣看得到
    /// （<see cref="TcModule.IsManualTrigger"/> 與 <see cref="TcModule.Category"/> 正交）。
    /// 這一頁回答的是另一個問題：「哪些東西是我開著也不會自己亂動的」。
    /// </remarks>
    private void DrawManualTab()
    {
        var total = 0;
        var enabled = 0;
        foreach (var module in plugin.Modules)
        {
            if (!module.IsManualTrigger) continue;
            total++;
            if (module.IsEnabled) enabled++;
        }

        using var page = new TabPage(manualTitle.Get(enabled, total), FlagsFor("tab-Manual"), "##scroll-Manual");
        if (!page.Visible) return;

        HelpText.Fold("這些模組開著也不會自己動作，一律要你按下按鈕才會執行一次。");
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        if (DrawSearchResults(RowFilter.Manual)) return;

        DrawModuleList(RowFilter.Manual);
    }

    /// <summary>畫一個分類分頁。</summary>
    /// <remarks>
    /// 🔴 分頁標題帶了「已啟用/總數」，那是<b>會變的字串</b>——所以 ImGui 的 id 必須靠
    /// <c>###</c> 後面那段固定的英文名撐住。用中文標題當 id 的話，使用者每勾一個模組
    /// 數字就變、ImGui 就當成一個全新的分頁，<b>畫面會跳回第一頁</b>。
    /// </remarks>
    private void DrawCategoryTab(ModuleCategory category)
    {
        // 計數要在建立分頁之前算完（標題需要它）；模組數量小，走訪成本可以忽略。
        var total = 0;
        var enabled = 0;
        foreach (var module in plugin.Modules)
        {
            if (module.Category != category) continue;
            total++;
            if (module.IsEnabled) enabled++;
        }

        var strings = StringsFor(category);

        // 分頁內容自己捲動，否則整條分頁列會跟著捲走。
        using var page = new TabPage(strings.Title.Get(enabled, total), FlagsFor(strings.TabId), strings.ChildId);
        if (!page.Visible) return;

        if (DrawSearchResults(RowFilter.Category, category)) return;

        DrawModuleList(RowFilter.Category, category);
    }

    /// <summary>
    /// 「全部」分頁：不分類的一條長清單。
    /// </summary>
    /// <remarks>
    /// 📌 這頁是<b>安全網</b>：萬一有模組的 <see cref="ModuleCategory"/> 沒被列進
    /// <see cref="ModuleCategoryInfo.DisplayOrder"/>，它在分類分頁上會完全消失而且不報錯——這頁是它唯一還看得到的地方。
    /// </remarks>
    private void DrawAllTab()
    {
        var enabled = 0;
        foreach (var module in plugin.Modules)
        {
            if (module.IsEnabled) enabled++;
        }

        using var page = new TabPage(allTitle.Get(enabled, plugin.Modules.Count), FlagsFor("tab-All"), "##scroll-All");
        if (!page.Visible) return;

        if (DrawSearchResults(RowFilter.All)) return;

        DrawModuleList(RowFilter.All);
    }

    /// <summary>分頁自己的篩選條件；搜尋結果先照符合順序排，再套用這個條件。</summary>
    private enum RowFilter
    {
        All,
        Favorites,
        Active,
        Category,
        Manual,
    }

    private bool PassesFilter(TcModule module, RowFilter filter, ModuleCategory category) =>
        (domainFilter is not { } wanted || ModuleDomains.Get(module.InternalName) == wanted)
        && filter switch
        {
            RowFilter.Favorites => plugin.IsFavorite(module),
            RowFilter.Active => module.IsEnabled,
            RowFilter.Category => module.Category == category,
            RowFilter.Manual => module.IsManualTrigger,
            _ => true,
        };

    /// <summary>領域篩選；<see langword="null"/>＝不篩。只存記憶體、不寫設定檔（篩選存檔會讓人下次開窗以為模組不見了）。</summary>
    private ModuleDomain? domainFilter;

    // 依「領域順序 → 固定編號 → InternalName」排好的全部模組；模組清單在執行期不變，建一次。
    // 領域順序與標題字串一併快取，每幀只讀現成的陣列。
    private TcModule[]? sortedModules;
    private int[] sortedDomainIndex = [];
    private ModuleDomain[] chipDomains = [];
    private string[] chipLabels = [];
    private string[] chipVisible = [];
    private string[] headerLabels = [];
    private const string AllDomainsLabel = "全部領域##tct-dom-all";

    private void EnsureSorted()
    {
        var modules = plugin.Modules;
        if (sortedModules != null && sortedModules.Length == modules.Count) return;

        var count = modules.Count;
        var order = ModuleDomainInfo.DisplayOrder;
        var perDomain = new int[order.Length + 1];
        var keys = new (int Domain, int Number, string Name)[count];
        var items = new TcModule[count];
        for (var i = 0; i < count; i++)
        {
            items[i] = modules[i];
            var domain = ModuleDomainInfo.OrderOf(ModuleDomains.Get(modules[i].InternalName));
            perDomain[domain]++;
            keys[i] = (domain, ModuleNumbers.TryGet(modules[i].InternalName, out var number) ? number : int.MaxValue, modules[i].InternalName);
        }

        Array.Sort(keys, items, Comparer<(int Domain, int Number, string Name)>.Create(static (a, b) =>
        {
            var byDomain = a.Domain.CompareTo(b.Domain);
            if (byDomain != 0) return byDomain;
            var byNumber = a.Number.CompareTo(b.Number);
            return byNumber != 0 ? byNumber : string.CompareOrdinal(a.Name, b.Name);
        }));

        var indexes = new int[count];
        for (var i = 0; i < count; i++) indexes[i] = keys[i].Domain;

        var chips = new List<int>();
        for (var d = 0; d < order.Length; d++)
        {
            if (perDomain[d] > 0) chips.Add(d);
        }

        chipDomains = new ModuleDomain[chips.Count];
        chipLabels = new string[chips.Count];
        chipVisible = new string[chips.Count];
        for (var c = 0; c < chips.Count; c++)
        {
            chipDomains[c] = order[chips[c]];
            chipVisible[c] = $"{ModuleDomainInfo.Title(order[chips[c]])} ({perDomain[chips[c]]})";
            chipLabels[c] = $"{chipVisible[c]}##tct-dom-{chips[c]}";
        }

        headerLabels = new string[order.Length + 1];
        for (var d = 0; d <= order.Length; d++)
            headerLabels[d] = $"▍{ModuleDomainInfo.Title(d < order.Length ? order[d] : ModuleDomain.Unclassified)}";

        sortedDomainIndex = indexes;
        sortedModules = items;
    }

    private static readonly Vector4 DomainChipOnColor = new(0.26f, 0.59f, 0.98f, 0.55f);

    /// <summary>搜尋列下方的領域篩選列：點一個領域只列那個領域，再點一次或點「全部領域」回到分組顯示。</summary>
    private void DrawDomainBar()
    {
        EnsureSorted();
        var style = ImGui.GetStyle();
        var limit = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X;

        ImGui.TextDisabled("領域");
        if (TcUi.InfoMarker(sameLine: true))
        {
            using var tip = TcUi.BeginTooltip();
            ImGui.TextUnformatted("每個模組只屬於一個領域，不論它在哪個分類分頁。");
            ImGui.TextUnformatted("沒有篩選時，每一頁都依「領域順序、領域內按固定編號」排列並標出領域名。");
            ImGui.TextUnformatted("點一個領域＝只列那個領域的模組（搜尋也只在該領域內找）。領域篩選不會存檔。");
        }

        ImGui.SameLine();
        if (DrawDomainChip(AllDomainsLabel, domainFilter == null)) domainFilter = null;

        for (var c = 0; c < chipDomains.Length; c++)
        {
            var width = ImGui.CalcTextSize(chipVisible[c]).X + (style.FramePadding.X * 2);
            var right = ImGui.GetItemRectMax().X - ImGui.GetWindowPos().X;
            if (right + style.ItemSpacing.X + width < limit) ImGui.SameLine();

            var on = domainFilter == chipDomains[c];
            if (DrawDomainChip(chipLabels[c], on))
                domainFilter = on ? null : chipDomains[c];
        }
    }

    private static bool DrawDomainChip(string label, bool on)
    {
        if (on) ImGui.PushStyleColor(ImGuiCol.Button, DomainChipOnColor);
        var clicked = ImGui.SmallButton(label);
        if (on) ImGui.PopStyleColor();
        return clicked;
    }

    /// <summary>
    /// 照排序清單畫這一頁的模組；沒有領域篩選時在領域換組處畫一行領域名。
    /// </summary>
    /// <remarks>
    /// 🔴 每個模組在清單裡只出現一次，所以「同一頁同一 id 畫兩次」不會發生；
    /// 領域表漏填的模組歸「未分類」排在最後，不會被丟掉。
    /// </remarks>
    private void DrawModuleList(RowFilter filter, ModuleCategory category = default, bool showLocation = false)
    {
        EnsureSorted();
        var items = sortedModules!;
        var drawn = 0;
        var lastDomain = -1;
        var headers = domainFilter == null;
        for (var i = 0; i < items.Length; i++)
        {
            var module = items[i];
            if (!PassesFilter(module, filter, category)) continue;

            var domain = sortedDomainIndex[i];
            if (headers && domain != lastDomain)
            {
                if (drawn > 0) ImGui.Spacing();
                ImGui.TextDisabled(headerLabels[domain]);
                lastDomain = domain;
            }

            DrawModuleRow(module, showLocation);
            drawn++;
        }

        if (drawn == 0 && !headers)
        {
            ImGui.Spacing();
            ImGui.TextDisabled("這一頁在目前選的領域裡沒有模組（點上方的「全部領域」取消篩選）");
        }
    }

    /// <summary>有搜尋字時照符合順序畫這一頁的結果並回傳 <see langword="true"/>；沒有搜尋字回 <see langword="false"/>、什麼都不畫。</summary>
    private bool DrawSearchResults(RowFilter filter, ModuleCategory category = default, bool showLocation = false)
    {
        if (searchQuery.Length == 0) return false;

        var modules = plugin.Modules;
        var drawn = 0;
        for (var i = 0; i < searchMatchCount; i++)
        {
            var index = searchMatches![i];
            if (index >= modules.Count) continue;

            var module = modules[index];
            if (!PassesFilter(module, filter, category)) continue;

            DrawModuleRow(module, showLocation);
            drawn++;
        }

        if (drawn == 0)
        {
            ImGui.Spacing();
            // 分開兩個呼叫：插值字串直接交給 ImGui 才不先組成 string（三元運算會先組）。
            if (searchMatchCount == 0 || (filter == RowFilter.All && domainFilter == null))
                ImGui.TextDisabled("沒有符合的項目");
            else
                ImGui.TextDisabled($"這一頁沒有符合的項目（別的分頁有 {searchMatchCount} 項，「全部」分頁看得到）");
        }

        return true;
    }

    // 搜尋框在分頁列上方、所有分頁共用：只存在記憶體、不寫設定檔。空字串時不配置、清單照原樣畫；
    // 比對字串與結果只在輸入改變時重算，每幀只讀現成的陣列。
    private const int SearchMaxBytes = 128;
    private const string ShowAllLabel = "顯示全部說明";
    private readonly byte[] searchBuffer = new byte[SearchMaxBytes];
    private string searchQuery = string.Empty;
    private string[]? searchHaystacks;
    private int[]? searchMatches;
    private int searchMatchCount;
    private string searchSummary = string.Empty;

    /// <summary>分頁列上方那一行：共用搜尋框、清除鈕、符合數，最右邊是「顯示全部說明」。</summary>
    private void DrawToolbar()
    {
        var style = ImGui.GetStyle();
        var lineStartX = ImGui.GetCursorPosX();
        var avail = ImGui.GetContentRegionAvail().X;
        var clearWidth = ImGui.CalcTextSize("清除").X + (style.FramePadding.X * 2);
        var summaryWidth = ImGui.CalcTextSize("符合 999 項").X;
        var showAllWidth = ImGui.GetFrameHeight() + style.ItemInnerSpacing.X + ImGui.CalcTextSize(ShowAllLabel).X;
        var spacing = style.ItemSpacing.X;
        ImGui.SetNextItemWidth(Math.Max(UiScale.Px(120f), avail - clearWidth - summaryWidth - showAllWidth - (spacing * 4)));

        if (ImGui.InputTextWithHint("##tctsearch", "搜尋編號、模組名稱、說明、分類或領域", searchBuffer))
            ApplySearch(ReadSearchBuffer());

        if (ImGui.IsItemHovered())
        {
            TcUi.Tooltip(
                "打編號（例 12 或 #12）直接找到那個模組，排在最前面；後面接文字比對的結果。\n"
                + "文字比對模組的中文名稱、英文名稱、分類、領域與說明（英文不分大小寫）。\n"
                + "每個分頁都套用同一個搜尋字，只列出這一頁裡符合的模組。\n"
                + "模組設定裡的個別選項不在搜尋範圍內：找到模組後展開它的「設定」。\n"
                + "搜尋字只留在這次開著的期間，不會存檔。");
        }

        ImGui.SameLine();
        // 不用 ImRaii.Disabled：它每次停用都配一個結束物件，而空字串是常態。
        var empty = searchQuery.Length == 0;
        if (empty) ImGui.BeginDisabled();
        var clear = ImGui.Button("清除##tctsearch-clear");
        if (empty) ImGui.EndDisabled();

        if (clear)
        {
            Array.Clear(searchBuffer);
            ApplySearch(string.Empty);
        }

        if (!empty)
        {
            ImGui.SameLine();
            ImGui.TextDisabled(searchSummary);
        }

        ImGui.SameLine(Math.Max(ImGui.GetCursorPosX(), lineStartX + avail - showAllWidth));
        var showAll = plugin.Config.ShowAllDescriptions;
        if (ImGui.Checkbox($"{ShowAllLabel}##tct-showall", ref showAll))
        {
            plugin.Config.ShowAllDescriptions = showAll;
            plugin.Config.Save();
        }

        if (ImGui.IsItemHovered())
        {
            TcUi.Tooltip(
                "勾起來＝每個模組的說明、以及模組設定裡的固定說明全部展開。\n"
                + "不勾＝列上只顯示編號與名稱：滑鼠移到名稱上看說明，或點最左邊的箭頭展開單一個。\n"
                + "這個選項會存檔；單一個展開只到這次關遊戲為止。");
        }

        ImGui.Spacing();
    }

    private string ReadSearchBuffer()
    {
        var length = Array.IndexOf(searchBuffer, (byte)0);
        if (length < 0) length = searchBuffer.Length;
        return System.Text.Encoding.UTF8.GetString(searchBuffer, 0, length);
    }

    private void ApplySearch(string raw)
    {
        var query = NormalizeQuery(raw);
        if (string.Equals(query, searchQuery, StringComparison.Ordinal)) return;

        searchQuery = query;
        if (query.Length == 0) return;

        var modules = plugin.Modules;
        if (searchHaystacks == null || searchHaystacks.Length != modules.Count)
        {
            searchHaystacks = new string[modules.Count];
            for (var i = 0; i < modules.Count; i++)
                searchHaystacks[i] = BuildHaystack(modules[i]);
            searchMatches = new int[modules.Count];
        }

        searchMatchCount = 0;

        // 編號完全相等的排第一；編號唯一，所以最多一筆。
        var exact = -1;
        if (TryParseNumberQuery(query, out var wanted))
        {
            for (var i = 0; i < modules.Count; i++)
            {
                if (!ModuleNumbers.TryGet(modules[i].InternalName, out var number) || number != wanted) continue;
                exact = i;
                searchMatches![searchMatchCount++] = i;
                break;
            }
        }

        for (var i = 0; i < searchHaystacks.Length; i++)
        {
            if (i != exact && searchHaystacks[i].Contains(query, StringComparison.Ordinal))
                searchMatches![searchMatchCount++] = i;
        }

        searchSummary = $"符合 {searchMatchCount} 項";
    }

    /// <summary>去頭尾空白、轉小寫，全形井號與全形數字換成半形（中文輸入法常打出全形）。</summary>
    private static string NormalizeQuery(string raw)
    {
        var trimmed = raw.Trim().ToLowerInvariant();
        var chars = trimmed.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            var c = chars[i];
            if (c == '＃') chars[i] = '#';
            else if (c is >= '０' and <= '９') chars[i] = (char)('0' + (c - '０'));
        }

        return new string(chars);
    }

    /// <summary><c>12</c> 或 <c>#12</c> 視為找編號；其餘（含只有 <c>#</c>）都不是。</summary>
    private static bool TryParseNumberQuery(string query, out int number)
    {
        var digits = query.StartsWith('#') ? query.AsSpan(1).Trim() : query.AsSpan();
        number = 0;
        if (digits.Length is 0 or > 6) return false;

        foreach (var c in digits)
        {
            if (c is < '0' or > '9') return false;
        }

        return int.TryParse(digits, out number) && number > 0;
    }

    private static string BuildHaystack(TcModule module)
    {
        var parts = new List<string>
        {
            ModuleNumbers.Label(module.InternalName),
            module.DisplayName,
            module.InternalName,
            module.GetType().Name,
            ModuleCategoryInfo.Title(module.Category),
            ModuleCategoryInfo.Id(module.Category),
            ModuleDomainInfo.Title(ModuleDomains.Get(module.InternalName)),
            module.Description,
        };
        parts.AddRange(ModuleAliases.Get(module.InternalName));

        return string.Join("\n", parts).ToLowerInvariant();
    }

    /// <summary>單列展開說明的模組（InternalName）。只存記憶體：常駐展開請用「顯示全部說明」。</summary>
    private readonly HashSet<string> expandedRows = new(StringComparer.Ordinal);

    /// <summary>編號欄寬（這一幀依目前字型量的最大號寬度）。</summary>
    private float numberColumnWidth;

    /// <summary>畫一個模組列：展開箭頭、釘選星號、勾選框、編號、顯示名、列上提示，展開時再加說明，啟用且點開列尾［設定］時再加設定。</summary>
    /// <remarks>
    /// 🔴 <b>同一頁裡不能把同一個模組畫兩次</b>（那才是真的 id 相撞）。
    /// 這就是「常用」做成獨立分頁、而不是每頁頂端插一塊置頂區的原因之一——
    /// 置頂區得在下面的清單裡把同一個模組跳過，多一條容易寫漏的規則。
    /// 🔴 列上提示（RowNotice）永遠畫在第一行，不跟著說明收起來：「不知道」要在列上看得見。
    /// </remarks>
    /// <param name="showLocation">
    /// 列上要不要標出「這個模組平常待在哪一頁」。只有「啟動中」分頁需要——
    /// 在分類分頁上標自己所屬的分類是廢話。
    /// </param>
    private void DrawModuleRow(TcModule module, bool showLocation = false)
    {
        // 每列每幀都走這裡：推彈直接成對呼叫，不用 ImRaii（它是 class，每次配置）。
        ImGui.PushID(module.InternalName);
        try
        {
            DrawModuleRowBody(module, showLocation, StringsFor(module));
        }
        finally
        {
            ImGui.PopID();
        }
    }

    private void DrawModuleRowBody(TcModule module, bool showLocation, RowStrings strings)
    {
        var showAll = plugin.Config.ShowAllDescriptions;
        var open = showAll || expandedRows.Contains(module.InternalName);
        var toggle = DrawExpandToggle(open, showAll);
        ImGui.SameLine();

        DrawFavoriteToggle(module, strings.FavoriteId);
        ImGui.SameLine();

        var enabled = module.IsEnabled;
        if (ImGui.Checkbox($"##enable-{module.InternalName}", ref enabled))
            plugin.SetModuleEnabled(module, enabled);

        ImGui.SameLine();
        DrawNumber(module);

        ImGui.SameLine();
        ImGui.TextUnformatted(module.DisplayName);
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled) && !open)
        {
            HelpText.MarkedTooltip(module.Description);
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        }

        if (!showAll && ImGui.IsItemClicked()) toggle = true;

        if (showLocation) DrawLocationTags(module);

        var showConfig = module.IsEnabled && module.HasConfigUI;
        if (showConfig && DrawConfigTag())
        {
            if (!expandedConfigs.Remove(module.InternalName))
                expandedConfigs.Add(module.InternalName);
        }

        var configOpen = showConfig && expandedConfigs.Contains(module.InternalName);

        DrawRowNotice(module);

        if (toggle)
        {
            if (open) expandedRows.Remove(module.InternalName);
            else expandedRows.Add(module.InternalName);
            open = !open;
        }

        if (open || configOpen)
        {
            // 與 ImRaii.PushIndent() 相同：推入當下的 IndentSpacing，收尾退回同一個值。
            var indent = ImGui.GetStyle().IndentSpacing;
            if (indent != 0) ImGui.Indent(indent);
            try
            {
                if (open) HelpText.MarkedWrapped(module.Description);

                if (configOpen)
                {
                    ImGui.PushID(strings.ConfigScope);
                    try
                    {
                        DrawModuleConfig(module);
                    }
                    finally
                    {
                        ImGui.PopID();
                    }
                }
            }
            finally
            {
                if (indent != 0) ImGui.Unindent(indent);
            }
        }

        ImGui.Separator();
    }

    /// <summary>設定展開中的模組（InternalName）。只存記憶體、預設收起。</summary>
    private readonly HashSet<string> expandedConfigs = new(StringComparer.Ordinal);

    /// <summary>模組列用到、只跟 InternalName 有關的 ID 字串（每個模組組一次）。</summary>
    private sealed class RowStrings(string internalName)
    {
        /// <summary>釘選星號的 ID。</summary>
        public string FavoriteId { get; } = "fav-" + internalName;

        /// <summary>模組設定內容的 ID 範圍字串。</summary>
        /// <remarks>
        /// 🔴 推入的 ID 必須等於舊版 <c>TreeNodeEx("設定###cfg-X")</c> 推入的那個：<c>ImHashStr</c> 遇到
        /// <c>###</c> 從 seed 重算，所以 <c>"###cfg-X"</c> 與 <c>"設定###cfg-X"</c> 同值。改掉它＝
        /// 模組設定裡存在 imgui.ini 的表格狀態（例：僱員探險收益的排序與欄寬）重置一次。
        /// </remarks>
        public string ConfigScope { get; } = "###cfg-" + internalName;
    }

    private readonly Dictionary<string, RowStrings> rowStrings = new(StringComparer.Ordinal);

    private RowStrings StringsFor(TcModule module)
    {
        if (!rowStrings.TryGetValue(module.InternalName, out var strings))
            rowStrings[module.InternalName] = strings = new RowStrings(module.InternalName);
        return strings;
    }

    private const string ConfigTagLabel = "［設定］###cfgtag";
    private const string ConfigTagTooltip = "這個模組有設定，點一下展開／收起。";

    /// <summary>列尾的「［設定］」小標籤（樣式同 <see cref="DrawTabTag"/>）；回傳這一幀有沒有被點。只切換展開，不跳頁。</summary>
    private static bool DrawConfigTag()
    {
        var clicked = DrawTagButton(ConfigTagLabel);

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            TcUi.Tooltip(ConfigTagTooltip);

        return clicked;
    }

    /// <summary>同一行接著畫一個看起來像標籤的小按鈕（樣式由 <see cref="DrawConfigTag"/> 與 <see cref="DrawTabTag"/> 共用）；回傳這一幀有沒有被點。</summary>
    /// <remarks>
    /// 每個已啟用模組每幀都畫一次，所以直接推彈顏色、不用 <c>ImRaii</c>（它是 class，每次配置）。
    /// ⚠️ <see cref="ImGuiCol.Button"/> 推成全透明是為了讓它看起來像標籤而不是按鈕——
    /// 但滑過與按下的底色<b>要留著</b>，不然使用者不會知道它能點。
    /// </remarks>
    private static bool DrawTagButton(string label)
    {
        ImGui.SameLine();

        bool clicked;
        ImGui.PushStyleColor(ImGuiCol.Button, Vector4.Zero);
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, TagHoverColor);
        ImGui.PushStyleColor(ImGuiCol.ButtonActive, TagActiveColor);
        ImGui.PushStyleColor(ImGuiCol.Text, TagTextColor);
        try
        {
            clicked = ImGui.SmallButton(label);
        }
        finally
        {
            ImGui.PopStyleColor(4);
        }

        return clicked;
    }

    /// <summary>列最左邊的展開箭頭；回傳這一幀有沒有被點。勾了「顯示全部說明」時固定朝下、按不動。</summary>
    private static bool DrawExpandToggle(bool open, bool locked)
    {
        if (locked) ImGui.BeginDisabled();

        bool clicked;
        ImGui.PushStyleColor(ImGuiCol.Button, Vector4.Zero);
        try
        {
            clicked = ImGui.ArrowButton("##expand", open ? ImGuiDir.Down : ImGuiDir.Right);
        }
        finally
        {
            ImGui.PopStyleColor();
        }

        if (locked) ImGui.EndDisabled();

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            TcUi.Tooltip(locked
                ? "已勾視窗上方的「顯示全部說明」，說明全部展開中。"
                : open ? "收起這個模組的說明" : "展開這個模組的說明（滑鼠移到名稱上也看得到）");
        }

        return clicked && !locked;
    }

    /// <summary>固定編號欄：靠右對齊在固定寬度裡，讓後面的名稱對齊。</summary>
    private void DrawNumber(TcModule module)
    {
        var label = ModuleNumbers.Label(module.InternalName);
        var known = ModuleNumbers.TryGet(module.InternalName, out _);
        var width = ImGui.CalcTextSize(label).X;
        if (numberColumnWidth > width)
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + numberColumnWidth - width);

        ImGui.TextColored(known ? TagTextColor : NoticeWarnColor, label);

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            TcUi.Tooltip(known
                ? $"固定編號 {label}：之後新增或移除模組都不會變。\n搜尋框打 {label[1..]} 或 {label} 直接找到它。"
                : "這個模組沒有固定編號（編號表漏了或重複），細節見 Dalamud 記錄檔的 Error 行。");
        }
    }

    /// <summary>分頁標籤的文字色（灰，壓得比描述再低一點：它是輔助資訊不是內容）。</summary>
    private static readonly Vector4 TagTextColor = new(0.58f, 0.58f, 0.58f, 1f);

    /// <summary>標籤滑過時的底色（很淡，只是讓人知道它可以點）。</summary>
    private static readonly Vector4 TagHoverColor = new(1f, 1f, 1f, 0.10f);

    private static readonly Vector4 TagActiveColor = new(1f, 1f, 1f, 0.18f);

    /// <summary>
    /// 「啟動中」分頁上那幾個灰色標籤：這個模組平常待在哪些分頁。
    /// </summary>
    /// <remarks>
    /// 🔴 <b>分類不在 <see cref="ModuleCategoryInfo.DisplayOrder"/> 裡時標「未分類」，不是省略。</b>
    /// 那種模組在任何分類分頁上都找不到——省略標籤會讓它看起來跟別人一樣正常。
    /// 「未分類」沒有頁可跳，所以畫成純文字不是按鈕（按鈕按下去沒反應更糟）。
    /// </remarks>
    private void DrawLocationTags(TcModule module)
    {
        if (IsOnACategoryTab(module.Category))
        {
            var strings = StringsFor(module.Category);
            DrawTabTag(strings.TagLabel, strings.TabId, strings.TagTooltip);
        }
        else
        {
            // 🔴 「不知道」要在列上看得見：這個模組的分類沒有對應的分頁，
            //    所以除了「全部」與這一頁以外哪裡都找不到它。
            ImGui.SameLine();
            ImGui.TextColored(TagTextColor, "［未分類］");

            if (ImGui.IsItemHovered())
            {
                TcUi.Tooltip(
                    "這個模組的分類沒有對應的分頁（沒被列進 ModuleCategoryInfo.DisplayOrder）。\n"
                    + "也就是說，除了這一頁與「全部」以外，其他分頁上都找不到它。");
            }
        }

        if (module.IsManualTrigger)
        {
            DrawTabTag(
                "［手動觸發］###tag-tab-Manual",
                "tab-Manual",
                "開著也不會自己動作，要按下按鈕才會執行一次。\n也列在「手動觸發」分頁上，點一下跳過去。");
        }

        if (plugin.IsFavorite(module))
            DrawTabTag("［常用］###tag-tab-Favorites", "tab-Favorites", "已釘選，也列在「常用」分頁上。點一下跳過去。");
    }

    /// <summary>畫一個可以點的灰色小標籤；點下去就要求跳到 <paramref name="targetTabId"/> 那一頁。</summary>
    /// <param name="buttonLabel">現成的按鈕字：<c>［顯示名］###tag-</c>＋<paramref name="targetTabId"/>。</param>
    private void DrawTabTag(string buttonLabel, string targetTabId, string tooltip)
    {
        var clicked = DrawTagButton(buttonLabel);

        if (ImGui.IsItemHovered())
            TcUi.Tooltip(tooltip);

        if (clicked)
            pendingTabId = targetTabId;
    }

    /// <summary>模組設定畫面繪製失敗時，那一列顯示的紅字。</summary>
    private static Vector4 ConfigErrorColor => TcUi.ToneColor(TcTone.Error);

    /// <summary>
    /// 畫單一模組的設定內容，並把它的例外隔離在這一列裡。
    /// </summary>
    /// <remarks>
    /// 🔴 <b>這是最後一道，不是模組的免責條款。</b>所有模組的 <c>DrawConfig</c> 都在同一個
    /// <c>Window.Draw</c> 路徑上：任何一個擲例外（展開設定樹狀節點時會<b>每幀重擲</b>），
    /// Dalamud 就把整扇主視窗的內容換成錯誤面板（第一次 1 秒後自動重試，10 秒內再錯就停在面板等人按重試）；
    /// 而模組的啟用／停用勾選框就在同一扇視窗裡 —— 使用者會連「關掉肇事模組」的入口
    /// 一起失去。這道 try 讓故障留在單一模組列，其餘模組與勾選框照常可用。
    /// </remarks>
    private static void DrawModuleConfig(TcModule module)
    {
        try
        {
            module.DrawConfig();
        }
        catch (Exception ex)
        {
            ImGui.TextColored(ConfigErrorColor, $"「{module.DisplayName}」的設定畫面繪製失敗，本次不顯示。");
            ImGui.TextDisabled(ex.Message);

            // 使用者回報用的診斷。節流：展開節點時這裡每幀都會進來。
            if (Throttle.Pass($"MainWindow-DrawConfig-{module.InternalName}", 60_000))
                Svc.Log.Information($"[TCToolbox] 模組 {module.InternalName} 的設定畫面繪製失敗：{ex}");
        }
    }

    /// <summary>
    /// 頂端的跨外掛撞鍵提示。沒有撞鍵時<b>整段不占版面</b>。
    /// </summary>
    /// <remarks>
    /// 🔴 這裡只讀 <see cref="HotkeyConflictProbe.Conflicts"/> 這個算好的快照，不做 I/O：
    /// 掃描發生在啟動與每次登入，不在 Draw 路徑上。
    /// 📌 放在列上（不是藏進 tooltip）是因為「哪兩個功能撞在一起」正是要掃視的資訊；
    /// tooltip 藏的是設定檔在哪、欄位叫什麼。
    /// </remarks>
    private static void DrawHotkeyConflicts()
    {
        var conflicts = HotkeyConflictProbe.Conflicts;
        if (conflicts.Count > 0)
        {
            foreach (var conflict in conflicts)
            {
                ImGui.TextColored(NoticeWarnColor, HotkeyConflictProbe.DescribeShort(conflict));
                if (ImGui.IsItemHovered())
                    HelpText.MarkedTooltip(HotkeyConflictProbe.DescribeLong(conflict));
            }

            return;
        }

        // 沒有衝突時也要留一行：不然「偵測到底有沒有跑」在畫面上完全看不出來。
        if (!HotkeyConflictProbe.HasScanned) return;

        // 分開兩個呼叫：插值字串直接交給 ImGui 才不先組成 string（三元運算會先組），這一行每幀都畫。
        var read = HotkeyConflictProbe.BindingsRead;
        if (read > 0)
            ImGui.TextColored(NoticeUnknownColor, $"已檢查 {read} 條熱鍵，沒有衝突");
        else
            ImGui.TextColored(NoticeUnknownColor, "沒有讀到任何插件的熱鍵綁定");

        if (ImGui.IsItemHovered())
            TcUi.Tooltip(HotkeyConflictProbe.ScanSummary);
    }

    private static Vector4 NoticeWarnColor => TcUi.ToneColor(TcTone.Warning);
    private static Vector4 NoticeUnknownColor => TcUi.ToneColor(TcTone.Unknown);

    /// <summary>已釘選的星號顏色（金）。</summary>
    private static readonly Vector4 FavoriteOnColor = new(1f, 0.80f, 0.30f, 1f);

    /// <summary>未釘選的星號顏色（暗灰）。刻意壓得很低，讓「有沒有釘」一眼掃得出來。</summary>
    private static readonly Vector4 FavoriteOffColor = new(0.42f, 0.42f, 0.42f, 1f);

    /// <summary>
    /// 模組列最左邊的釘選星號。金色＝已釘選、暗灰＝未釘選，點一下切換。
    /// </summary>
    /// <remarks>
    /// 📌 <b>刻意放在列上而不是收進「設定」或右鍵選單</b>：釘選是個一秒鐘的動作，
    /// 藏進第二層之後就沒有人會用了。兩個狀態靠顏色分辨（列上隨時掃視得到），
    /// 「這顆星是幹嘛的」放 tooltip（起疑才查）。
    /// </remarks>
    private void DrawFavoriteToggle(TcModule module, string favoriteId)
    {
        var favorite = plugin.IsFavorite(module);

        bool clicked;
        ImGui.PushStyleColor(ImGuiCol.Text, favorite ? FavoriteOnColor : FavoriteOffColor);
        ImGui.PushStyleColor(ImGuiCol.Button, Vector4.Zero);
        try
        {
            clicked = ImGuiComponents.IconButton(favoriteId, FontAwesomeIcon.Star);
        }
        finally
        {
            ImGui.PopStyleColor(2);
        }

        if (ImGui.IsItemHovered())
        {
            TcUi.Tooltip(favorite
                ? "已加入「常用」分頁。點一下取消。\n（只影響顯示，不會停用這個模組。）"
                : "加入「常用」分頁，之後不必在分頁之間找它。\n（只影響顯示，不會啟用這個模組。）");
        }

        if (clicked)
            plugin.SetModuleFavorite(module, !favorite);
    }

    /// <summary>
    /// 畫模組列上的提示。
    /// </summary>
    /// <remarks>
    /// 🔴 <see cref="TcModule.RowNotice"/> 的實作可能要做 I/O（例如去讀別的外掛的設定檔），
    /// 而這裡是 <c>Window.Draw</c> 路徑：擲例外會讓整扇主視窗的內容換成 Dalamud 的錯誤面板
    /// （見 <see cref="DrawModuleConfig"/>）。所以整段包 try，失敗就當作沒有提示。
    /// </remarks>
    private static void DrawRowNotice(TcModule module)
    {
        ModuleNotice? notice;
        try
        {
            notice = module.RowNotice;
        }
        catch (Exception ex)
        {
            if (Throttle.Pass($"MainWindow-RowNotice-{module.InternalName}", 60_000))
                Svc.Log.Information($"[TCToolbox] 模組 {module.InternalName} 的列上提示計算失敗，本次不顯示：{ex.Message}");
            return;
        }

        if (notice is not { } value || string.IsNullOrEmpty(value.Text)) return;

        var hovered = TcUi.Status(
            value.Level == ModuleNoticeLevel.Warning ? TcTone.Warning : TcTone.Unknown,
            value.Text,
            sameLine: true);

        if (!string.IsNullOrEmpty(value.Tooltip) && hovered)
            HelpText.MarkedTooltip(value.Tooltip);
    }
}
