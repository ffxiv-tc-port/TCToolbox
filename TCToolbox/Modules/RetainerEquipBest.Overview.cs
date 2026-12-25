using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Interface.Utility.Raii;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using TCToolbox.Core;
using static TCToolbox.Core.RetainerGearRules;
using TcUiKit;

namespace TCToolbox.Modules;

/// <summary>傳喚鈴的僱員清單旁的「換裝總覽」，以及它用的僱員快照。</summary>
/// <remarks>
/// 只顯示、不按任何原生視窗。快照只在 <see cref="RetainerSnapshotGate"/> 認定容器屬於那位僱員時才記，只存 ItemId 等值。
/// 存檔：主執行緒序列化、背景寫檔，最多每 <see cref="SnapshotSaveIntervalMs"/> 一次；角色切換與停用時補寫一次。
/// 每位僱員各自用快照＋玩家目前的背包／兵裝庫／套裝重算，彼此不扣（同一件可能算給好幾位）。
/// </remarks>
public sealed unsafe partial class RetainerEquipBest
{
    private const string RetainerListAddon = "RetainerList";
    private const int SnapshotSaveIntervalMs = 5_000;
    private const int ObserveIntervalMs = 100;

    /// <summary>傳喚後這麼久還沒認定，記一行原因（每次傳喚一次）。</summary>
    private const int GateWaitLogMs = 3_000;

    private readonly RetainerSnapshotGate gate = new();
    private readonly RetainerSnapshotRound round = new();
    private Dictionary<ulong, RetainerGearSnapshot> snapshots = [];

    /// <summary>每次換掉或增減 <see cref="snapshots"/> 的內容就加一（快照物件記下後不再改）。</summary>
    private int snapshotsVersion;

    private ulong snapshotsCid;
    private string snapshotsPath = string.Empty;
    private Task<Dictionary<ulong, RetainerGearSnapshot>>? loadTask;
    private bool snapshotsDirty;
    private DateTime nextSaveAt;
    private Task? saveTask;
    private DateTime? gateWaitLoggedFor;

    private readonly List<OverviewRow> overviewRows = [];
    private string overviewHeader = string.Empty;
    private string overviewBlock = string.Empty;
    private bool overviewExpanded = true;

    /// <summary>上次重算總覽時的 <see cref="OverviewInputs"/>；<see langword="null"/>＝下次一定重算。</summary>
    private ulong? overviewInputs;

    private bool overviewFaultLogged;

    private sealed class OverviewRow
    {
        public string Name = string.Empty;
        public string Job = string.Empty;
        public string Status = string.Empty;
        public TcTone Tone;
        public bool Faint;
        public string Tooltip = string.Empty;
    }

    // ──────────────────────────── 每幀 ────────────────────────────

    /// <remarks>同一插件的 Framework.Update 共用一個 try/catch：這裡擲出去會讓之後的處理器整幀跳過，所以自己接住、只記一次。</remarks>
    private void TickOverview()
    {
        try
        {
            TickOverviewCore();
        }
        catch (Exception ex)
        {
            if (overviewFaultLogged) return;
            overviewFaultLogged = true;
            Svc.Log.Warning(ex, $"{LogPrefix} 換裝總覽／僱員快照出錯（本次載入只記這一次）");
        }
    }

    private void TickOverviewCore()
    {
        LogSnapshotRound(Svc.Condition[ConditionFlag.OccupiedSummoningBell]);
        if (!Config.ShowRetainerListOverview)
        {
            if (overviewRows.Count > 0 || overviewBlock.Length > 0) ClearOverview();
            MaybeSave();
            return;
        }

        var cid = Svc.PlayerState.ContentId;
        if (cid != snapshotsCid) SwitchCharacter(cid);
        if (cid == 0) return;

        PollLoad();

        var atBell = Svc.Condition[ConditionFlag.OccupiedSummoningBell];
        if (atBell && Throttle.Pass("RetainerEquipBest-Snapshot", ObserveIntervalMs)) ObserveRetainer();

        if (atBell && UiHelper.IsAddonReady(RetainerListAddon))
        {
            if (Throttle.Pass("RetainerEquipBest-Overview", 1_000))
            {
                var inputs = OverviewInputs();
                if (inputs != overviewInputs)
                {
                    RebuildOverview();
                    overviewInputs = inputs;
                }
            }
        }
        else if (overviewRows.Count > 0 || overviewBlock.Length > 0)
        {
            ClearOverview();
        }

        MaybeSave();
    }

