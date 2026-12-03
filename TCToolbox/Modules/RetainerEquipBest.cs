using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using Lumina.Excel.Sheets;
using TCToolbox.Core;
using static TCToolbox.Core.RetainerGearRules;

namespace TCToolbox.Modules;

/// <summary>
/// 僱員裝備視窗旁的「最高品級建議」面板：列出背包與兵裝庫裡更好的裝備，按「套用」才逐件更換。
/// </summary>
/// <remarks>
/// 🔴 搬移一律走 <see cref="RetainerGear.Move"/>（同一幀重跑在場守衛、a6 寫死）；本檔不直接呼叫 MoveItemSlot。
/// 🔴 原生指標只在 <see cref="OnUpdate"/> 那一幀內使用；跨幀只存 ItemId／容器編號／格號，用前重新核對。
/// 出錯一律整條停下、不按任何框、不自動復原，聊天欄說一次、細節寫 Information（前綴 <see cref="LogPrefix"/>）。
/// </remarks>
public sealed unsafe class RetainerEquipBest : TcModule
{
    public override string InternalName => "RetainerEquipBest";
    public override string DisplayName => "僱員裝備：最高品級建議與套用";

    public override string Description =>
        "開啟僱員的裝備視窗時，旁邊多一個「最高品級建議」面板：從你的背包與兵裝庫找出這位僱員穿得上、品級更高的裝備，" +
        "逐部位列出「目前 → 建議」。按下「套用」才一件一件更換，每件都等伺服器確認；換下來的放進你的背包。" +
        "僱員背包裡有更好的只提示、不自動拿出。套裝使用中的裝備預設不拿。出錯會停下並在聊天欄說明，不會自動復原。";

    public override ModuleCategory Category => ModuleCategory.Inventory;

    public override bool IsManualTrigger => true;

    public override bool HasConfigUI => true;

    private const string LogPrefix = "[僱員換裝]";

    private const int StableMs = 3_000;
    private const int ConfirmLimitMs = 10_000;
    private const int MoveIntervalMs = 200;

    /// <summary>伺服器退回實測最慢約 10.6 秒，最後讀回要等過這個時間。</summary>
    private const int FinalReadbackDelayMs = 11_000;

    private const uint GatheringParam = 72;
    private const uint PerceptionParam = 73;

    private RetainerEquipBestConfig Config => Plugin.Instance.Config.RetainerEquipBest;

    private readonly TaskQueue queue = new() { DefaultTimeoutMs = 20_000, Owner = "RetainerEquipBest" };

    private readonly Dictionary<uint, ItemFacts?> factsCache = [];
    private readonly Dictionary<(uint Category, int Job), bool> jobCache = [];

    // ── 掃描快照（Draw 只讀這些）──
    private Plan? plan;
    private string planSignature = string.Empty;
    private ulong planRetainerId;
    private string planRetainerLabel = string.Empty;
    private readonly List<RowView> rowViews = [];
    private string scanBlockReason = "還沒掃描";
    private bool presenceOk;
    private string presenceReason = string.Empty;
    private int emptyBagSlots = -1;
    private string applyBlockReason = "還沒掃描";
    private bool expanded;

    private string lastLoggedPresence = string.Empty;
    private string lastLoggedSignature = string.Empty;

    // ── 按鈕旗標（Draw 立、OnUpdate 接）──
    private bool startRequested;
    private string requestedSignature = string.Empty;
    private bool rescanRequested;

    // ── 執行中 ──
    private readonly List<RunRow> runRows = [];
    private RunRow? activeRow;
    private ulong runRetainerId;
    private int runDone;
    private readonly Dictionary<(uint Id, bool Hq), int> baselineCounts = [];
    private string lastRunSummary = string.Empty;

    private sealed class RowView
    {
        public string Slot = string.Empty;
        public string Current = string.Empty;
        public string Pick = string.Empty;
        public string Diff = string.Empty;
        public string State = string.Empty;
        public RowState Kind;
        public bool Faint;
        public string Tooltip = string.Empty;
    }

    private sealed class RunRow
    {
        public int Slot;
        public string SlotLabel = string.Empty;
        public uint NewId;
        public bool NewHq;
        public string NewName = string.Empty;
        public InventoryType NewType;
        public int NewIndex;
        public bool FromArmory;
        public bool HasOld;
        public uint OldId;
        public bool OldHq;
        public string OldName = string.Empty;
        public InventoryType OldType = InventoryType.Invalid;
        public int OldIndex = -1;
    }

    protected override void OnEnable()
    {
        queue.OnTimeout = step => Fail(activeRow, $"步驟「{step}」逾時", "等待超過上限");
        queue.OnException = (step, ex) => Fail(activeRow, $"步驟「{step}」發生錯誤", ex.GetType().Name);

        Svc.AddonLifecycle.RegisterListener(AddonEvent.PreFinalize, RetainerGear.CharacterAddon, OnCharacterFinalize);
        Svc.Framework.Update += OnUpdate;
        Svc.PluginInterface.UiBuilder.Draw += DrawOverlay;
    }

    protected override void OnDisable()
    {
        Svc.AddonLifecycle.UnregisterListener(OnCharacterFinalize);
        Svc.Framework.Update -= OnUpdate;
        Svc.PluginInterface.UiBuilder.Draw -= DrawOverlay;

        queue.Abort();
        runRows.Clear();
        activeRow = null;
        ClearSnapshot("還沒掃描");
        factsCache.Clear();
        jobCache.Clear();
        startRequested = false;
        rescanRequested = false;
    }

    public override string? StopForFleetEmergency()
    {
        if (!queue.IsBusy) return null;

        var step = queue.CurrentStep;
        Svc.Log.Information($"{LogPrefix} 全艦隊急停：中止於「{step}」，已完成 {runDone}/{runRows.Count} 件。");
        EndRun($"已由全艦隊急停停止（已完成 {runDone}/{runRows.Count} 件）。");
        return $"{DisplayName}（中止於「{step}」）";
    }

    // ──────────────────────────── 每幀 ────────────────────────────

    private void OnUpdate(IFramework _)
    {
        queue.Tick();

        if (startRequested)
        {
            startRequested = false;
            StartApply();
        }

        if (!UiHelper.IsAddonReady(RetainerGear.CharacterAddon))
        {
            if (plan != null || rowViews.Count > 0) ClearSnapshot("僱員裝備視窗沒有開著");
            lastLoggedPresence = string.Empty;
            lastLoggedSignature = string.Empty;
            return;
        }

        if (queue.IsBusy) return;
        if (!rescanRequested && !Throttle.Pass("RetainerEquipBest-Scan", 1_000)) return;

        rescanRequested = false;
        RefreshScan();
    }

