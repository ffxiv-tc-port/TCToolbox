using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Lumina.Excel.Sheets;
using TCToolbox.Core;
using TcUiKit;
using AchievementSheet = Lumina.Excel.Sheets.Achievement;
using GameAchievement = FFXIVClientStructs.FFXIV.Client.Game.UI.Achievement;

namespace TCToolbox.Modules;

// 本檔：全部成就的瀏覽、篩選與完成狀態快照。
// 契約：完成狀態只在 framework tick 讀（繪製端只讀快照）；遊戲沒載入完成資料時一律「不知道」，不畫成未完成。
public sealed unsafe partial class AchievementProgressTracker
{
    private enum Completion : byte
    {
        Unknown = 0,
        Complete,
        Incomplete,
    }

    private enum StatusFilter
    {
        All = 0,
        Complete,
        Incomplete,
        Unknown,
    }

    private static readonly string[] StatusFilterLabels = ["全部狀態", "已完成", "未完成", "不知道"];

    private sealed class CatalogRow
    {
        public required uint Id;
        public required string Name;
        public required string Description;
        public required byte Points;
        public required uint KindId;
        public required string KindName;
        public required uint CategoryId;
        public required string CategoryName;
        public required string RewardItem;
        public required string RewardTitle;
        public required string SearchText;
        public required bool Legacy;
        public required bool OutOfPrint;
    }

    private List<CatalogRow>? catalog;
    private readonly List<(uint Id, string Name)> kinds = [];
    private readonly List<(uint Id, uint KindId, string Name)> categories = [];

    /// <summary>以成就列號為索引；長度不夠或還沒讀過＝不知道。</summary>
    private Completion[] completion = [];

    private bool completionLoaded;
    private string completionProblem = "還沒讀取";
    private int completionVersion;
    private int completionDone;
    private long browseWantedAt;

    /// <summary>本次登入讀到的進度（換角或登出清空）；不存檔，避免不同角色的數字混在一起。</summary>
    private readonly Dictionary<uint, ProgressSample> sessionProgress = [];

    private ulong sessionContentId;

    private readonly record struct ProgressSample(uint Current, uint Max, long AtUtcTicks);

    // 瀏覽篩選（只存記憶體）
    private uint browseKind;
    private uint browseCategory;
    private StatusFilter browseStatus;
    private string browseSearch = string.Empty;

    private readonly List<CatalogRow> browseResults = [];
    private (uint, uint, StatusFilter, string, bool, int) browseResultsKey;
    private bool browseResultsBuilt;
    private int browseIncompleteCount;

    private readonly TextCache<(int, int)> completionText = new();
    private readonly TextCache<(int, int)> resultCountText = new();