    private void DisableOverview()
    {
        LogSnapshotRound(atBell: false);
        FlushSave();
        gate.Reset();
        snapshots = [];
        snapshotsVersion++;
        snapshotsCid = 0;
        snapshotsPath = string.Empty;
        loadTask = null;
        ClearOverview();
    }

    private void ClearOverview()
    {
        overviewRows.Clear();
        overviewHeader = string.Empty;
        overviewBlock = string.Empty;
        overviewInputs = null;
    }

    // ──────────────────────────── 快照 ────────────────────────────

    private void SwitchCharacter(ulong cid)
    {
        LogSnapshotRound(atBell: false);
        FlushSave();
        snapshots = [];
        snapshotsVersion++;
        snapshotsDirty = false;
        pendingTakes.Clear();
        gate.Reset();
        ClearOverview();
        snapshotsCid = cid;
        loadTask = null;
        snapshotsPath = string.Empty;
        if (cid == 0) return;

        snapshotsPath = RetainerGearSnapshotStore.PathFor(Svc.PluginInterface.GetPluginConfigDirectory(), cid);
        var path = snapshotsPath;
        loadTask = Task.Run(() => RetainerGearSnapshotStore.Load(path));
    }

    /// <summary>存檔讀完就併進來；這次已經記下的優先（比檔案新）。</summary>
    private void PollLoad()
    {
        if (loadTask is not { IsCompleted: true } task) return;
        loadTask = null;
        if (task.IsCompletedSuccessfully)
        {
            foreach (var (id, snap) in task.Result) snapshots.TryAdd(id, snap);
            snapshotsVersion++;
        }
        else
        {
            Svc.Log.Information($"{LogPrefix} 讀不到上次記下的僱員快照，全部當作沒讀過：{task.Exception?.GetBaseException().Message}");
        }
    }

    private void MaybeSave()
    {
        if (!snapshotsDirty || snapshotsPath.Length == 0 || loadTask != null || DateTime.UtcNow < nextSaveAt) return;
        if (saveTask is { IsCompleted: false }) return;

        var bytes = RetainerGearSnapshotStore.Serialize(snapshots.Values);
        snapshotsDirty = false;
        nextSaveAt = DateTime.UtcNow.AddMilliseconds(SnapshotSaveIntervalMs);
        saveTask = StartWrite(snapshotsPath, bytes);
    }

    // 每幀都會呼叫 MaybeSave：lambda 捕獲的區域變數放在這裡，閉包才不會在它的早退路徑上配置。
    private static Task StartWrite(string path, byte[] bytes) =>
        Task.Run(() => RetainerGearSnapshotStore.Write(path, bytes));

    /// <summary>角色切換或停用時：沒寫出去的當場寫（檔很小，只發生一次）。</summary>
    private void FlushSave()
    {
        if (!snapshotsDirty || snapshotsPath.Length == 0) return;
        try
        {
            loadTask?.Wait(1_000);
            PollLoad();
            if (loadTask != null) return;
            saveTask?.Wait(1_000);
        }
        catch (AggregateException)
        {
            // 讀檔或上一次寫檔失敗已各自記過；這裡照樣把目前的內容寫出去。
        }

        snapshotsDirty = false;
        RetainerGearSnapshotStore.Write(snapshotsPath, RetainerGearSnapshotStore.Serialize(snapshots.Values));
    }

