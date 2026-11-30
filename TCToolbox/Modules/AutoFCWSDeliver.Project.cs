using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using TCToolbox.Core;
using ValueType = FFXIVClientStructs.FFXIV.Component.GUI.ValueType;

namespace TCToolbox.Modules;

/// <summary>
/// 缺料面板的「整件專案剩下的總需求」：本階段剩下的組數＋之後每個階段的全部需求。
/// </summary>
/// <remarks>
/// 本檔假設與契約：
/// ① 目前是第幾階段只靠「本階段素材組合（道具、每組數量、需要組數）」比對資料表；合建視窗 [0] 只拿來縮小候選，
///    [6]／[7] 一律不讀（台服沒有佐證）。比對不唯一就顯示「不知道進度」，不給數字。
/// ② 階段順序＝CompanyCraftSequence 的零件順序 × 每個零件內的工程順序。
/// ③ 只讀合建視窗、背包與資料表，不按任何東西；原生指標只在呼叫當下用，不存。
/// </remarks>
public sealed unsafe partial class AutoFCWSDeliver
{
    /// <summary>合建視窗一個階段最多幾種素材（資料表 CompanyCraftProcess 有 12 欄）。</summary>
    private const int MaxPhaseRows = 12;

    /// <summary>讀到的最後一格：[120+i] 需要組數。</summary>
    private const int LastPhaseValueIndex = 120 + MaxPhaseRows - 1;

    /// <summary>整件專案還缺的那幾列（重算時建好顯示字串，每幀只畫）。</summary>
    private readonly List<(uint ItemId, uint Missing, string Label)> projectRows = [];

    private ProjectMath.Location? projectLocation;
    private string projectHeader = string.Empty;
    private string projectUnknownTooltip = string.Empty;
    private string projectButtonLabel = string.Empty;
    private int projectMissingKinds;
    private string projectResult = string.Empty;

    /// <summary>上一次寫進 log 的判定（同一個判定只記一次）。</summary>
    private string lastProjectLogKey = string.Empty;

    private readonly List<ProjectMath.ScreenRow> phaseRowsScratch = [];

    private static ProjectMath.Catalog? projectCatalog;

    /// <summary>純資料運算：不碰遊戲記憶體，可離線測。</summary>
    internal static class ProjectMath
    {
        internal readonly record struct Supply(uint ItemId, uint SetQuantity, uint SetsRequired);

        internal sealed record Project(uint SequenceId, uint ResultItem, Supply[][] Phases);

        /// <summary>合建視窗上的一列：[12+i] 道具、[60+i] 每組數量、[108+i] 已交組數、[120+i] 需要組數。</summary>
        internal readonly record struct ScreenRow(uint ItemId, uint QtyPerSet, uint SetsSubmitted, uint SetsRequired);

        internal readonly record struct Need(uint ItemId, uint Remaining);

        /// <summary><see cref="Project"/> 為 null＝不知道進度，原因在 <see cref="Reason"/>。</summary>
        /// <remarks>候選不只一個但剩下需求相同時 <see cref="Project"/> 是第一個候選；名稱與階段號要看兩個 Known 旗標。</remarks>
        internal sealed record Location(
            Project? Project, int PhaseIndex, bool PhaseNumberKnown, bool ProjectKnown, int Candidates, string Reason, IReadOnlyList<Need> Needs);

        internal sealed class Catalog
        {
            internal readonly List<Project> Projects = [];
            internal readonly HashSet<uint> ResultItems = [];
            internal readonly Dictionary<string, List<(Project Project, int Phase)>> BySignature = new(StringComparer.Ordinal);
            internal readonly Dictionary<(uint Sequence, int Phase), Need[]> LaterCache = [];
            internal int BrokenRefs;
        }