    private void EnsureCatalog()
    {
        if (catalog != null) return;

        var kindNames = new Dictionary<uint, (string Name, byte Order)>();
        foreach (var kind in Svc.Data.GetExcelSheet<AchievementKind>())
        {
            var name = kind.Name.ExtractText();
            if (!string.IsNullOrWhiteSpace(name)) kindNames[kind.RowId] = (name, kind.Order);
        }

        var categoryInfo = new Dictionary<uint, (string Name, uint KindId, byte Order)>();
        foreach (var category in Svc.Data.GetExcelSheet<AchievementCategory>())
        {
            var name = category.Name.ExtractText();
            if (!string.IsNullOrWhiteSpace(name)) categoryInfo[category.RowId] = (name, category.AchievementKind.RowId, category.Order);
        }

        var items = Svc.Data.GetExcelSheet<Item>();
        var titles = Svc.Data.GetExcelSheet<Title>();
        var rows = new List<CatalogRow>();
        var usedCategories = new HashSet<uint>();
        var usedKinds = new HashSet<uint>();

        foreach (var row in Svc.Data.GetExcelSheet<AchievementSheet>())
        {
            var name = row.Name.ExtractText();
            if (string.IsNullOrWhiteSpace(name)) continue;

            var categoryId = row.AchievementCategory.RowId;
            categoryInfo.TryGetValue(categoryId, out var cat);
            var kindId = cat.KindId;
            var kindName = kindNames.TryGetValue(kindId, out var k) ? k.Name : string.Empty;

            var rewardItem = row.Item.RowId == 0 ? string.Empty : items.GetRowOrDefault(row.Item.RowId)?.Name.ExtractText() ?? string.Empty;
            var rewardTitle = string.Empty;
            if (row.Title.RowId != 0 && titles.GetRowOrDefault(row.Title.RowId) is { } title)
            {
                var masculine = title.Masculine.ExtractText();
                var feminine = title.Feminine.ExtractText();
                rewardTitle = feminine.Length == 0 || feminine == masculine ? masculine : $"{masculine}／{feminine}";
            }

            var description = row.Description.ExtractText();
            rows.Add(new CatalogRow
            {
                Id = row.RowId,
                Name = name,
                Description = description,
                Points = row.Points,
                KindId = kindId,
                KindName = kindName,
                CategoryId = categoryId,
                CategoryName = cat.Name ?? string.Empty,
                RewardItem = rewardItem,
                RewardTitle = rewardTitle,
                SearchText = string.Join('\n', name, description, rewardItem, rewardTitle),
                Legacy = kindId == AchievementAvailability.LegacyKindId,
                OutOfPrint = AchievementAvailability.IsOutOfPrint(row.RowId),
            });

            usedCategories.Add(categoryId);
            usedKinds.Add(kindId);
        }

        kinds.Clear();
        foreach (var (id, info) in kindNames)
        {
            if (usedKinds.Contains(id)) kinds.Add((id, info.Name));
        }

        kinds.Sort((a, b) => kindNames[a.Id].Order.CompareTo(kindNames[b.Id].Order));

        categories.Clear();
        var orderedCategories = new List<(uint Id, uint KindId, string Name, byte Order)>();
        foreach (var (id, info) in categoryInfo)
        {
            if (usedCategories.Contains(id)) orderedCategories.Add((id, info.KindId, info.Name, info.Order));
        }

        orderedCategories.Sort((a, b) => a.Order != b.Order ? a.Order.CompareTo(b.Order) : a.Id.CompareTo(b.Id));
        foreach (var c in orderedCategories) categories.Add((c.Id, c.KindId, c.Name));

        catalog = rows;
        Svc.Log.Information(
            $"[{InternalName}] 成就目錄建立完成：{rows.Count} 筆、{kinds.Count} 個大類、{categories.Count} 個分類；" +
            $"絕版清單 {AchievementAvailability.OutOfPrintCount} 筆。");
    }

    /// <summary>只在 framework tick 上叫：讀一次遊戲的完成資料，整份換掉快照。</summary>
    private void RefreshCompletion()
    {
        if (catalog == null) return;

        var loaded = TryReadCompletion(out var fresh, out var problem, out var done);
        var changed = loaded != completionLoaded || problem != completionProblem || !SameCompletion(fresh, completion);
        if (!changed) return;

        if (loaded && !completionLoaded)
            Svc.Log.Information($"[{InternalName}] 成就完成狀態已載入：已完成 {done}／{catalog.Count} 筆。");
        else if (!loaded && completionLoaded)
            Svc.Log.Information($"[{InternalName}] 成就完成狀態變成不知道：{problem}");

        completion = fresh;
        completionLoaded = loaded;
        completionProblem = problem;
        completionDone = done;
        completionVersion++;
    }

    private bool TryReadCompletion(out Completion[] result, out string problem, out int done)
    {
        result = [];
        done = 0;

        if (!Svc.ClientState.IsLoggedIn)
        {
            problem = "尚未登入";
            return false;
        }

        var achievement = TryGetAchievement(out problem);
        if (achievement == null) return false;

        if (achievement->State != GameAchievement.AchievementState.Loaded)
        {
            problem = "遊戲還沒載入成就完成資料（打開一次遊戲的成就視窗就會載入）";
            return false;
        }

        if (GameAchievement.MemberFunctionPointers.IsComplete == null)
        {
            problem = "這一版遊戲找不到判斷成就完成的函式";
            return false;
        }

        var maxId = 0u;
        foreach (var row in catalog!) maxId = Math.Max(maxId, row.Id);

        result = new Completion[maxId + 1];
        foreach (var row in catalog)
        {
            var complete = achievement->IsComplete((int)row.Id);
            result[row.Id] = complete ? Completion.Complete : Completion.Incomplete;
            if (complete) done++;
        }

        problem = string.Empty;
        return true;
    }