    private void ObserveRetainer()
    {
        var now = DateTime.UtcNow;
        var summoned = RetainerGear.TryGetSummonedRetainer(out var retainerId, out var objectId);
        var loaded = RetainerGear.TryGetEquipContainer(out _) && AllLoaded(InventoryScan.RetainerPages);
        var bagCount = loaded ? CountOccupied(InventoryScan.RetainerPages) : 0;
        var expected = summoned && TryGetRetainer(retainerId, out var listed) ? listed.ItemCount : -1;
        var observation = new RetainerSnapshotGate.Observation(
            summoned, retainerId, objectId, loaded, loaded ? Fingerprint() : 0, bagCount, expected);

        var owner = gate.Observe(observation, now);
        if (owner != 0)
        {
            RecordSnapshot(owner, bagCount);
            return;
        }

        if (gate.ArmedAt is { } armed && gateWaitLoggedFor != armed && (now - armed).TotalMilliseconds >= GateWaitLogMs)
        {
            gateWaitLoggedFor = armed;
            Svc.Log.Information($"{LogPrefix} 這次傳喚的僱員快照先不記：{gate.Waiting}。");
        }
    }

    private void RecordSnapshot(ulong retainerId, int bagCount)
    {
        if (!TryGetRetainer(retainerId, out var retainer) || retainer.ClassJob == 0) return;
        if (!TryCaptureRetainer(retainer, out var snap, out var reason))
        {
            Svc.Log.Information($"{LogPrefix} 僱員快照沒記成：{reason}。");
            return;
        }

        snapshots[retainerId] = snap;
        snapshotsVersion++;
        snapshotsDirty = true;
        var label = RetainerLabel(retainer.ClassJob, retainer.Level);
        round.Add(retainerId,
            $"{label}（身上 {snap.Equipped.Count}・背包裝備 {(snap.BagKnown ? snap.Bag.Count.ToString() : "?")}・背包格 {bagCount}／清單 {retainer.ItemCount}）",
            Environment.TickCount64);
        VerifyPendingTakes(retainerId, snap, label);
    }

    /// <summary>一輪一行：待在傳喚鈴前時先攢著，離開時才寫。「先不記」「沒記成」「複查」照舊當場寫。</summary>
    private void LogSnapshotRound(bool atBell)
    {
        if (round.TryFlush(atBell, Environment.TickCount64, out var line))
            Svc.Log.Information($"{LogPrefix} 記下僱員快照 {line}。");
    }

    private static int CountOccupied(InventoryType[] types)
    {
        var n = 0;
        foreach (var t in types)
        {
            if (!RetainerGear.TryGetContainer(t, out var container)) continue;
            for (var i = 0; i < container->Size; i++)
            {
                var item = container->GetInventorySlot(i);
                if (item != null && item->ItemId != 0) n++;
            }
        }

        return n;
    }

    private static readonly InventoryType[] FingerprintContainers =
    [
        InventoryType.RetainerEquippedItems,
        InventoryType.RetainerPage1, InventoryType.RetainerPage2, InventoryType.RetainerPage3, InventoryType.RetainerPage4,
        InventoryType.RetainerPage5, InventoryType.RetainerPage6, InventoryType.RetainerPage7,
        InventoryType.RetainerMarket,
    ];

    /// <summary>僱員容器內容的 FNV-1a 雜湊（含各容器載入與否、每格 ItemId／HQ／數量）。</summary>
    private static ulong Fingerprint()
    {
        var h = 14695981039346656037UL;
        void Mix(ulong v)
        {
            h ^= v;
            h *= 1099511628211UL;
        }

        foreach (var type in FingerprintContainers)
        {
            if (!RetainerGear.TryGetContainer(type, out var container))
            {
                Mix(ulong.MaxValue);
                continue;
            }

            Mix((ulong)container->Size);
            for (var i = 0; i < container->Size; i++)
            {
                var item = container->GetInventorySlot(i);
                if (item == null)
                {
                    Mix(0xFFFF_FFFFUL);
                    continue;
                }

                Mix(item->ItemId | ((ulong)(RetainerGear.IsHq(item) ? 1 : 0) << 32));
                Mix((uint)item->Quantity);
            }
        }

        return h;
    }

    // ──────────────────────────── 總覽 ────────────────────────────

