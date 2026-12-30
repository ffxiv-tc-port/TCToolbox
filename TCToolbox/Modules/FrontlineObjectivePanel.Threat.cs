using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Objects.Types;
using TCToolbox.Core;
using CSCharacter = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;

namespace TCToolbox.Modules;

// 本檔：俯視小圖的威脅外框（敵人點外多畫 1～3 圈）。
// - 等級由前線戰績紀錄（PvpRecords 資料夾）在背景算一次，進前線時重讀；每幀只查快取，不重算。
// - 同一場以 EntityId 快取等級，名字只在第一次看到那個人時讀；EntityId 是值，不是指標。
// - 純顯示：不選目標、不接任何自動化；名字不寫進 log。
public sealed partial class FrontlineObjectivePanel
{
    /// <summary>null＝還沒讀過；背景執行緒整份換掉，框架執行緒只讀。</summary>
    private volatile FrontlineThreatTable? threatTable;

    private int threatLoading;
    private FrontlineThreatTable? threatCacheFor;
    private readonly Dictionary<uint, byte> threatByEntity = [];

    private bool ThreatOn => Config.ShowPlayers && Config.ShowThreatRings;

    /// <summary>已有一次在讀就略過（下次進前線會再讀）。</summary>
    private void RequestThreatReload()
    {
        if (Interlocked.Exchange(ref threatLoading, 1) == 1)
            return;
        var dir = Path.Combine(Svc.PluginInterface.GetPluginConfigDirectory(), FrontlineRecordJson.DirName);
        _ = Task.Run(() =>
        {
            try
            {
                var loaded = FrontlineRecordJson.LoadAll(dir, out var unreadable, out var example);
                var table = FrontlineThreat.Build(loaded.Select(x => x.Record), unreadable);
                threatTable = table;
                Svc.Log.Information($"[{ModuleInternalName}] 威脅外框：讀了 {table.Matches} 場前線紀錄、{table.Players} 名其他玩家；"
                    + $"3 級 {table.CountAt(3)}・2 級 {table.CountAt(2)}・1 級 {table.CountAt(1)} 人"
                    + (unreadable > 0 ? $"；讀不到 {unreadable} 份（例：{example}）" : string.Empty) + "。");
            }
            catch (Exception ex)
            {
                threatTable = FrontlineThreatTable.Empty;
                Svc.Log.Warning(ex, $"[{ModuleInternalName}] 威脅外框：讀前線紀錄失敗，本次不畫外框。");
            }
            finally
            {
                Volatile.Write(ref threatLoading, 0);
            }
        });
    }

    /// <summary>只在框架執行緒、物件表包裝還有效的同一幀內呼叫。</summary>
    private unsafe byte ThreatFor(IBattleChara o, CSCharacter* ch, FrontlineThreatTable table)
    {
        if (!ReferenceEquals(threatCacheFor, table))
        {
            threatByEntity.Clear();
            threatCacheFor = table;
        }

        var id = o.EntityId;
        if (threatByEntity.TryGetValue(id, out var level))
            return level;
        var name = o.Name.TextValue;
        // 名字還沒載入就不快取，下次重掃再查。
        if (name.Length == 0)
            return 0;
        level = table.LevelOf(name, ch->HomeWorld);
        threatByEntity[id] = level;
        return level;
    }

    private void ResetThreatMatch()
    {
        threatByEntity.Clear();
        threatCacheFor = null;
    }

    private void DrawThreatCheckbox()
    {
        var on = Config.ShowThreatRings;
        var disabled = !Config.ShowPlayers;
        if (disabled)
            ImGui.BeginDisabled();
        try
        {
            if (ImGui.Checkbox("威脅外框", ref on))
            {
                Config.ShowThreatRings = on;
                Plugin.Instance.Config.Save();
                playersTakenAt = ElapsedGate.Never;
                if (on)
                    RequestThreatReload();
            }
        }
        finally
        {
            if (disabled)
                ImGui.EndDisabled();
        }

        UiHelperTooltip(disabled ? "要先打開「俯視小圖上畫出其他玩家」才有敵人位置可以標。" : ThreatHelp);
        if (!on || disabled)
            return;

        ImGui.SameLine();
        var table = threatTable;
        if (table == null)
        {
            ImGui.TextDisabled("威脅 ?");
            UiHelperTooltip(Volatile.Read(ref threatLoading) == 1 ? "正在讀前線紀錄。" : "還沒讀前線紀錄；進前線時會自動讀。");
        }
        else if (table.Matches == 0)
        {
            ImGui.TextDisabled("威脅 ?");
            UiHelperTooltip(table.Unreadable > 0
                ? $"前線紀錄 {table.Unreadable} 份都讀不到，沒有資料可以算。"
                : "沒有前線紀錄（要開「前線戰績」模組打過才有），所有敵人都不畫外框。");
        }
        else
        {
            ImGui.TextDisabled($"{table.Matches} 場");
            UiHelperTooltip($"用 {table.Matches} 場紀錄算出：3 圈 {table.CountAt(3)} 人、2 圈 {table.CountAt(2)} 人、1 圈 {table.CountAt(1)} 人。\n"
                + "紀錄裡沒有的人不畫外框（不代表他不強，只是沒遇過或沒突出過）。");
        }
    }

    private const string ThreatHelp =
        "在俯視小圖的敵人點外多畫 1～3 圈：圈越多，表示這個人在你存下的前線戰績裡越常排進該場傷害、擊倒或協助的前 8 名。\n"
        + "3 圈＝突出 3 場以上且占見過場數一半以上；2 圈＝突出 2 場以上且約占三分之一；1 圈＝突出過、約占四分之一以上。\n"
        + "同一人以名字＋伺服器認；只用本機紀錄、不上傳。只顯示，不選目標。";

    /// <summary>敵人點外的同心圈；每圈先畫深色外框再畫隊伍色細線，不填色。</summary>
    private static void DrawThreatRings(ImDrawListPtr dl, Vector2 center, float dotRadius, byte level, uint color, uint outline)
    {
        var gap = UiScale.Px(2.5f);
        var thin = UiScale.Px(1.2f);
        for (var i = 1; i <= level && i <= FrontlineThreat.MaxLevel; i++)
        {
            var r = dotRadius + 1f + (gap * i);
            dl.AddCircle(center, r, outline, 0, thin + UiScale.Px(1.5f));
            dl.AddCircle(center, r, color, 0, thin);
        }
    }
}