    /// <summary>每次重取 <c>Achievement</c> 單例；找不到位址會擲例外而不是回 null，這裡收成原因字串。</summary>
    private static GameAchievement* TryGetAchievement(out string problem)
    {
        GameAchievement* achievement;
        try
        {
            achievement = GameAchievement.Instance();
        }
        catch (InvalidOperationException)
        {
            problem = "這一版遊戲找不到成就資料的位置";
            return null;
        }

        problem = achievement == null ? "取不到成就資料" : string.Empty;
        return achievement;
    }

    private static bool SameCompletion(Completion[] a, Completion[] b)
    {
        if (a.Length != b.Length) return false;
        for (var i = 0; i < a.Length; i++)
        {
            if (a[i] != b[i]) return false;
        }

        return true;
    }

    private Completion CompletionOf(uint id) => id < completion.Length ? completion[id] : Completion.Unknown;

    /// <summary>換角或登出時把本次登入的資料全部作廢。</summary>
    private void TrackSession()
    {
        var contentId = Svc.ClientState.IsLoggedIn ? Svc.PlayerState.ContentId : 0;
        if (contentId == sessionContentId) return;

        sessionContentId = contentId;
        sessionProgress.Clear();
        completion = [];
        completionLoaded = false;
        completionProblem = contentId == 0 ? "尚未登入" : "還沒讀取";
        completionDone = 0;
        completionVersion++;

        if (batchRunning) AbandonBatch("已登出或換角，這批讀取作廢");
        batch = null;
    }

    private bool IsHiddenByAvailability(CatalogRow row) =>
        Config.HideUnavailable && (row.Legacy || row.OutOfPrint) && CompletionOf(row.Id) == Completion.Incomplete;

    private void RebuildBrowseResults()
    {
        var key = (browseKind, browseCategory, browseStatus, browseSearch, Config.HideUnavailable, completionVersion);
        if (browseResultsBuilt && key == browseResultsKey) return;

        browseResultsKey = key;
        browseResultsBuilt = true;
        browseResults.Clear();
        browseIncompleteCount = 0;

        var search = browseSearch.Trim();
        var exactId = uint.TryParse(search, out var parsed) ? parsed : 0;

        foreach (var row in catalog!)
        {
            if (browseKind != 0 && row.KindId != browseKind) continue;
            if (browseCategory != 0 && row.CategoryId != browseCategory) continue;

            var state = CompletionOf(row.Id);
            if (browseStatus == StatusFilter.Complete && state != Completion.Complete) continue;
            if (browseStatus == StatusFilter.Incomplete && state != Completion.Incomplete) continue;
            if (browseStatus == StatusFilter.Unknown && state != Completion.Unknown) continue;

            if (search.Length > 0 && row.Id != exactId &&
                row.SearchText.IndexOf(search, StringComparison.OrdinalIgnoreCase) < 0)
                continue;

            if (IsHiddenByAvailability(row)) continue;

            browseResults.Add(row);
            if (state == Completion.Incomplete) browseIncompleteCount++;
        }
    }

    private void DrawBrowse()
    {
        browseWantedAt = Environment.TickCount64;
        EnsureCatalog();

        DrawCompletionLine();
        DrawBrowseFilters();
        RebuildBrowseResults();

        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(resultCountText.Get((browseResults.Count, browseIncompleteCount),
            static k => $"符合 {k.Item1} 筆（其中確認未完成 {k.Item2} 筆）"));

        DrawBatchControls();
        DrawExportControls();
        DrawBrowseTable();
    }