    /// <summary>
    /// <see cref="RebuildOverview"/> 讀到的全部輸入的 FNV-1a 雜湊：和上次重算時相同＝重算結果也相同，沿用上次的列。
    /// </summary>
    /// <remarks>
    /// 契約：重算讀到的每一樣都要混進來（設定、讀檔中與否、<see cref="snapshotsVersion"/>、僱員清單與顯示順序、
    /// 玩家持有的容器、套裝）；漏一樣＝那一樣變了總覽不會跟著更新。多混不影響正確性，只會多重算。
    /// </remarks>
    private ulong OverviewInputs()
    {
        var h = 14695981039346656037UL;
        Mix(ref h, Config.IncludeGearsetItems ? 1UL : 0UL);
        Mix(ref h, loadTask != null ? 1UL : 0UL);
        Mix(ref h, (ulong)(uint)snapshotsVersion);

        var manager = RetainerManager.Instance();
        if (manager == null || !manager->IsReady)
        {
            Mix(ref h, ulong.MaxValue);
        }
        else
        {
            var list = manager->Retainers;
            Mix(ref h, (ulong)list.Length);
            for (var i = 0; i < list.Length; i++)
            {
                ref var r = ref list[i];
                Mix(ref h, r.RetainerId);
                Mix(ref h, r.ClassJob | ((ulong)r.Level << 8) | ((ulong)r.VentureId << 16));
                MixBytes(ref h, r.Name);
            }

            MixBytes(ref h, manager->DisplayOrder);
        }

        foreach (var type in RetainerGear.PlayerHeldContainers)
        {
            if (!RetainerGear.TryGetContainer(type, out var container))
            {
                Mix(ref h, ulong.MaxValue);
                continue;
            }

            Mix(ref h, (ulong)container->Size);
            for (var i = 0; i < container->Size; i++)
            {
                var item = container->GetInventorySlot(i);
                Mix(ref h, item == null ? 0xFFFF_FFFFUL : item->ItemId | ((ulong)(RetainerGear.IsHq(item) ? 1 : 0) << 32));
            }
        }

        var gearsets = RaptureGearsetModule.Instance();
        if (gearsets == null)
        {
            Mix(ref h, ulong.MaxValue);
        }
        else
        {
            var entries = gearsets->Entries;
            Mix(ref h, (ulong)entries.Length);
            for (var i = 0; i < entries.Length; i++)
            {
                ref var entry = ref entries[i];
                MixBytes(ref h, entry.Name);
                var items = entry.Items;
                for (var j = 0; j < items.Length; j++) Mix(ref h, items[j].ItemId);
            }
        }

        return h;

        static void Mix(ref ulong h, ulong v)
        {
            h ^= v;
            h *= 1099511628211UL;
        }

        static void MixBytes(ref ulong h, ReadOnlySpan<byte> bytes)
        {
            Mix(ref h, (ulong)bytes.Length);
            foreach (var b in bytes) Mix(ref h, b);
        }
    }

    private void RebuildOverview()
    {
        ClearOverview();
        var manager = RetainerManager.Instance();
        if (manager == null || !manager->IsReady)
        {
            overviewBlock = "僱員資料尚未就緒";
            return;
        }

        var playerOk = TryReadPlayerSide(out var player, out var playerReason);
        var order = new List<int>();
        for (var i = 0; i < manager->Retainers.Length; i++)
            if (manager->Retainers[i].RetainerId != 0) order.Add(i);
        var display = manager->DisplayOrder;
        var rank = new int[manager->Retainers.Length];
        for (var i = 0; i < rank.Length; i++)
        {
            var at = display.IndexOf((byte)i);
            rank[i] = at < 0 ? int.MaxValue : at;
        }

        order.Sort((x, y) => rank[x] != rank[y] ? rank[x].CompareTo(rank[y]) : x.CompareTo(y));

        int canChange = 0, notRead = 0, unknown = 0;
        foreach (var index in order)
        {
            var retainer = manager->Retainers[index];
            var row = EvaluateOverview(retainer, playerOk ? player : null, playerReason);
            if (row.Tone == TcTone.Ok) canChange++;
            else if (row.Status == "沒讀過") notRead++;
            else if (row.Faint) unknown++;
            overviewRows.Add(row);
        }

        var sb = new StringBuilder($"換裝總覽：可換 {canChange} 位");
        if (notRead > 0) sb.Append($"・沒讀過 {notRead} 位");
        if (unknown > 0) sb.Append($"・判不出 {unknown} 位");
        overviewHeader = sb.ToString();
    }

