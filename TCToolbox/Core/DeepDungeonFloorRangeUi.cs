using System.Collections.Generic;
using Dalamud.Bindings.ImGui;
using TcUiKit;

namespace TCToolbox.Core;

/// <summary>深宮樓層區間清單的設定 UI（速度倍率與深宮移動輔助共用）。ImGui 路徑，不得擲例外。</summary>
internal static class DeepDungeonFloorRangeUi
{
    /// <returns>清單有沒有被改（呼叫端負責存檔）。</returns>
    public static bool Draw(string id, List<DeepDungeonFloorRange> ranges, bool emptyMeansAll)
    {
        var changed = false;
        ImGui.Text($"樓層區間（{ranges.Count}）");
        if (ranges.Count == 0)
            ImGui.TextColored(TcUi.ToneColor(emptyMeansAll ? TcTone.Ok : TcTone.Warning),
                emptyMeansAll ? "空的——每座深宮的每一層都算。" : "空的——目前不會在任何樓層生效。");

        var here = DeepDungeonGate.TryReadCurrentFloor(out var ddId, out var floor);
        if (!here) ImGui.BeginDisabled();
        var addFloor = ImGui.Button($"加入目前這層##{id}AddFloor");
        ImGui.SameLine();
        var addWhole = ImGui.Button($"加入目前這座（整座）##{id}AddWhole");
        if (!here) ImGui.EndDisabled();
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            TcUi.Tooltip(here
                ? $"目前在 {DeepDungeonGate.DeepDungeonName(ddId)} 第 {floor} 層。"
                : "要在深層迷宮裡才能用目前位置加入。");

        if (here && addFloor)
        {
            ranges.Add(new DeepDungeonFloorRange { DeepDungeonId = ddId, FromFloor = floor, ToFloor = floor });
            changed = true;
        }

        if (here && addWhole)
        {
            ranges.Add(new DeepDungeonFloorRange { DeepDungeonId = ddId, FromFloor = 1, ToFloor = 255 });
            changed = true;
        }

        for (var i = 0; i < ranges.Count; i++)
        {
            var r = ranges[i];
            if (r is null) continue;
            var (lo, hi) = DeepDungeonGate.NormalizedRange(r);
            var span = lo == 1 && hi == 255 ? "整座" : lo == hi ? $"第 {lo} 層" : $"第 {lo}～{hi} 層";
            var current = here && r.DeepDungeonId == ddId && floor >= lo && floor <= hi ? "　← 目前所在" : string.Empty;
            if (!ImGui.Selectable($"{DeepDungeonGate.DeepDungeonName(r.DeepDungeonId)} {span}{current}###{id}Range{i}", false))
            {
                if (ImGui.IsItemHovered()) TcUi.Tooltip("點一下移除。");
                continue;
            }

            ranges.RemoveAt(i);
            changed = true;
            break;
        }

        return changed;
    }
}