    private void OnCharacterFinalize(AddonEvent type, AddonArgs args)
    {
        if (!queue.IsBusy) return;
        Fail(activeRow, "僱員裝備視窗已關閉", "視窗中途關閉，最後讀回沒有做");
    }

    private void ClearSnapshot(string reason)
    {
        plan = null;
        planSignature = string.Empty;
        planRetainerId = 0;
        planRetainerLabel = string.Empty;
        rowViews.Clear();
        scanBlockReason = reason;
        presenceOk = false;
        presenceReason = string.Empty;
        emptyBagSlots = -1;
        applyBlockReason = reason;
    }

    private void RefreshScan()
    {
        presenceOk = RetainerGear.CheckPresence(0, out presenceReason, out var diagnostic);
        if (!presenceOk && presenceReason != lastLoggedPresence)
        {
            lastLoggedPresence = presenceReason;
            Svc.Log.Information($"{LogPrefix} 在場檢查不成立：{presenceReason}。{diagnostic}");
        }
        else if (presenceOk)
        {
            lastLoggedPresence = string.Empty;
        }

        if (!TryBuildPlan(out var fresh, out var retainerId, out var label, out var reason))
        {
            ClearSnapshot(reason);
            presenceOk = RetainerGear.CheckPresence(0, out presenceReason, out _);
            return;
        }

        plan = fresh;
        planRetainerId = retainerId;
        planRetainerLabel = label;
        planSignature = Signature(fresh);
        scanBlockReason = string.Empty;
        emptyBagSlots = RetainerGear.CountEmptyBagSlots();
        BuildRowViews(fresh);
        applyBlockReason = ComputeApplyBlock(fresh, retainerId);

        if (planSignature != lastLoggedSignature)
        {
            lastLoggedSignature = planSignature;
            Svc.Log.Information($"{LogPrefix} 清單：{label}；{DescribePlanForLog(fresh)}；背包空格 需要 {fresh.BagSlotsNeeded}／目前 {emptyBagSlots}。");
        }
    }

    private string ComputeApplyBlock(Plan p, ulong retainerId)
    {
        if (queue.IsBusy) return "套用中";
        if (!presenceOk) return $"無法確認僱員在場（{presenceReason}）";
        if (!CheckRunConditions(retainerId, out var why)) return why;
        if (RetainerGear.TryGetOpenConfirm(out var confirm)) return $"有確認框開著（{confirm}）";
        if (InventoryManager.MemberFunctionPointers.MoveItemSlot == null) return "MoveItemSlot 特徵碼沒有解析出來";
        if (p.UpgradeCount == 0) return "沒有可換的部位";
        if (emptyBagSlots < 0) return "背包讀不到";
        if (emptyBagSlots < p.BagSlotsNeeded) return $"背包空格不足：需要 {p.BagSlotsNeeded} 格、目前 {emptyBagSlots} 格";
        return string.Empty;
    }

    /// <summary>AutoRetainer 只讀 IsBusy：有載入卻讀不到、或忙碌中都不動；探險中遊戲不讓換裝。</summary>
    private static bool CheckRunConditions(ulong retainerId, out string reason)
    {
        if (PluginPresence.IsLoaded("AutoRetainer") != false)
        {
            if (!AutoRetainerIpc.TryGetIsBusy(out var busy))
            {
                reason = "讀不到 AutoRetainer 的狀態";
                return false;
            }

            if (busy)
            {
                reason = "AutoRetainer 忙碌中";
                return false;
            }
        }

        if (!TryGetRetainer(retainerId, out var retainer))
        {
            reason = "讀不到僱員資料";
            return false;
        }

        if (retainer.VentureId != 0)
        {
            reason = "探險中無法更換裝備（遊戲限制）";
            return false;
        }

        reason = string.Empty;
        return true;
    }

    private static bool TryGetRetainer(ulong retainerId, out RetainerManager.Retainer retainer)
    {
        retainer = default;
        var manager = RetainerManager.Instance();
        if (manager == null || !manager->IsReady) return false;

        var id = retainerId != 0 ? retainerId : manager->LastSelectedRetainerId;
        if (id == 0) return false;

        var list = manager->Retainers;
        for (var i = 0; i < list.Length; i++)
        {
            if (list[i].RetainerId != id) continue;
            retainer = list[i];
            return true;
        }

        return false;
    }

    // ──────────────────────────── 掃描 ────────────────────────────

    private bool TryBuildPlan(out Plan result, out ulong retainerId, out string label, out string reason)
    {
        result = new Plan();
        retainerId = 0;
        label = string.Empty;

        if (!TryGetRetainer(0, out var retainer))
        {
            reason = "讀不到目前選取的僱員";
            return false;
        }

        retainerId = retainer.RetainerId;
        label = $"{JobNames.Get(retainer.ClassJob).Full} {retainer.Level} 級";

        if (!RetainerGear.TryGetEquipContainer(out var equip))
        {
            reason = "僱員裝備欄尚未載入";
            return false;
        }

        var input = new PlanInput
        {
            Retainer = new RetainerSpec(retainer.ClassJob, retainer.Level),
            IncludeGearset = Config.IncludeGearsetItems,
        };
        var job = (int)retainer.ClassJob;
        input.JobAllowed = category => JobAllowed(category, job);

        var retainerHeld = new HashSet<uint>();
        foreach (var slot in DisplayOrder)
        {
            var item = equip->GetInventorySlot(slot);
            if (item == null || item->ItemId == 0) continue;

            retainerHeld.Add(item->ItemId);
            if (GetFacts(item->ItemId) is { } facts)
            {
                input.Equipped[slot] = new Candidate(facts, RetainerGear.IsHq(item), GearSource.Equipped,
                                                     (int)InventoryType.RetainerEquippedItems, slot, string.Empty);
            }
            else
            {
                input.EquippedUnknown[slot] = true;
            }
        }

        foreach (var type in RetainerGear.PlayerHeldContainers)
        {
            if (!RetainerGear.TryGetContainer(type, out var container))
            {
                reason = $"你的 {type} 沒有載入";
                return false;
            }

            for (var i = 0; i < container->Size; i++)
            {
                var item = container->GetInventorySlot(i);
                if (item != null && item->ItemId != 0) input.PlayerHeld.Add(item->ItemId);
            }
        }

        var gearsets = BuildGearsetMap();
        AddCandidates(input.Player, RetainerGear.PlayerBags, GearSource.Bag, gearsets);
        AddCandidates(input.Player, RetainerGear.ArmoryForRetainer, GearSource.Armory, gearsets);

        input.RetainerBagKnown = true;
        foreach (var page in RetainerGear.RetainerPages)
        {
            if (!RetainerGear.TryGetContainer(page, out _))
            {
                input.RetainerBagKnown = false;
                break;
            }
        }

        if (input.RetainerBagKnown)
        {
            AddCandidates(input.RetainerBag, RetainerGear.RetainerPages, GearSource.RetainerBag, null);
            AddHeldIds(RetainerGear.RetainerPages, retainerHeld);
        }

        var marketKnown = RetainerGear.TryGetContainer(InventoryType.RetainerMarket, out _);
        if (marketKnown) AddHeldIds([InventoryType.RetainerMarket], retainerHeld);
        input.RetainerUniqueHeld = input.RetainerBagKnown && marketKnown ? retainerHeld : null;

        result = BuildPlan(input);
        reason = string.Empty;
        return true;
    }