        internal static Catalog BuildCatalog(ExcelModule excel)
        {
            var projects = new List<Project>();
            var broken = 0;

            foreach (var sequence in excel.GetSheet<CompanyCraftSequence>())
            {
                var result = sequence.ResultItem.RowId;
                if (result == 0) continue;

                var phases = new List<Supply[]>();
                foreach (var partRef in sequence.CompanyCraftPart)
                {
                    if (partRef.RowId == 0) continue;
                    if (partRef.ValueNullable is not { } part)
                    {
                        broken++;
                        continue;
                    }

                    foreach (var processRef in part.CompanyCraftProcess)
                    {
                        if (processRef.RowId == 0) continue;
                        if (processRef.ValueNullable is not { } process)
                        {
                            broken++;
                            continue;
                        }

                        phases.Add(ReadProcess(process, ref broken));
                    }
                }

                if (phases.Count > 0) projects.Add(new Project(sequence.RowId, result, [.. phases]));
            }

            var catalog = BuildCatalog(projects);
            catalog.BrokenRefs = broken;
            return catalog;
        }

        private static Supply[] ReadProcess(CompanyCraftProcess process, ref int broken)
        {
            var list = new List<Supply>();
            var slots = Math.Min(process.SupplyItem.Count, Math.Min(process.SetQuantity.Count, process.SetsRequired.Count));
            for (var i = 0; i < slots; i++)
            {
                var supplyRef = process.SupplyItem[i];
                if (supplyRef.RowId == 0) continue;

                var item = supplyRef.ValueNullable?.Item.RowId ?? 0;
                if (item == 0)
                {
                    broken++;
                    continue;
                }

                list.Add(new Supply(item, process.SetQuantity[i], process.SetsRequired[i]));
            }

            return [.. list];
        }

        internal static Catalog BuildCatalog(IEnumerable<Project> projects)
        {
            var catalog = new Catalog();
            foreach (var project in projects)
            {
                catalog.Projects.Add(project);
                catalog.ResultItems.Add(project.ResultItem);
                for (var phase = 0; phase < project.Phases.Length; phase++)
                {
                    var supplies = project.Phases[phase];
                    if (supplies.Length == 0) continue;

                    var key = Signature(supplies.Select(s => (s.ItemId, s.SetQuantity, s.SetsRequired)));
                    if (!catalog.BySignature.TryGetValue(key, out var list))
                        catalog.BySignature[key] = list = [];
                    list.Add((project, phase));
                }
            }

            return catalog;
        }

        /// <summary>素材組合的正規化鍵：與順序無關，道具、每組數量、需要組數三者都要一樣。</summary>
        internal static string Signature(IEnumerable<(uint ItemId, uint Qty, uint Sets)> rows)
        {
            var sb = new StringBuilder();
            foreach (var (item, qty, sets) in rows.Where(r => r.ItemId != 0).OrderBy(r => r.ItemId).ThenBy(r => r.Qty).ThenBy(r => r.Sets))
                sb.Append(item).Append('x').Append(qty).Append('x').Append(sets).Append(';');
            return sb.ToString();
        }

        /// <param name="resultHint">合建視窗 [0]；0＝讀不到。不是任何專案的成品時當作讀不到。</param>
        internal static Location Locate(Catalog catalog, uint resultHint, IReadOnlyList<ScreenRow> rows)
        {
            var key = Signature(rows.Select(r => (r.ItemId, r.QtyPerSet, r.SetsRequired)));
            if (key.Length == 0) return Unknown(0, "合建視窗上讀不到這個階段的素材。");

            if (!catalog.BySignature.TryGetValue(key, out var candidates))
                return Unknown(0, "這個階段的素材組合在遊戲資料表裡找不到對應的階段。");

            if (resultHint != 0 && catalog.ResultItems.Contains(resultHint))
            {
                var narrowed = candidates.Where(c => c.Project.ResultItem == resultHint).ToList();
                if (narrowed.Count == 0)
                    return Unknown(candidates.Count, "合建視窗上的成品和這個階段的素材組合對不上。");
                candidates = narrowed;
            }

            var first = candidates[0];
            var needs = Remaining(catalog, first.Project, first.Phase, rows);
            if (candidates.Count == 1) return new Location(first.Project, first.Phase, true, true, 1, string.Empty, needs);

            // 候選不只一個但剩下的總量完全一樣：數字照給，只有「第幾階段」不一定。
            var sameNumber = true;
            var sameProject = true;
            foreach (var (project, phase) in candidates.Skip(1))
            {
                if (!SameNeeds(needs, Remaining(catalog, project, phase, rows)))
                    return Unknown(candidates.Count, $"這個階段的素材組合在資料表裡對到 {candidates.Count} 個不同的階段，分不出現在是哪一個。");

                sameNumber &= phase == first.Phase && project.Phases.Length == first.Project.Phases.Length;
                sameProject &= project.SequenceId == first.Project.SequenceId;
            }

            return new Location(first.Project, first.Phase, sameNumber, sameProject, candidates.Count, string.Empty, needs);
        }