    private void DrawCompletionLine()
    {
        if (completionLoaded)
        {
            ImGui.TextColored(TcUi.ToneColor(TcTone.Ok),
                completionText.Get((completionDone, catalog?.Count ?? 0), static k => $"完成狀態：已完成 {k.Item1}／{k.Item2} 筆"));
            return;
        }

        if (TcUi.Status(TcTone.Unknown, "完成狀態：?"))
            TcUi.Tooltip(completionProblem);
        ImGui.SameLine();
        ImGui.TextDisabled(completionProblem);
    }

    private void DrawBrowseFilters()
    {
        var hideUnavailable = Config.HideUnavailable;

        // 隱藏選項開著時，遺產大類不出現在下拉裡；原本選著它就回到「全部」。
        if (hideUnavailable && browseKind == AchievementAvailability.LegacyKindId)
        {
            browseKind = 0;
            browseCategory = 0;
        }

        ImGui.SetNextItemWidth(UiScale.Px(130f));
        if (ImGui.BeginCombo("##achBrowseKind", browseKind == 0 ? "全部大類" : NameOfKind(browseKind)))
        {
            if (ImGui.Selectable("全部大類", browseKind == 0))
            {
                browseKind = 0;
                browseCategory = 0;
            }

            foreach (var (id, name) in kinds)
            {
                if (hideUnavailable && id == AchievementAvailability.LegacyKindId) continue;
                if (!ImGui.Selectable(name, browseKind == id)) continue;
                browseKind = id;
                browseCategory = 0;
            }

            ImGui.EndCombo();
        }

        ImGui.SameLine();
        ImGui.SetNextItemWidth(UiScale.Px(150f));
        if (ImGui.BeginCombo("##achBrowseCategory", browseCategory == 0 ? "全部分類" : NameOfCategory(browseCategory)))
        {
            if (ImGui.Selectable("全部分類", browseCategory == 0)) browseCategory = 0;

            foreach (var (id, kindId, name) in categories)
            {
                if (browseKind != 0 && kindId != browseKind) continue;
                if (browseKind == 0 && hideUnavailable && kindId == AchievementAvailability.LegacyKindId) continue;

                using var pushedId = ImRaii.PushId((int)id);
                if (ImGui.Selectable(name, browseCategory == id)) browseCategory = id;
            }

            ImGui.EndCombo();
        }

        ImGui.SameLine();
        ImGui.SetNextItemWidth(UiScale.Px(100f));
        var status = (int)browseStatus;
        if (ImGui.Combo("##achBrowseStatus", ref status, StatusFilterLabels, StatusFilterLabels.Length))
            browseStatus = (StatusFilter)status;

        ImGui.SetNextItemWidth(UiScale.Px(300f));
        var search = browseSearch;
        if (ImGui.InputTextWithHint("##achBrowseSearch", "搜尋名稱、說明、獎勵道具或稱號；純數字＝成就編號", ref search, 64))
            browseSearch = search;

        if (ImGui.Checkbox("隱藏遺產與絕版成就（只隱藏確認未完成的）", ref hideUnavailable))
        {
            Config.HideUnavailable = hideUnavailable;
            Plugin.Instance.Config.Save();
        }

        HelpText.Fold(
            "遺產＝遊戲成就表的「遺產」大類；絕版＝已經無法再取得的成就清單（整理自 Aetherfolio，已對台服 7.30 資料過濾）。" +
            "只有遊戲確認你還沒完成的才會藏起來，已完成或完成狀態不知道的照常顯示。", sameLine: true);
    }

    private string NameOfKind(uint id)
    {
        foreach (var (kindId, name) in kinds)
        {
            if (kindId == id) return name;
        }

        return $"#{id}";
    }

    private string NameOfCategory(uint id)
    {
        foreach (var (categoryId, _, name) in categories)
        {
            if (categoryId == id) return name;
        }

        return $"#{id}";
    }