    private void AddCandidates(
        List<Candidate> into, InventoryType[] types, GearSource source, Dictionary<uint, string>? gearsets)
    {
        foreach (var type in types)
        {
            if (!RetainerGear.TryGetContainer(type, out var container)) continue;

            for (var i = 0; i < container->Size; i++)
            {
                var item = container->GetInventorySlot(i);
                if (item == null || item->ItemId == 0) continue;
                if (GetFacts(item->ItemId) is not { PrimarySlot: >= 0 } facts) continue;

                var gearset = gearsets != null && gearsets.TryGetValue(item->ItemId, out var name) ? name : string.Empty;
                into.Add(new Candidate(facts, RetainerGear.IsHq(item), source, (int)type, i, gearset));
            }
        }
    }

    private static void AddHeldIds(InventoryType[] types, HashSet<uint> into)
    {
        foreach (var type in types)
        {
            if (!RetainerGear.TryGetContainer(type, out var container)) continue;
            for (var i = 0; i < container->Size; i++)
            {
                var item = container->GetInventorySlot(i);
                if (item != null && item->ItemId != 0) into.Add(item->ItemId);
            }
        }
    }

    /// <summary>套裝用到的道具（基礎 ItemId → 套裝名）。</summary>
    /// <remarks>不濾掉沒建立的套裝欄位、HQ 編碼一律去掉再比：錯的方向只會多排除幾件。</remarks>
    private static Dictionary<uint, string> BuildGearsetMap()
    {
        var map = new Dictionary<uint, string>();
        var module = RaptureGearsetModule.Instance();
        if (module == null) return map;

        var entries = module->Entries;
        for (var i = 0; i < entries.Length; i++)
        {
            ref var entry = ref entries[i];
            var items = entry.Items;
            string? name = null;
            for (var j = 0; j < items.Length; j++)
            {
                var id = items[j].ItemId % 1_000_000;
                if (id == 0 || map.ContainsKey(id)) continue;

                name ??= entry.NameString is { Length: > 0 } n ? n : $"#{i + 1}";
                map[id] = name;
            }
        }

        return map;
    }

    private ItemFacts? GetFacts(uint itemId)
    {
        if (factsCache.TryGetValue(itemId, out var cached)) return cached;

        ItemFacts? facts = null;
        if (Svc.Data.GetExcelSheet<Item>().GetRowOrDefault(itemId) is { } row &&
            row.EquipSlotCategory.RowId != 0 && row.EquipSlotCategory.ValueNullable is { } esc)
        {
            ReadOnlySpan<sbyte> columns =
            [
                esc.MainHand, esc.OffHand, esc.Head, esc.Body, esc.Gloves, esc.Waist, esc.Legs, esc.Feet,
                esc.Ears, esc.Neck, esc.Wrists, esc.FingerL, esc.FingerR, esc.SoulCrystal,
            ];
            var primary = ClassifySlot(columns, out var supported);

            int gathering = 0, perception = 0, gatheringHq = 0, perceptionHq = 0;
            for (var i = 0; i < row.BaseParam.Count && i < row.BaseParamValue.Count; i++)
            {
                if (row.BaseParam[i].RowId == GatheringParam) gathering += row.BaseParamValue[i];
                else if (row.BaseParam[i].RowId == PerceptionParam) perception += row.BaseParamValue[i];
            }

            for (var i = 0; i < row.BaseParamSpecial.Count && i < row.BaseParamValueSpecial.Count; i++)
            {
                if (row.BaseParamSpecial[i].RowId == GatheringParam) gatheringHq += row.BaseParamValueSpecial[i];
                else if (row.BaseParamSpecial[i].RowId == PerceptionParam) perceptionHq += row.BaseParamValueSpecial[i];
            }

            facts = new ItemFacts(itemId, (int)row.LevelItem.RowId, row.LevelEquip, row.EquipSlotCategory.RowId,
                                  primary, supported, row.ClassJobCategory.RowId, row.EquipRestriction,
                                  row.GrandCompany.RowId, row.IsUnique, gathering, perception, gatheringHq, perceptionHq);
        }

        factsCache[itemId] = facts;
        return facts;
    }

    private bool JobAllowed(uint category, int job)
    {
        if (jobCache.TryGetValue((category, job), out var cached)) return cached;

        var allowed = Svc.Data.GetExcelSheet<ClassJobCategory>().GetRowOrDefault(category) is { } row &&
                      CategoryHasJob(row, job);
        jobCache[(category, job)] = allowed;
        return allowed;
    }

    /// <summary><c>ClassJobCategory</c> 的布林欄依 <c>ClassJob</c> 列號排列；表外的職業一律當不能裝備。</summary>
    private static bool CategoryHasJob(ClassJobCategory c, int job) => job switch
    {
        1 => c.GLA, 2 => c.PGL, 3 => c.MRD, 4 => c.LNC, 5 => c.ARC, 6 => c.CNJ, 7 => c.THM,
        8 => c.CRP, 9 => c.BSM, 10 => c.ARM, 11 => c.GSM, 12 => c.LTW, 13 => c.WVR, 14 => c.ALC, 15 => c.CUL,
        16 => c.MIN, 17 => c.BTN, 18 => c.FSH,
        19 => c.PLD, 20 => c.MNK, 21 => c.WAR, 22 => c.DRG, 23 => c.BRD, 24 => c.WHM, 25 => c.BLM,
        26 => c.ACN, 27 => c.SMN, 28 => c.SCH, 29 => c.ROG, 30 => c.NIN, 31 => c.MCH, 32 => c.DRK,
        33 => c.AST, 34 => c.SAM, 35 => c.RDM, 36 => c.BLU, 37 => c.GNB, 38 => c.DNC, 39 => c.RPR,
        40 => c.SGE, 41 => c.VPR, 42 => c.PCT,
        _ => false,
    };