        private static Location Unknown(int candidates, string reason) => new(null, -1, false, false, candidates, reason, []);

        private static bool SameNeeds(IReadOnlyList<Need> a, IReadOnlyList<Need> b)
        {
            if (a.Count != b.Count) return false;
            var map = a.ToDictionary(n => n.ItemId, n => n.Remaining);
            return b.All(n => map.TryGetValue(n.ItemId, out var v) && v == n.Remaining);
        }

        /// <summary>本階段這一列還要交多少：（需要組數 − 已交組數）× 每組數量，已交滿或超交為 0。</summary>
        internal static uint PhaseRemaining(ScreenRow row)
        {
            var sets = row.SetsRequired > row.SetsSubmitted ? row.SetsRequired - row.SetsSubmitted : 0;
            return (uint)Math.Min((ulong)sets * row.QtyPerSet, uint.MaxValue);
        }

        /// <summary>本階段：畫面上的（需要組數 − 已交組數）× 每組數量；之後的階段：資料表的全部需求。</summary>
        internal static List<Need> Remaining(Catalog catalog, Project project, int phase, IReadOnlyList<ScreenRow> rows)
        {
            var order = new List<uint>();
            var totals = new Dictionary<uint, ulong>();

            void Add(uint item, ulong amount)
            {
                if (item == 0 || amount == 0) return;
                if (!totals.TryGetValue(item, out var current)) order.Add(item);
                totals[item] = current + amount;
            }

            foreach (var row in rows)
                Add(row.ItemId, PhaseRemaining(row));

            foreach (var need in LaterPhases(catalog, project, phase))
                Add(need.ItemId, need.Remaining);

            return order.Select(id => new Need(id, (uint)Math.Min(totals[id], uint.MaxValue))).ToList();
        }

        /// <summary>第 <paramref name="phase"/> 階段之後所有階段的需求合計，按（專案、階段）快取。</summary>
        internal static Need[] LaterPhases(Catalog catalog, Project project, int phase)
        {
            if (catalog.LaterCache.TryGetValue((project.SequenceId, phase), out var cached)) return cached;

            var order = new List<uint>();
            var totals = new Dictionary<uint, ulong>();
            for (var k = phase + 1; k < project.Phases.Length; k++)
            {
                foreach (var s in project.Phases[k])
                {
                    if (!totals.TryGetValue(s.ItemId, out var current)) order.Add(s.ItemId);
                    totals[s.ItemId] = current + (ulong)s.SetQuantity * s.SetsRequired;
                }
            }

            cached = order.Select(id => new Need(id, (uint)Math.Min(totals[id], uint.MaxValue))).ToArray();
            catalog.LaterCache[(project.SequenceId, phase)] = cached;
            return cached;
        }
    }

    /// <summary>讀合建視窗本階段的素材列；格數或型別不對就回 false，一格都不往外讀。</summary>
    private static bool TryReadPhaseRows(AtkUnitBase* addon, List<ProjectMath.ScreenRow> rows, out uint resultHint, out string why)
    {
        rows.Clear();
        resultHint = 0;
        why = string.Empty;

        if (addon == null || addon->AtkValues == null)
        {
            why = "合建視窗還沒準備好。";
            return false;
        }

        var count = addon->AtkValuesCount;
        if (count <= LastPhaseValueIndex)
        {
            why = $"合建視窗只有 {count} 格資料，比預期的少，不讀。";
            return false;
        }

        var values = addon->AtkValues;
        if (!TryReadUInt(values[11], out var rowCount) || rowCount > MaxPhaseRows)
        {
            why = $"合建視窗的素材列數讀不懂（[11] 型別 {values[11].Type}）。";
            return false;
        }

        for (var i = 0; i < (int)rowCount; i++)
        {
            if (!TryReadUInt(values[12 + i], out var item) ||
                !TryReadUInt(values[60 + i], out var qty) ||
                !TryReadUInt(values[108 + i], out var submitted) ||
                !TryReadUInt(values[120 + i], out var required))
            {
                rows.Clear();
                why = $"合建視窗第 {i + 1} 列素材的資料型別和預期不同。";
                return false;
            }

            if (item != 0) rows.Add(new ProjectMath.ScreenRow(item, qty, submitted, required));
        }

        if (TryReadUInt(values[0], out var hint)) resultHint = hint;
        return true;
    }