    private void DrawBrowseTable()
    {
        if (browseResults.Count == 0)
        {
            ImGui.TextDisabled("沒有符合條件的成就。");
            return;
        }

        if (!ImGui.BeginTable("##achBrowseTable", 4,
                              ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.BordersOuter |
                              ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.ScrollY,
                              new Vector2(0f, UiScale.Px(320f))))
            return;

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("成就", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("狀態", ImGuiTableColumnFlags.WidthFixed, UiScale.Px(60f));
        ImGui.TableSetupColumn("進度", ImGuiTableColumnFlags.WidthFixed, UiScale.Px(110f));
        ImGui.TableSetupColumn("操作", ImGuiTableColumnFlags.WidthFixed, UiScale.Px(90f));
        ImGui.TableHeadersRow();

        // Begin 把這個區域變數的位址記進 ImGui；離開迴圈的每一條路都要 End。
        var clipper = default(ImGuiListClipper);
        clipper.Begin(browseResults.Count);
        try
        {
            while (clipper.Step())
            {
                for (var i = clipper.DisplayStart; i < clipper.DisplayEnd; i++)
                    DrawBrowseRow(browseResults[i]);
            }
        }
        finally
        {
            clipper.End();
        }

        ImGui.EndTable();
    }

    private void DrawBrowseRow(CatalogRow row)
    {
        using var rowId = ImRaii.PushId((int)row.Id);
        ImGui.TableNextRow();

        ImGui.TableNextColumn();
        ImGui.AlignTextToFramePadding();
        ImGui.TextUnformatted(row.Name);
        if (TcUi.Hovered()) DrawRowTooltip(row);

        ImGui.TableNextColumn();
        switch (CompletionOf(row.Id))
        {
            case Completion.Complete:
                ImGui.TextColored(TcUi.ToneColor(TcTone.Ok), "已完成");
                break;
            case Completion.Incomplete:
                ImGui.TextUnformatted("未完成");
                break;
            default:
                if (TcUi.Status(TcTone.Unknown, "?")) TcUi.Tooltip(completionProblem);
                break;
        }

        ImGui.TableNextColumn();
        if (sessionProgress.TryGetValue(row.Id, out var sample))
        {
            ImGui.TextUnformatted($"{sample.Current} / {sample.Max}");
            if (TcUi.Hovered())
            {
                var at = new DateTime(sample.AtUtcTicks, DateTimeKind.Utc).ToLocalTime();
                TcUi.Tooltip($"讀取時間：{at:HH:mm:ss}\n進度只在按下讀取時才會向伺服器查詢。");
            }
        }
        else
        {
            ImGui.TextDisabled("?");
            if (TcUi.Hovered()) TcUi.Tooltip("這次登入還沒讀過這一筆的進度，所以是不知道，不是 0。");
        }

        ImGui.TableNextColumn();
        var tracked = IsTracked(row.Id);
        using (ImRaii.Disabled(tracked))
        {
            if (ImGui.SmallButton("＋"))
            {
                Config.Tracked.Add(new TrackedAchievementEntry { Id = row.Id });
                Plugin.Instance.Config.Save();
                Svc.Log.Information($"[{InternalName}] 加入追蹤：#{row.Id}「{row.Name}」");
            }
        }

        if (TcUi.Hovered()) TcUi.Tooltip(tracked ? "已在追蹤清單裡。" : "加入追蹤清單。");

        ImGui.SameLine();
        var busy = queue.IsBusy || batchRunning;
        using (ImRaii.Disabled(busy))
        {
            if (ImGui.SmallButton("查詢")) EnqueueQuery(row.Id);
        }

        if (TcUi.Hovered()) TcUi.Tooltip(busy ? "正在查詢別的成就，一次只能查一筆。" : "向伺服器查這一筆的目前進度。");
    }

    private static void DrawRowTooltip(CatalogRow row)
    {
        using var tip = TcUi.BeginTooltip();
        ImGui.TextUnformatted($"#{row.Id}　{row.KindName}／{row.CategoryName}　{row.Points} 點");
        if (row.Description.Length > 0) ImGui.TextUnformatted(row.Description);
        if (row.RewardItem.Length > 0) ImGui.TextUnformatted($"獎勵道具：{row.RewardItem}");
        if (row.RewardTitle.Length > 0) ImGui.TextUnformatted($"稱號：{row.RewardTitle}");
        if (row.Legacy) ImGui.TextDisabled("遺產成就");
        if (row.OutOfPrint) ImGui.TextDisabled("已無法再取得（絕版清單）");
    }
}