    // ──────────────────────────── 顯示用文字 ────────────────────────────

    private static string SlotName(int slot) => slot switch
    {
        0 => "主手", 1 => "副手", 2 => "頭部", 3 => "身體", 4 => "手部", 6 => "腿部", 7 => "腳部",
        8 => "耳飾", 9 => "項鍊", 10 => "手鐲", 11 => "戒指一", 12 => "戒指二",
        _ => $"#{slot}",
    };

    private static string SourceName(GearSource source) => source switch
    {
        GearSource.Equipped => "僱員身上",
        GearSource.Bag => "背包",
        GearSource.Armory => "兵裝庫",
        GearSource.RetainerBag => "僱員背包",
        _ => "？",
    };

    private static string Name(Candidate c) => ItemNames.Get(c.Facts.ItemId, c.Hq);

    private static string Brief(Candidate c) => $"{Name(c)}（{c.ItemLevel}）";

    private static string GatherText(Candidate c) =>
        $"獲得力 {c.Facts.Gathering + (c.Hq ? c.Facts.GatheringHqBonus : 0)}／鑑別力 {c.Facts.Perception + (c.Hq ? c.Facts.PerceptionHqBonus : 0)}";

    private void BuildRowViews(Plan p)
    {
        rowViews.Clear();
        var gatherer = IsGathererJob(p.Rows.Count > 0 ? JobOfPlan() : 0);
        foreach (var row in p.Rows)
        {
            var view = new RowView { Slot = SlotName(row.Slot), Kind = row.State };
            view.Current = row.Current is { } cur ? Brief(cur) : row.State == RowState.Unknown ? "？" : "（空）";
            view.Pick = row.State is RowState.Upgrade or RowState.Blocked && row.Pick is { } pick
                ? $"{Brief(pick)}・{SourceName(pick.Source)}"
                : "—";
            view.Diff = row.State == RowState.Upgrade && row.Pick is { } up
                ? $"+{up.ItemLevel - (row.Current?.ItemLevel ?? 0)}"
                : string.Empty;

            view.State = row.State switch
            {
                RowState.Upgrade => "可換",
                RowState.AlreadyBest => "已是最高",
                RowState.Blocked => "不納入",
                RowState.NotApplicable => row.Reason.Length > 0 ? row.Reason : "—",
                _ => "判不出",
            };
            view.Faint = row.State is RowState.Unknown or RowState.NotApplicable;

            if (row.RetainerBagBetter != null) view.State += "／僱員背包有更好的";
            else if (row.RetainerBagUnknown && row.State != RowState.NotApplicable) view.State += "／僱員背包未讀到";
            if (row.BetterExcluded != null) view.State += "＊";

            view.Tooltip = BuildRowTooltip(row, gatherer);
            rowViews.Add(view);
        }
    }

    private int JobOfPlan() => TryGetRetainer(planRetainerId, out var r) ? r.ClassJob : 0;

    private static string BuildRowTooltip(SlotRow row, bool gatherer)
    {
        var sb = new StringBuilder();
        if (row.Current is { } cur)
        {
            sb.Append("目前：").Append(Brief(cur));
            if (gatherer) sb.Append("　").Append(GatherText(cur));
            sb.AppendLine();
        }

        if (row.Pick is { } pick && row.State is RowState.Upgrade or RowState.Blocked)
        {
            sb.Append("建議：").Append(Brief(pick)).Append("（在").Append(SourceName(pick.Source)).Append('）');
            if (gatherer) sb.Append("　").Append(GatherText(pick));
            sb.AppendLine();
            if (pick.Gearset.Length > 0) sb.Append("　在套裝「").Append(pick.Gearset).AppendLine("」使用中（設定裡勾了納入）");
        }

        if (row.Reason.Length > 0) sb.Append("說明：").AppendLine(row.Reason);

        if (row.BetterExcluded is { } ex)
        {
            sb.Append("＊另有更高品級但不納入：").Append(Brief(ex)).Append("（在").Append(SourceName(ex.Source)).Append("）—")
              .AppendLine(Describe(row.BetterExcludedWhy));
            if (row.BetterExcludedWhy == Exclusion.InGearset && ex.Gearset.Length > 0)
                sb.Append("　在套裝「").Append(ex.Gearset).AppendLine("」使用中");
        }

        if (row.RetainerBagBetter is { } rb)
            sb.Append("僱員背包裡有更好的：").Append(Brief(rb)).AppendLine("（不會自動拿出，請自己從僱員背包取出後重新掃描）");
        else if (row.RetainerBagUnknown)
            sb.AppendLine("僱員背包沒有載入，不知道裡面有沒有更好的。");

        return sb.ToString().TrimEnd();
    }

    private static string Signature(Plan p)
    {
        var sb = new StringBuilder();
        foreach (var r in p.Rows)
        {
            sb.Append(r.Slot).Append(':').Append((int)r.State).Append(':');
            if (r.Current is { } c) sb.Append(c.Facts.ItemId).Append(c.Hq ? 'H' : 'N');
            sb.Append('>');
            if (r.Pick is { } k) sb.Append(k.Facts.ItemId).Append(k.Hq ? 'H' : 'N').Append('@').Append(k.Container).Append('#').Append(k.Index);
            sb.Append(';');
        }

        return sb.ToString();
    }

    private static string DescribePlanForLog(Plan p)
    {
        var parts = new List<string>();
        foreach (var r in p.Rows)
        {
            if (r.State != RowState.Upgrade || r.Pick is not { } pick) continue;
            var from = r.Current is { } cur ? $"{cur.Facts.ItemId}{(cur.Hq ? "HQ" : "")}({cur.ItemLevel})" : "空";
            parts.Add($"{SlotName(r.Slot)} {from}→{pick.Facts.ItemId}{(pick.Hq ? "HQ" : "")}({pick.ItemLevel}) 來自 {(InventoryType)pick.Container}#{pick.Index}");
        }

        var unknown = 0;
        foreach (var r in p.Rows) if (r.State == RowState.Unknown) unknown++;
        return $"可換 {p.UpgradeCount} 件{(parts.Count > 0 ? "：" + string.Join("、", parts) : string.Empty)}；判不出 {unknown} 格；平均品級 {p.AverageBefore:0.#}→{p.AverageAfter:0.#}";
    }