    private static bool TryReadUInt(AtkValue value, out uint result)
    {
        result = value.Type is ValueType.UInt or ValueType.Int ? value.UInt : 0;
        return value.Type is ValueType.UInt or ValueType.Int;
    }

    private static uint CountInBags(uint itemId)
    {
        var inventory = InventoryManager.Instance();
        if (inventory == null) return 0;

        var total = (long)inventory->GetInventoryItemCount(itemId) + inventory->GetInventoryItemCount(itemId, true);
        return (uint)Math.Clamp(total, 0, uint.MaxValue);
    }

    /// <summary>重算整件專案剩下的需求（跟著缺料面板每秒一次，不每幀算）。</summary>
    private void RefreshProject(AtkUnitBase* addon)
    {
        projectRows.Clear();
        projectMissingKinds = 0;
        projectLocation = null;

        if (!TryReadPhaseRows(addon, phaseRowsScratch, out var hint, out var why))
        {
            SetProjectUnknown(why, hint, 0);
            return;
        }

        try
        {
            projectCatalog ??= ProjectMath.BuildCatalog(Svc.Data.Excel);
        }
        catch (Exception ex)
        {
            Svc.Log.Warning(ex, "[AutoFCWSDeliver] 讀合建專案資料表失敗，整件專案的總需求不顯示。");
            projectCatalog = ProjectMath.BuildCatalog(Array.Empty<ProjectMath.Project>());
        }

        var location = ProjectMath.Locate(projectCatalog, hint, phaseRowsScratch);
        if (location.Project is not { } project)
        {
            SetProjectUnknown(location.Reason, hint, location.Candidates);
            return;
        }

        projectLocation = location;
        var phaseText = location.PhaseNumberKnown
            ? $"第 {location.PhaseIndex + 1}／{project.Phases.Length} 階段"
            : "第 ?／? 階段（素材組合對到好幾個階段，但剩下的需求都一樣）";
        var projectText = location.ProjectKnown
            ? $"「{ItemNames.Get(project.ResultItem)}」"
            : $"專案（素材組合對到 {location.Candidates} 個專案，剩下的需求都一樣）";
        projectHeader = $"整件{projectText}從{phaseText}算起，剩下還要：";

        foreach (var need in location.Needs)
        {
            var owned = CountInBags(need.ItemId);
            var missing = need.Remaining > owned ? need.Remaining - owned : 0;
            if (missing > 0) projectMissingKinds++;

            var label = missing > 0
                ? $"{ItemNames.Get(need.ItemId)}　還缺 {missing}（剩下需要 {need.Remaining}、身上 {owned}）"
                : $"{ItemNames.Get(need.ItemId)}　夠了（剩下需要 {need.Remaining}、身上 {owned}）";
            projectRows.Add((need.ItemId, missing, label));
        }

        projectButtonLabel = $"把整件還缺的 {projectMissingKinds} 種加進「{ShortfallCraftListName}」##fcwsprojadd";
        LogProjectOnce($"{project.SequenceId}/{location.PhaseIndex}/{location.Candidates}",
            $"整件進度判定：專案 {project.SequenceId}（{ItemNames.Get(project.ResultItem)}）{phaseText}，候選 {location.Candidates} 個；" +
            $"{DescribeLocateInputs(hint)}");
    }