    private OverviewRow EvaluateOverview(RetainerManager.Retainer retainer, PlayerSide? player, string playerReason)
    {
        var row = new OverviewRow
        {
            Name = ReadRetainerName(ref retainer),
            Job = retainer.ClassJob == 0 ? "—" : $"{JobNames.Get(retainer.ClassJob).Full} {retainer.Level}",
            Faint = true,
        };
        var venture = retainer.VentureId != 0;

        if (retainer.ClassJob == 0)
        {
            row.Status = "還沒有職業";
            return row;
        }

        if (!snapshots.TryGetValue(retainer.RetainerId, out var snap))
        {
            row.Status = loadTask != null ? "?" : "沒讀過";
            row.Tooltip = loadTask != null
                ? "正在讀上次記下的資料。"
                : "還沒讀過這位僱員的裝備：選一次這位僱員（傳喚出來就好，不用開裝備視窗）就會記下。";
            return row;
        }

        var when = $"上次讀到：{snap.CapturedUtc.ToLocalTime():MM-dd HH:mm}";
        if (snap.Job != retainer.ClassJob)
        {
            row.Status = "判不出";
            row.Tooltip = $"職業和上次讀到時不同，請重新選一次這位僱員。\n{when}";
            return row;
        }

        if (player == null)
        {
            row.Status = "判不出";
            row.Tooltip = $"{playerReason}。\n{when}";
            return row;
        }

        var plan = BuildPlan(ComposeInput(new RetainerSpec(retainer.ClassJob, retainer.Level), player, snap));
        var unknownRows = 0;
        foreach (var r in plan.Rows) if (r.State == RowState.Unknown) unknownRows++;

        if (plan.Notice.Length > 0)
        {
            row.Status = "判不出";
            row.Tooltip = $"{plan.Notice}。\n{when}";
            return row;
        }

        if (plan.UpgradeCount > 0)
        {
            row.Status = $"可換 {plan.UpgradeCount} 件（平均 {plan.AverageBefore:0.#}→{plan.AverageAfter:0.#}）";
            if (unknownRows > 0) row.Status += $"・{unknownRows} 格判不出";
            row.Tone = TcTone.Ok;
            row.Faint = false;
        }
        else if (unknownRows > 0)
        {
            row.Status = $"判不出（{unknownRows} 格）";
        }
        else
        {
            row.Status = "已是最高";
            row.Faint = false;
        }

        if (venture) row.Status += "・探險中";
        row.Tooltip = BuildOverviewTooltip(plan, venture, when, IsGathererJob(retainer.ClassJob));
        return row;
    }

    private static string BuildOverviewTooltip(Plan plan, bool venture, string when, bool gatherer)
    {
        var sb = new StringBuilder();
        foreach (var r in plan.Rows)
        {
            var slot = SlotName(r.Slot);
            if (r.State == RowState.Upgrade && r.Pick is { } pick)
            {
                sb.Append(slot).Append("：").Append(r.Current is { } cur ? Brief(cur) : "（空）").Append(" → ").Append(Brief(pick))
                  .Append("（").Append(SourceName(pick.Source)).AppendLine("）");
            }
            else if (r.State == RowState.Unknown)
            {
                sb.Append(slot).Append("：判不出").AppendLine(r.Reason.Length > 0 ? $"（{r.Reason}）" : string.Empty);
            }

            if (r.BetterExcluded is { } ex)
                sb.Append(slot).Append("＊另有 ").Append(Brief(ex)).Append("（").Append(SourceName(ex.Source)).Append("）不納入：")
                  .AppendLine(Describe(r.BetterExcludedWhy));
            if (r.RetainerBagBetter is { } rb)
                sb.Append(slot).Append("：僱員背包裡有更好的 ").Append(Brief(rb))
                  .AppendLine(gatherer ? "（採集職僱員不自動拿出）" : "（這一格判不出，不會自動拿出）");
        }

        if (plan.UpgradeCount > 0 && plan.BagSlotsNeeded > 0) sb.AppendLine($"套用時背包要有 {plan.BagSlotsNeeded} 格空位。");
        if (venture) sb.AppendLine("探險中無法更換裝備（遊戲限制），收回探險後才能換。");
        sb.AppendLine("每位僱員分開算：同一件可能同時算給好幾位，先換的先拿；實際以打開裝備視窗時的清單為準。");
        sb.Append(when);
        return sb.ToString();
    }