    // ──────────────────────────── 套用 ────────────────────────────

    private void StartApply()
    {
        if (queue.IsBusy) return;
        lastRunSummary = string.Empty;

        if (!TryBuildPlan(out var fresh, out var retainerId, out _, out var reason))
        {
            Svc.Chat.PrintError($"[TC Toolbox] 僱員換裝未開始：{reason}。");
            Svc.Log.Information($"{LogPrefix} 未開始：{reason}");
            return;
        }

        if (Signature(fresh) != requestedSignature || retainerId != planRetainerId)
        {
            rescanRequested = true;
            Svc.Chat.PrintError("[TC Toolbox] 僱員換裝未開始：清單已變更，請再確認一次。");
            Svc.Log.Information($"{LogPrefix} 未開始：按下時的清單與重新掃描的不同。");
            return;
        }

        if (!RetainerGear.CheckPresence(retainerId, out var absent, out var diagnostic))
        {
            Svc.Chat.PrintError($"[TC Toolbox] 僱員換裝未開始：{absent}。");
            Svc.Log.Information($"{LogPrefix} 未開始：{absent}。{diagnostic}");
            return;
        }

        emptyBagSlots = RetainerGear.CountEmptyBagSlots();
        var block = ComputeApplyBlock(fresh, retainerId);
        if (block.Length > 0)
        {
            Svc.Chat.PrintError($"[TC Toolbox] 僱員換裝未開始：{block}。");
            Svc.Log.Information($"{LogPrefix} 未開始：{block}");
            return;
        }

        runRows.Clear();
        baselineCounts.Clear();
        runDone = 0;
        runRetainerId = retainerId;
        activeRow = null;

        var bySlot = new SlotRow?[SlotCount];
        foreach (var r in fresh.Rows) bySlot[r.Slot] = r;
        foreach (var slot in ApplyOrder)
        {
            if (bySlot[slot] is not { State: RowState.Upgrade, Pick: { } pick } row) continue;

            var run = new RunRow
            {
                Slot = slot,
                SlotLabel = SlotName(slot),
                NewId = pick.Facts.ItemId,
                NewHq = pick.Hq,
                NewName = Name(pick),
                NewType = (InventoryType)pick.Container,
                NewIndex = pick.Index,
                FromArmory = pick.Source == GearSource.Armory,
            };
            if (row.Current is { } cur)
            {
                run.HasOld = true;
                run.OldId = cur.Facts.ItemId;
                run.OldHq = cur.Hq;
                run.OldName = Name(cur);
            }

            runRows.Add(run);
        }

        foreach (var r in runRows)
        {
            Baseline(r.NewId, r.NewHq);
            if (r.HasOld) Baseline(r.OldId, r.OldHq);
        }

        Svc.Log.Information($"{LogPrefix} 開始套用 {runRows.Count} 件：{DescribePlanForLog(fresh)}");
        Svc.Chat.Print($"[TC Toolbox] 僱員換裝開始：共 {runRows.Count} 件，每件都等伺服器確認。");

        foreach (var r in runRows) EnqueueRow(r);

        queue.EnqueueDelay(FinalReadbackDelayMs, "等待伺服器最後確認");
        queue.Enqueue("最後讀回", FinalReadback, 5_000);
    }

    private void Baseline(uint id, bool hq)
    {
        if (baselineCounts.ContainsKey((id, hq))) return;
        baselineCounts[(id, hq)] = CountPlayerSide(id, hq);
    }

    private static int CountPlayerSide(uint id, bool hq)
    {
        var bags = RetainerGear.Count(RetainerGear.PlayerBags, id, hq);
        var armory = RetainerGear.Count(RetainerGear.ArmoryForRetainer, id, hq);
        return bags < 0 || armory < 0 ? -1 : bags + armory;
    }

    private void EnqueueRow(RunRow row)
    {
        if (row.FromArmory)
        {
            queue.Enqueue($"{row.SlotLabel}：把「{row.NewName}」從兵裝庫搬到背包", () => StepArmoryToBag(row));
            EnqueueConfirm(row, $"「{row.NewName}」已在背包", () => SlotHolds(row.NewType, row.NewIndex, row.NewId, row.NewHq));
            queue.EnqueueDelay(MoveIntervalMs, "間隔");
        }

        if (IsWeaponSlot(row.Slot))
        {
            queue.Enqueue($"{row.SlotLabel}：換上「{row.NewName}」", () => StepSwapWeapon(row));
            EnqueueConfirm(row, $"「{row.NewName}」已在僱員{row.SlotLabel}", () =>
            {
                var placed = SlotHolds(InventoryType.RetainerEquippedItems, row.Slot, row.NewId, row.NewHq);
                if (placed != true || !row.HasOld) return placed;
                return SlotHolds(row.OldType, row.OldIndex, row.OldId, row.OldHq);
            });
        }
        else
        {
            if (row.HasOld)
            {
                queue.Enqueue($"{row.SlotLabel}：卸下「{row.OldName}」", () => StepUnequip(row));
                EnqueueConfirm(row, $"「{row.OldName}」已卸到背包", () =>
                {
                    var emptied = SlotHolds(InventoryType.RetainerEquippedItems, row.Slot, 0, false);
                    if (emptied != true) return emptied;
                    return SlotHolds(row.OldType, row.OldIndex, row.OldId, row.OldHq);
                });
                queue.EnqueueDelay(MoveIntervalMs, "間隔");
            }

            queue.Enqueue($"{row.SlotLabel}：穿上「{row.NewName}」", () => StepEquip(row));
            EnqueueConfirm(row, $"「{row.NewName}」已在僱員{row.SlotLabel}",
                           () => SlotHolds(InventoryType.RetainerEquippedItems, row.Slot, row.NewId, row.NewHq));
        }

        queue.Enqueue($"{row.SlotLabel}：完成", () =>
        {
            runDone++;
            activeRow = null;
            return true;
        });
        queue.EnqueueDelay(MoveIntervalMs, "間隔");
    }

    /// <summary>那一格是不是這件（itemId 0＝問是不是空格）；容器沒載入回 null。</summary>
    private static bool? SlotHolds(InventoryType type, int slot, uint itemId, bool hq)
    {
        if (!RetainerGear.TryReadSlot(type, slot, out var id, out var isHq)) return null;
        return itemId == 0 ? id == 0 : id == itemId && isHq == hq;
    }