    private void SetProjectUnknown(string reason, uint hint, int candidates)
    {
        projectUnknownTooltip =
            "判斷不出這件專案現在做到第幾階段，所以不估算整件的總需求（上面「這個階段」的缺料照常可用）。\n" +
            $"原因：{reason}";
        LogProjectOnce($"?/{reason}/{candidates}", $"整件進度判定：不知道進度（{reason}，候選 {candidates} 個）；{DescribeLocateInputs(hint)}");
    }

    /// <summary>要使用者回報的診斷：判定結果和用到的原始值，同一個判定只記一次。</summary>
    private void LogProjectOnce(string key, string line)
    {
        if (key == lastProjectLogKey) return;

        lastProjectLogKey = key;
        Svc.Log.Information($"[AutoFCWSDeliver] {line}");
    }

    private string DescribeLocateInputs(uint hint)
    {
        var agent = AgentCompanyCraftMaterial.Instance();
        var agentResult = agent == null ? "（讀不到）" : agent->ResultItem.ToString();
        var rows = string.Join(" ", phaseRowsScratch.Select(r => $"{r.ItemId}:{r.QtyPerSet}x{r.SetsSubmitted}/{r.SetsRequired}"));
        return $"視窗 [0]={hint}、agent 成品={agentResult}、本階段 {phaseRowsScratch.Count} 列 {rows}";
    }

    /// <summary>缺料面板下半部：整件專案剩下的總需求。</summary>
    private void DrawProjectSection()
    {
        ImGui.Separator();

        if (projectLocation == null)
        {
            ImGui.TextDisabled("整件專案剩下的總需求：不知道進度");
            ImGui.SameLine();
            ImGui.TextDisabled("(?)");
            if (ImGui.IsItemHovered()) ImGui.SetTooltip(projectUnknownTooltip);
            return;
        }

        ImGui.TextUnformatted(projectHeader);
        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip(
                "已經扣掉做完的階段，以及這個階段已經交出去的組數。\n" +
                "「身上」只算背包（含優質品），不含僱員與陸行鳥鞍囊。");
        }

        foreach (var row in projectRows)
        {
            if (row.Missing > 0) ImGui.TextUnformatted(row.Label);
            else ImGui.TextDisabled(row.Label);
        }

        if (projectMissingKinds == 0)
        {
            ImGui.TextDisabled("身上的素材已經夠做完整件專案。");
            return;
        }

        using (ImRaii.Disabled(!allaganReady))
        {
            if (ImGui.Button(projectButtonLabel))
                PushProjectToCraftList();
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            ImGui.SetTooltip(
                $"把整件專案還缺的素材加進 AllaganTools 的製作清單「{ShortfallCraftListName}」。只加清單，不製作、不買東西。\n" +
                "和上面「這個階段」那顆擇一使用：兩顆都按的話，同樣的素材會被加兩次。");
        }

        if (!allaganReady)
        {
            ImGui.SameLine();
            ImGui.TextDisabled(allaganReason);
        }

        if (projectResult.Length != 0)
            ImGui.TextDisabled(projectResult);
    }

    private void PushProjectToCraftList()
    {
        var wanted = new Dictionary<uint, uint>();
        var detail = new StringBuilder();
        foreach (var row in projectRows)
        {
            if (row.Missing == 0) continue;

            wanted[row.ItemId] = row.Missing;
            detail.Append(detail.Length == 0 ? string.Empty : "、").Append($"{ItemNames.Get(row.ItemId)}×{row.Missing}");
        }

        if (!AllaganToolsIpc.TryAddToNamedCraftList(ShortfallCraftListName, wanted, out var sent, out var reason))
        {
            projectResult = reason;
            Svc.Chat.PrintError($"[TC Toolbox] 整件缺料沒有加進製作清單：{reason}");
            Svc.Log.Information($"[AutoFCWSDeliver] 整件缺料加入製作清單失敗：{reason}");
            return;
        }

        projectResult = $"已送出 {sent} 種到製作清單「{ShortfallCraftListName}」。";
        Svc.Chat.Print($"[TC Toolbox] 已把整件專案還缺的 {sent} 種加進 AllaganTools 製作清單「{ShortfallCraftListName}」。");
        Svc.Log.Information($"[AutoFCWSDeliver] 整件缺料加入製作清單「{ShortfallCraftListName}」：{sent} 種，{detail}");
    }
}