    /// <summary>有界讀取：名字欄位剛好塞滿沒有結尾 0 時不往後掃（同 RetainerBatchRetrieve）。</summary>
    private static string ReadRetainerName(ref RetainerManager.Retainer retainer)
    {
        ReadOnlySpan<byte> span = retainer.Name;
        var length = span.IndexOf((byte)0);
        if (length < 0) length = span.Length;
        return length == 0 ? "?" : Encoding.UTF8.GetString(span[..length]);
    }

    // ──────────────────────────── 繪製 ────────────────────────────

    private void DrawOverviewWindow()
    {
        if (overviewRows.Count == 0 && overviewBlock.Length == 0) return;

        var addon = UiHelper.GetAddon(RetainerListAddon);
        if (!UiHelper.IsReady(addon)) return;

        var position = new Vector2(addon->GetX() + addon->GetScaledWidth(true) + 4f, addon->GetY());
        ImGui.SetNextWindowPos(position, ImGuiCond.Always, Vector2.Zero);
        const ImGuiWindowFlags flags = ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoTitleBar |
                                       ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoSavedSettings |
                                       ImGuiWindowFlags.NoFocusOnAppearing;
        if (ImGui.Begin("###TCToolboxRetainerEquipOverview", flags))
            DrawOverview();

        ImGui.End();
    }

    private void DrawOverview()
    {
        var arrow = overviewExpanded ? "▾" : "▸";
        if (overviewBlock.Length > 0) ImGui.TextDisabled($"換裝總覽：？（{overviewBlock}） {arrow}");
        else ImGui.TextUnformatted($"{overviewHeader} {arrow}");
        if (ImGui.IsItemHovered()) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        if (ImGui.IsItemClicked()) overviewExpanded = !overviewExpanded;

        if (TcUi.InfoMarker())
            HelpText.Tooltip("每位僱員用「上次選到他時記下的裝備」加上你目前的背包、兵裝庫與套裝估算，只顯示、不會動任何東西。\n" +
                             "要換裝請照常選那位僱員、打開裝備視窗按「套用」。");

        if (!overviewExpanded || overviewRows.Count == 0) return;

        const ImGuiTableFlags tableFlags = ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerV;
        using var table = ImRaii.Table("##retainer-equip-overview", 3, tableFlags);
        if (!table) return;

        ImGui.TableSetupColumn("僱員", ImGuiTableColumnFlags.WidthFixed, UiScale.Px(120f));
        ImGui.TableSetupColumn("職業");
        ImGui.TableSetupColumn("換裝");
        ImGui.TableHeadersRow();

        foreach (var row in overviewRows)
        {
            ImGui.TableNextRow();
            OverviewCell(row.Name, row, false);
            OverviewCell(row.Job, row, false);
            OverviewCell(row.Status, row, true);
        }
    }

    private static void OverviewCell(string text, OverviewRow row, bool colored)
    {
        ImGui.TableNextColumn();
        if (colored && row.Faint) ImGui.TextDisabled(text);
        else if (colored && row.Tone == TcTone.Ok) ImGui.TextColored(UpgradeColor, text);
        else ImGui.TextUnformatted(text);

        if (row.Tooltip.Length > 0 && ImGui.IsItemHovered()) HelpText.Tooltip(row.Tooltip);
    }

    private void DrawOverviewConfig()
    {
        var show = Config.ShowRetainerListOverview;
        if (ImGui.Checkbox("在傳喚鈴的僱員清單旁列出每位僱員能不能換裝", ref show))
        {
            Config.ShowRetainerListOverview = show;
            Plugin.Instance.Config.Save();
        }

        if (ImGui.IsItemHovered())
            HelpText.Tooltip("每次選到一位僱員（你自己選或 AutoRetainer 選都算）就記下他身上與背包裡的裝備，" +
                             "存在插件設定資料夾的 RetainerGearCache（每個角色一個檔，重開遊戲後也看得到）。" +
                             "關掉就不再記錄、也不顯示。");
    }
}