    /// <summary>
    /// 等預期狀態連續 <see cref="StableMs"/> 不變，上限 <see cref="ConfirmLimitMs"/>；途中出現確認框或視窗關掉就停。
    /// </summary>
    private void EnqueueConfirm(RunRow row, string what, Func<bool?> probe)
    {
        DateTime? start = null;
        DateTime? stableSince = null;
        var seen = false;
        var lost = false;

        queue.Enqueue($"確認：{what}", () =>
        {
            var now = DateTime.UtcNow;
            start ??= now;

            if (RetainerGear.TryGetOpenConfirm(out var confirm))
                return Fail(row, $"確認「{what}」時", $"出現確認框（{confirm}），不會去按它");
            if (!UiHelper.IsAddonReady(RetainerGear.CharacterAddon))
                return Fail(row, $"確認「{what}」時", "僱員裝備視窗已關閉");

            if (probe() == true)
            {
                seen = true;
                stableSince ??= now;
                if ((now - stableSince.Value).TotalMilliseconds >= StableMs) return true;
            }
            else
            {
                if (seen) lost = true;
                stableSince = null;
            }

            if ((now - start.Value).TotalMilliseconds < ConfirmLimitMs) return false;
            return Fail(row, $"確認「{what}」時",
                        lost ? "伺服器把這次搬移退回了" : $"{ConfirmLimitMs / 1000} 秒內等不到伺服器確認");
        }, ConfirmLimitMs + 5_000);
    }

    private bool? StepArmoryToBag(RunRow row)
    {
        activeRow = row;
        const string what = "從兵裝庫搬到背包";
        if (!CheckRunConditions(runRetainerId, out var why)) return Fail(row, what, why);

        if (SlotHolds(row.NewType, row.NewIndex, row.NewId, row.NewHq) != true)
        {
            if (!RetainerGear.TryFind(RetainerGear.ArmoryForRetainer, row.NewId, row.NewHq, out var t, out var i))
                return Fail(row, what, $"兵裝庫裡找不到「{row.NewName}」了");
            row.NewType = t;
            row.NewIndex = i;
        }

        if (!RetainerGear.TryFindEmptyBagSlot(out var bag, out var bagSlot))
            return Fail(row, what, "背包已滿");

        if (!RetainerGear.Move(runRetainerId, row.NewType, row.NewIndex, bag, bagSlot, out var result, out var reason, out var diagnostic))
            return Fail(row, what, reason, diagnostic);

        Svc.Log.Information($"{LogPrefix} {row.SlotLabel}：「{row.NewName}」{row.NewType}#{row.NewIndex} → {bag}#{bagSlot}，回傳 {result}");
        row.NewType = bag;
        row.NewIndex = bagSlot;
        return SlotHolds(bag, bagSlot, row.NewId, row.NewHq) == true
            ? true
            : Fail(row, what, "搬完之後背包那一格不是這件");
    }

    private bool? StepUnequip(RunRow row)
    {
        activeRow = row;
        const string what = "卸下舊裝備";
        if (!CheckRunConditions(runRetainerId, out var why)) return Fail(row, what, why);

        if (SlotHolds(InventoryType.RetainerEquippedItems, row.Slot, row.OldId, row.OldHq) != true)
            return Fail(row, what, $"僱員{row.SlotLabel}已經不是「{row.OldName}」");

        if (!RetainerGear.TryFindEmptyBagSlot(out var bag, out var bagSlot))
            return Fail(row, what, "背包已滿");

        if (!RetainerGear.Move(runRetainerId, InventoryType.RetainerEquippedItems, row.Slot, bag, bagSlot, out var result, out var reason, out var diagnostic))
            return Fail(row, what, reason, diagnostic);

        Svc.Log.Information($"{LogPrefix} {row.SlotLabel}：卸下「{row.OldName}」→ {bag}#{bagSlot}，回傳 {result}");
        row.OldType = bag;
        row.OldIndex = bagSlot;
        if (SlotHolds(InventoryType.RetainerEquippedItems, row.Slot, 0, false) != true ||
            SlotHolds(bag, bagSlot, row.OldId, row.OldHq) != true)
            return Fail(row, what, "卸下之後本機狀態不符");

        return true;
    }

    private bool? StepEquip(RunRow row)
    {
        activeRow = row;
        const string what = "穿上新裝備";
        if (!CheckRunConditions(runRetainerId, out var why)) return Fail(row, what, why);
        if (!RelocateNewInBags(row)) return Fail(row, what, $"背包裡找不到「{row.NewName}」了");

        if (SlotHolds(InventoryType.RetainerEquippedItems, row.Slot, 0, false) != true)
            return Fail(row, what, $"僱員{row.SlotLabel}不是空的");

        if (!RetainerGear.Move(runRetainerId, row.NewType, row.NewIndex, InventoryType.RetainerEquippedItems, row.Slot, out var result, out var reason, out var diagnostic))
            return Fail(row, what, reason, diagnostic);

        Svc.Log.Information($"{LogPrefix} {row.SlotLabel}：穿上「{row.NewName}」{row.NewType}#{row.NewIndex} → 僱員#{row.Slot}，回傳 {result}");
        return SlotHolds(InventoryType.RetainerEquippedItems, row.Slot, row.NewId, row.NewHq) == true
            ? true
            : Fail(row, what, "穿上之後僱員那一格不是這件");
    }

    /// <summary>武器與副手不能卸下（遊戲回 10），只能從背包直接替換：舊的會回到新武器原本那一格。</summary>
    private bool? StepSwapWeapon(RunRow row)
    {
        activeRow = row;
        const string what = "替換武器";
        if (!CheckRunConditions(runRetainerId, out var why)) return Fail(row, what, why);
        if (!RelocateNewInBags(row)) return Fail(row, what, $"背包裡找不到「{row.NewName}」了");

        var expectOld = row.HasOld
            ? SlotHolds(InventoryType.RetainerEquippedItems, row.Slot, row.OldId, row.OldHq)
            : SlotHolds(InventoryType.RetainerEquippedItems, row.Slot, 0, false);
        if (expectOld != true) return Fail(row, what, $"僱員{row.SlotLabel}跟清單上的不一樣了");

        var sourceType = row.NewType;
        var sourceSlot = row.NewIndex;
        if (!RetainerGear.Move(runRetainerId, sourceType, sourceSlot, InventoryType.RetainerEquippedItems, row.Slot, out var result, out var reason, out var diagnostic))
            return Fail(row, what, reason, diagnostic);

        Svc.Log.Information($"{LogPrefix} {row.SlotLabel}：「{row.NewName}」{sourceType}#{sourceSlot} → 僱員#{row.Slot}（替換），回傳 {result}");
        row.OldType = sourceType;
        row.OldIndex = sourceSlot;

        var placed = SlotHolds(InventoryType.RetainerEquippedItems, row.Slot, row.NewId, row.NewHq) == true;
        var oldBack = !row.HasOld || SlotHolds(sourceType, sourceSlot, row.OldId, row.OldHq) == true;
        return placed && oldBack ? true : Fail(row, what, "替換之後本機狀態不符");
    }

    private static bool RelocateNewInBags(RunRow row)
    {
        if (Array.IndexOf(RetainerGear.PlayerBags, row.NewType) >= 0 &&
            SlotHolds(row.NewType, row.NewIndex, row.NewId, row.NewHq) == true)
            return true;

        if (!RetainerGear.TryFind(RetainerGear.PlayerBags, row.NewId, row.NewHq, out var t, out var i)) return false;
        row.NewType = t;
        row.NewIndex = i;
        return true;
    }

    private bool? FinalReadback()
    {
        activeRow = null;
        if (!RetainerGear.TryGetEquipContainer(out _))
            return Fail(null, "最後讀回", "僱員裝備欄讀不到");

        var problems = new List<string>();
        var delta = new Dictionary<(uint Id, bool Hq), int>();
        foreach (var r in runRows)
        {
            if (SlotHolds(InventoryType.RetainerEquippedItems, r.Slot, r.NewId, r.NewHq) != true)
                problems.Add($"僱員{r.SlotLabel}不是「{r.NewName}」");

            delta[(r.NewId, r.NewHq)] = delta.GetValueOrDefault((r.NewId, r.NewHq)) - 1;
            if (r.HasOld) delta[(r.OldId, r.OldHq)] = delta.GetValueOrDefault((r.OldId, r.OldHq)) + 1;
        }

        foreach (var ((id, hq), change) in delta)
        {
            var before = baselineCounts.GetValueOrDefault((id, hq), -1);
            var now = CountPlayerSide(id, hq);
            if (before < 0 || now < 0)
                problems.Add($"「{ItemNames.Get(id, hq)}」在你這邊的件數讀不到");
            else if (now != before + change)
                problems.Add($"「{ItemNames.Get(id, hq)}」在你這邊有 {now} 件（預期 {before + change}）");
        }

        if (problems.Count > 0)
        {
            Svc.Log.Information($"{LogPrefix} 最後讀回不符：{string.Join("；", problems)}");
            Svc.Chat.PrintError(
                $"[TC Toolbox] 僱員換裝最後讀回不符：{string.Join("；", problems)}。可能是伺服器退回了部分搬移，請打開僱員裝備確認（已完成 {runDone}/{runRows.Count} 件）。");
            EndRun($"最後讀回不符（{problems.Count} 項）。");
            return null;
        }

        Svc.Log.Information($"{LogPrefix} 完成：{runDone}/{runRows.Count} 件，最後讀回相符。");
        Svc.Chat.Print($"[TC Toolbox] 僱員換裝完成：共換上 {runDone} 件（最後讀回相符）。");
        EndRun($"完成：共換上 {runDone} 件。");
        return true;
    }

    /// <summary>整條停下：聊天欄說一次（哪件、在哪、完成幾件），Information 寫細節。回 null 給佇列。</summary>
    private bool? Fail(RunRow? row, string what, string reason, string diagnostic = "")
    {
        if (!queue.IsBusy && runRows.Count == 0) return null;

        var where = row == null ? string.Empty : DescribeWhereabouts(row);
        var subject = row == null ? what : $"{row.SlotLabel}「{row.NewName}」沒換成（{what}）";
        Svc.Log.Information(
            $"{LogPrefix} 停止：{subject}；原因：{reason}；{(row == null ? string.Empty : DescribeWhereaboutsForLog(row))}" +
            $"已完成 {runDone}/{runRows.Count} 件。{diagnostic}");
        Svc.Chat.PrintError($"[TC Toolbox] 僱員換裝已停止：{subject}：{reason}。{where}已完成 {runDone}/{runRows.Count} 件。");
        EndRun($"已停止：{subject}（{reason}）。");
        return null;
    }

    private void EndRun(string summary)
    {
        lastRunSummary = summary;
        queue.Abort();
        runRows.Clear();
        activeRow = null;
        rescanRequested = true;
    }

    private static string DescribeWhereabouts(RunRow row)
    {
        var sb = new StringBuilder();
        sb.Append('「').Append(row.NewName).Append("」目前").Append(Locate(row.NewId, row.NewHq, row.Slot)).Append('。');
        if (row.HasOld)
            sb.Append("換下的「").Append(row.OldName).Append("」目前").Append(Locate(row.OldId, row.OldHq, row.Slot)).Append('。');
        return sb.ToString();
    }

    private static string DescribeWhereaboutsForLog(RunRow row) =>
        $"新 {row.NewId}{(row.NewHq ? "HQ" : "")} 記錄位置 {row.NewType}#{row.NewIndex}；" +
        (row.HasOld ? $"舊 {row.OldId}{(row.OldHq ? "HQ" : "")} 記錄位置 {row.OldType}#{row.OldIndex}；" : string.Empty);

    private static string Locate(uint id, bool hq, int slot)
    {
        if (SlotHolds(InventoryType.RetainerEquippedItems, slot, id, hq) == true) return "在僱員身上";
        if (RetainerGear.TryFind(RetainerGear.PlayerBags, id, hq, out _, out _)) return "在你的背包裡";
        if (RetainerGear.TryFind(RetainerGear.ArmoryForRetainer, id, hq, out _, out _)) return "在你的兵裝庫裡";
        return "找不到（可能伺服器還在處理，請稍後開背包確認）";
    }

    // ──────────────────────────── 繪製 ────────────────────────────

    private static readonly Vector4 UpgradeColor = new(0.5f, 0.9f, 0.55f, 1f);
    private static readonly Vector4 WarnColor = new(1f, 0.6f, 0.35f, 1f);

    private void DrawOverlay()
    {
        var addon = UiHelper.GetAddon(RetainerGear.CharacterAddon);
        if (!UiHelper.IsReady(addon)) return;

        const float gap = 4f;
        Vector2 position;
        Vector2 pivot;
        if (Config.PanelOnRight)
        {
            position = new Vector2(addon->GetX() + addon->GetScaledWidth(true) + gap, addon->GetY());
            pivot = Vector2.Zero;
        }
        else
        {
            position = new Vector2(addon->GetX() - gap, addon->GetY());
            pivot = new Vector2(1f, 0f);
        }

        ImGui.SetNextWindowPos(position, ImGuiCond.Always, pivot);
        const ImGuiWindowFlags flags = ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoTitleBar |
                                       ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoSavedSettings |
                                       ImGuiWindowFlags.NoFocusOnAppearing;
        if (ImGui.Begin("###TCToolboxRetainerEquipBest", flags))
            DrawPanel();

        ImGui.End();
    }

    private void DrawPanel()
    {
        if (queue.IsBusy)
        {
            ImGui.TextUnformatted($"套用中：{queue.CurrentStep}（{runDone}/{runRows.Count}）");
            ImGui.SameLine();
            if (ImGui.Button("停止##retainer-equip-best"))
            {
                Svc.Log.Information($"{LogPrefix} 使用者停止：中止於「{queue.CurrentStep}」，已完成 {runDone}/{runRows.Count} 件。");
                Svc.Chat.Print($"[TC Toolbox] 僱員換裝已停止（已完成 {runDone}/{runRows.Count} 件）。");
                EndRun($"已由使用者停止（已完成 {runDone} 件）。");
            }

            return;
        }

        DrawHeader();
        if (!expanded) return;

        if (planRetainerLabel.Length > 0) ImGui.TextDisabled($"這位僱員：{planRetainerLabel}");
        DrawTable();
        DrawFooter();
    }

    private void DrawHeader()
    {
        var arrow = expanded ? "▾" : "▸";
        if (plan is { } p)
            ImGui.TextUnformatted($"最高品級建議：可換 {p.UpgradeCount} 件 {arrow}");
        else
            ImGui.TextDisabled($"最高品級建議：？（{scanBlockReason}） {arrow}");

        if (ImGui.IsItemHovered()) ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        if (ImGui.IsItemClicked()) expanded = !expanded;

        if (!presenceOk)
        {
            ImGui.SameLine();
            ImGui.TextColored(WarnColor, "無法確認僱員在場");
            if (ImGui.IsItemHovered() && presenceReason.Length > 0)
                HelpText.Tooltip($"{presenceReason}。\n確認不了僱員真的被傳喚出來時，不會做任何搬移（這是防止遊戲崩潰的閘門）。");
        }

        if (lastRunSummary.Length > 0)
        {
            ImGui.TextDisabled($"上一次：{lastRunSummary}");
        }
    }

    private void DrawTable()
    {
        const ImGuiTableFlags tableFlags = ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerV;
        using var table = ImRaii.Table("##retainer-equip-best-table", 5, tableFlags);
        if (!table) return;

        ImGui.TableSetupColumn("部位");
        ImGui.TableSetupColumn("目前", ImGuiTableColumnFlags.WidthFixed, UiScale.Px(170f));
        ImGui.TableSetupColumn("建議", ImGuiTableColumnFlags.WidthFixed, UiScale.Px(210f));
        ImGui.TableSetupColumn("差");
        ImGui.TableSetupColumn("狀態");
        ImGui.TableHeadersRow();

        foreach (var row in rowViews)
        {
            ImGui.TableNextRow();
            Cell(row.Slot, row, null);
            Cell(row.Current, row, null);
            Cell(row.Pick, row, null);
            Cell(row.Diff, row, row.Kind == RowState.Upgrade ? UpgradeColor : null);
            Cell(row.State, row, row.Kind switch
            {
                RowState.Upgrade => UpgradeColor,
                RowState.Blocked => WarnColor,
                _ => null,
            });
        }
    }

    private static void Cell(string text, RowView row, Vector4? color)
    {
        ImGui.TableNextColumn();
        if (row.Faint) ImGui.TextDisabled(text);
        else if (color is { } c) ImGui.TextColored(c, text);
        else ImGui.TextUnformatted(text);

        if (row.Tooltip.Length > 0 && ImGui.IsItemHovered()) HelpText.Tooltip(row.Tooltip);
    }

    private void DrawFooter()
    {
        if (plan is not { } p) return;

        ImGui.TextUnformatted($"平均品級（估算）{p.AverageBefore:0.#} → {p.AverageAfter:0.#}");
        if (ImGui.IsItemHovered())
            HelpText.Tooltip("12 個部位（不含靈魂水晶）的品級相加除以 12；主手是雙手武器時副手那格算主手的品級。和遊戲顯示的可能差一點。");

        ImGui.SameLine();
        var spaceText = emptyBagSlots < 0 ? $"背包空格：需要 {p.BagSlotsNeeded}／目前 ？" : $"背包空格：需要 {p.BagSlotsNeeded}／目前 {emptyBagSlots}";
        if (emptyBagSlots >= 0 && emptyBagSlots >= p.BagSlotsNeeded) ImGui.TextUnformatted(spaceText);
        else ImGui.TextColored(WarnColor, spaceText);

        var blocked = applyBlockReason.Length > 0;
        using (ImRaii.Disabled(blocked))
        {
            if (ImGui.Button("套用##retainer-equip-best"))
            {
                requestedSignature = planSignature;
                startRequested = true;
            }
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            HelpText.Tooltip(blocked
                ? $"現在不能套用：{applyBlockReason}。"
                : "照上面清單一件一件更換（防具先卸到背包再穿上，武器最後直接替換）。每件都等伺服器確認，出錯就停下並在聊天欄說明，不會自動復原。");
        }

        ImGui.SameLine();
        if (ImGui.Button("重新掃描##retainer-equip-best")) rescanRequested = true;

        if (blocked)
        {
            ImGui.SameLine();
            ImGui.TextDisabled(applyBlockReason);
        }
    }

    public override void DrawConfig()
    {
        HelpText.Fold(
            "開僱員的裝備視窗時，旁邊會出現「最高品級建議」面板；點標題展開清單，確認後按「套用」才會動。" +
            "第一版不處理：限種族／性別、限大國防聯軍、會占用其他部位的裝備，以及從僱員背包拿出。");
        ImGui.Spacing();

        var includeGearset = Config.IncludeGearsetItems;
        if (ImGui.Checkbox("套裝使用中的裝備也拿來給僱員", ref includeGearset))
        {
            Config.IncludeGearsetItems = includeGearset;
            Plugin.Instance.Config.Save();
            rescanRequested = true;
        }

        if (ImGui.IsItemHovered())
            HelpText.Tooltip("預設不拿：拿走之後那一套會缺件。勾了之後清單上會註明是哪一套在用。");

        var onRight = Config.PanelOnRight;
        if (ImGui.Checkbox("面板放在裝備視窗右側", ref onRight))
        {
            Config.PanelOnRight = onRight;
            Plugin.Instance.Config.Save();
        }
    }
}
