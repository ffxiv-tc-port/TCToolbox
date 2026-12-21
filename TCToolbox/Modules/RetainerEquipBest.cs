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
using TcUiKit;

namespace TCToolbox.Modules;

/// <summary>
/// 僱員裝備視窗旁的「最高品級建議」面板：列出背包、兵裝庫（戰鬥職僱員再加僱員背包）裡更好的裝備，按「套用」才逐件更換。
/// </summary>
/// <remarks>
/// 🔴 搬移一律走 <see cref="RetainerGear.Move"/>（同一幀重跑在場守衛、a6 寫死）；本檔不直接呼叫 MoveItemSlot。
/// 🔴 原生指標只在 <see cref="OnUpdate"/> 那一幀內使用；跨幀只存 ItemId／容器編號／格號，用前重新核對。
/// 套用與確認的節奏在 <see cref="RetainerEquipBatch"/>：單件出錯只跳過該件；套用中確認框、視窗關閉、守衛不成立整批停。
/// 套完就交還面板，最後確認在背景跑（<see cref="settling"/>）；離開僱員＝安靜放棄，只有確認做完且不符才跳聊天。
/// 不按任何框、不自動復原，聊天欄逐件說明、細節寫 Information（前綴 <see cref="LogPrefix"/>）。
/// </remarks>
public sealed unsafe partial class RetainerEquipBest : TcModule
{
    public override string InternalName => "RetainerEquipBest";
    public override string DisplayName => "僱員裝備：最高品級建議與套用";

    public override string Description =>
        "開啟僱員的裝備視窗時，旁邊多一個「最高品級建議」面板：從你的背包與兵裝庫找出這位僱員穿得上、品級更高的裝備，" +
        "逐部位列出「目前 → 建議」。按下「套用」才更換：所有部位先依序套用，套完就能換下一個僱員（這個視窗開著時會在背景再確認一次）；換下來的放進你的背包。" +
        "戰鬥職僱員自己背包裡品級更高的也會先拿到你的背包再穿上；採集職僱員的只提示、不自動拿出。品級 1 的時裝不拿；套裝要用到的件數預設保留給你，多出來的同款才拿。" +
        "傳喚鈴的僱員清單旁另有總覽，列出每位僱員能不能換裝（用上次選到那位僱員時記下的裝備估算）。" +
        "某件沒換成會逐件說明、其他部位照換；套用途中出現確認框或視窗關掉就整批停下，不會自動復原。" +
        "例外：遊戲不明原因拒絕給僱員穿脫或拿出（不是空間不足）時也整批停下，並把這批從兵裝庫拿出來、還沒穿上的放回原位。" +
        "任務搜尋器排到副本時不開始，套用中則暫停到確認結束。";

    public override ModuleCategory Category => ModuleCategory.Inventory;

    public override bool IsManualTrigger => true;

    public override bool HasConfigUI => true;

    private const string LogPrefix = "[僱員換裝]";

    /// <summary>整批（套用＋最後確認）的佇列上限；正常遠低於此，撐到＝當成逾時停下。</summary>
    private const int BatchTimeoutMs = 120_000;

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
    private RetainerEquipBatch? batch;

    /// <summary>套用完、在背景等最後確認的那一批（不佔佇列、不擋面板）；和 <see cref="batch"/> 不會同時有值。</summary>
    private RetainerEquipBatch? settling;

    private ulong runRetainerId;
    private int loggedSteps;
    private string? announcedPause;
    private string lastRunSummary = string.Empty;
    private string lastLoggedNotice = string.Empty;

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

    private int RunDone => batch?.AppliedCount ?? 0;

    private int RunTotal => batch?.Rows.Count ?? 0;

    protected override void OnEnable()
    {
        queue.OnTimeout = step => Fail($"步驟「{step}」逾時", "等待超過上限");
        queue.OnException = (step, ex) => Fail($"步驟「{step}」發生錯誤", ex.GetType().Name);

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
        batch = null;
        settling = null;
        ClearSnapshot("還沒掃描");
        factsCache.Clear();
        jobCache.Clear();
        startRequested = false;
        rescanRequested = false;
        pendingTakes.Clear();
        DisableOverview();
    }

    public override string? StopForFleetEmergency()
    {
        AbandonSettling("全艦隊急停");
        if (!queue.IsBusy) return null;

        var step = StatusText();
        Svc.Log.Information($"{LogPrefix} 全艦隊急停：中止於「{step}」，已套用 {RunDone}/{RunTotal} 件。");
        EndRun($"已由全艦隊急停停止（已套用 {RunDone}/{RunTotal} 件）。");
        return $"{DisplayName}（中止於「{step}」）";
    }

    // ──────────────────────────── 每幀 ────────────────────────────

    private void OnUpdate(IFramework _)
    {
        queue.Tick();
        TickSettling();

        if (startRequested)
        {
            startRequested = false;
            StartApply();
        }

        TickOverview();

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
        AbandonSettling("僱員裝備視窗已關閉");
        if (!queue.IsBusy) return;
        Fail("僱員裝備視窗已關閉", "視窗中途關閉，最後確認沒有做");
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

        if (!TryBuildPlan(out var fresh, out var retainerId, out var label, out var reason, out var gearsetFailure, out var captured))
        {
            ClearSnapshot(reason);
            presenceOk = RetainerGear.CheckPresence(0, out presenceReason, out _);
            return;
        }

        VerifyPendingTakes(retainerId, captured, label);

        plan = fresh;
        planRetainerId = retainerId;
        planRetainerLabel = label;
        planSignature = Signature(fresh);
        scanBlockReason = string.Empty;
        emptyBagSlots = RetainerGear.CountEmptyBagSlots();
        BuildRowViews(fresh);
        applyBlockReason = ComputeApplyBlock(fresh, retainerId);

        if (fresh.Notice.Length > 0 && fresh.Notice != lastLoggedNotice)
            Svc.Log.Information($"{LogPrefix} {fresh.Notice}（{gearsetFailure}）");
        lastLoggedNotice = fresh.Notice;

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
        if (RetainerGear.TryGetDutyPopBlock(out var dutyPop)) return dutyPop;
        if (InventoryManager.MemberFunctionPointers.MoveItemSlot == null) return "MoveItemSlot 特徵碼沒有解析出來";
        if (p.Notice.Length > 0) return p.Notice;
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

    private bool TryBuildPlan(
        out Plan result, out ulong retainerId, out string label, out string reason, out string gearsetFailure,
        out RetainerGearSnapshot captured)
    {
        result = new Plan();
        retainerId = 0;
        label = string.Empty;
        gearsetFailure = string.Empty;
        captured = new RetainerGearSnapshot();

        if (!TryGetRetainer(0, out var retainer))
        {
            reason = "讀不到目前選取的僱員";
            return false;
        }

        retainerId = retainer.RetainerId;
        label = RetainerLabel(retainer.ClassJob, retainer.Level);

        if (!TryCaptureRetainer(retainer, out captured, out reason)) return false;
        if (!TryReadPlayerSide(out var player, out reason)) return false;

        gearsetFailure = player.GearsetFailure;
        result = BuildPlan(ComposeInput(new RetainerSpec(retainer.ClassJob, retainer.Level), player, captured));
        reason = string.Empty;
        return true;
    }

    private static string RetainerLabel(int job, int level) => $"{JobNames.Get(job).Full} {level} 級";

    /// <summary>玩家這邊的候選與持有（每位僱員共用同一份，<see cref="BuildPlan"/> 不改它）。</summary>
    private sealed class PlayerSide
    {
        public List<Candidate> Player = [];
        public HashSet<uint> Held = [];
        public bool GearsetKnown;
        public string GearsetFailure = string.Empty;
    }

    private bool TryReadPlayerSide(out PlayerSide side, out string reason)
    {
        side = new PlayerSide();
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
                if (item != null && item->ItemId != 0) side.Held.Add(item->ItemId);
            }
        }

        AddCandidates(side.Player, InventoryScan.PlayerBags, GearSource.Bag);
        AddCandidates(side.Player, RetainerGear.ArmoryForRetainer, GearSource.Armory);

        side.GearsetKnown = TryReadGearsets(out var reserve, out var setNames, out side.GearsetFailure);
        if (side.GearsetKnown)
        {
            var worn = new Dictionary<(uint Id, bool Hq), int>();
            if (RetainerGear.TryGetContainer(InventoryType.EquippedItems, out var equipped))
            {
                for (var i = 0; i < equipped->Size; i++)
                {
                    var item = equipped->GetInventorySlot(i);
                    if (item == null || item->ItemId == 0) continue;
                    var key = (item->ItemId, RetainerGear.IsHq(item));
                    worn[key] = worn.GetValueOrDefault(key) + 1;
                }
            }

            side.Player = MarkGearsetReserved(side.Player, reserve, worn, setNames);
        }

        reason = string.Empty;
        return true;
    }

    /// <summary>把目前僱員容器的內容抄成快照（裝備欄要已載入）；容器屬於哪位僱員由呼叫端負責判。</summary>
    private bool TryCaptureRetainer(in RetainerManager.Retainer retainer, out RetainerGearSnapshot snap, out string reason)
    {
        snap = new RetainerGearSnapshot { RetainerId = retainer.RetainerId, Job = retainer.ClassJob, CapturedUtc = DateTime.UtcNow };
        var held = new HashSet<uint>();
        if (!RetainerGear.TryGetEquipContainer(out var equip))
        {
            reason = "僱員裝備欄尚未載入";
            return false;
        }

        foreach (var slot in DisplayOrder)
        {
            var item = equip->GetInventorySlot(slot);
            if (item == null || item->ItemId == 0) continue;
            snap.Equipped.Add(new RetainerGearSnapshotItem
            {
                Container = (int)InventoryType.RetainerEquippedItems, Slot = slot, Id = item->ItemId, Hq = RetainerGear.IsHq(item),
            });
            held.Add(item->ItemId);
        }

        snap.BagKnown = AllLoaded(InventoryScan.RetainerPages);
        if (snap.BagKnown)
        {
            foreach (var page in InventoryScan.RetainerPages)
            {
                if (!RetainerGear.TryGetContainer(page, out var container)) continue;
                for (var i = 0; i < container->Size; i++)
                {
                    var item = container->GetInventorySlot(i);
                    if (item == null || item->ItemId == 0) continue;
                    held.Add(item->ItemId);
                    if (GetFacts(item->ItemId) is not { PrimarySlot: >= 0 }) continue;
                    snap.Bag.Add(new RetainerGearSnapshotItem
                    {
                        Container = (int)page, Slot = i, Id = item->ItemId, Hq = RetainerGear.IsHq(item),
                    });
                }
            }
        }

        snap.MarketKnown = RetainerGear.TryGetContainer(InventoryType.RetainerMarket, out _);
        if (snap.MarketKnown) AddHeldIds([InventoryType.RetainerMarket], held);
        snap.Held = [.. held];

        reason = string.Empty;
        return true;
    }

    private static bool AllLoaded(InventoryType[] types)
    {
        foreach (var t in types)
            if (!RetainerGear.TryGetContainer(t, out _)) return false;
        return true;
    }

    private PlanInput ComposeInput(RetainerSpec spec, PlayerSide player, RetainerGearSnapshot snap)
    {
        var input = new PlanInput
        {
            Retainer = spec,
            IncludeGearset = Config.IncludeGearsetItems,
            Player = player.Player,
            PlayerHeld = player.Held,
            GearsetKnown = player.GearsetKnown,
        };
        var job = spec.Job;
        input.JobAllowed = category => JobAllowed(category, job);

        foreach (var e in snap.Equipped)
        {
            if (e.Slot is < 0 or >= SlotCount) continue;
            if (GetFacts(e.Id) is { } facts)
                input.Equipped[e.Slot] = new Candidate(facts, e.Hq, GearSource.Equipped, e.Container, e.Slot, string.Empty);
            else
                input.EquippedUnknown[e.Slot] = true;
        }

        input.RetainerBagKnown = snap.BagKnown;
        if (snap.BagKnown)
        {
            input.RetainerBag.EnsureCapacity(snap.Bag.Count);
            foreach (var e in snap.Bag)
            {
                if (GetFacts(e.Id) is not { PrimarySlot: >= 0 } facts) continue;
                input.RetainerBag.Add(new Candidate(facts, e.Hq, GearSource.RetainerBag, e.Container, e.Slot, string.Empty));
            }
        }

        input.RetainerUniqueHeld = snap.BagKnown && snap.MarketKnown ? [.. snap.Held] : null;
        return input;
    }

    private void AddCandidates(List<Candidate> into, InventoryType[] types, GearSource source)
    {
        foreach (var type in types)
        {
            if (!RetainerGear.TryGetContainer(type, out var container)) continue;

            for (var i = 0; i < container->Size; i++)
            {
                var item = container->GetInventorySlot(i);
                if (item == null || item->ItemId == 0) continue;
                if (GetFacts(item->ItemId) is not { PrimarySlot: >= 0 } facts) continue;

                into.Add(new Candidate(facts, RetainerGear.IsHq(item), source, (int)type, i, string.Empty));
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

    /// <summary>讀套裝：每款（ItemId, HQ）要保留的件數與第一個用到它的套裝名；模組讀不到回 false（不列可換）。</summary>
    /// <remarks>
    /// 只在建清單時當幀讀、不存指標。刻意不濾掉沒建立的套裝欄位（同 MoveGearsNotInSet）：錯的方向只會多保留幾件。
    /// 靈魂水晶格不算。
    /// </remarks>
    private static bool TryReadGearsets(
        out Dictionary<(uint Id, bool Hq), int> reserve, out Dictionary<(uint Id, bool Hq), string> names, out string failure)
    {
        names = [];
        reserve = [];
        failure = string.Empty;

        var module = RaptureGearsetModule.Instance();
        if (module == null)
        {
            failure = "RaptureGearsetModule 為空";
            return false;
        }

        var sets = new List<IReadOnlyList<uint>>();
        var entries = module->Entries;
        for (var i = 0; i < entries.Length; i++)
        {
            ref var entry = ref entries[i];
            var items = entry.Items;
            var ids = new List<uint>(items.Length);
            string? name = null;
            for (var j = 0; j < items.Length; j++)
            {
                if (j == (int)RaptureGearsetModule.GearsetItemIndex.SoulStone) continue;
                var raw = items[j].ItemId;
                if (raw == 0) continue;

                ids.Add(raw);
                name ??= entry.NameString is { Length: > 0 } n ? n : $"#{i + 1}";
                names.TryAdd(DecodeGearsetItem(raw), name);
            }

            if (ids.Count > 0) sets.Add(ids);
        }

        reserve = GearsetReserve(sets);
        return true;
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
            if (pick.Source == GearSource.RetainerBag) sb.AppendLine("　會先從僱員背包拿到你的背包再穿上");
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
            sb.Append("僱員背包裡有更好的：").Append(Brief(rb))
              .AppendLine(gatherer ? "（採集職僱員不自動拿出，請自己從僱員背包取出後重新掃描）" : "（這一格判不出，不會自動拿出）");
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
        var bag = p.RetainerBagUsed ? "納入" : p.Rows.Exists(r => r.RetainerBagUnknown) ? "未讀到" : "只提示";
        return $"可換 {p.UpgradeCount} 件{(parts.Count > 0 ? "：" + string.Join("、", parts) : string.Empty)}；判不出 {unknown} 格；僱員背包 {bag}；平均品級 {p.AverageBefore:0.#}→{p.AverageAfter:0.#}";
    }

    // ──────────────────────────── 套用 ────────────────────────────

    private void StartApply()
    {
        if (queue.IsBusy) return;
        lastRunSummary = string.Empty;

        if (!TryBuildPlan(out var fresh, out var retainerId, out _, out var reason, out _, out _))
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

        // 上一批的讀回會把這一批的搬移算成件數不符，只能放棄。
        AbandonSettling("開始了新的一批");
        runRetainerId = retainerId;
        loggedSteps = 0;
        announcedPause = null;

        var rows = new List<RetainerEquipBatch.Row>();
        var bySlot = new SlotRow?[SlotCount];
        foreach (var r in fresh.Rows) bySlot[r.Slot] = r;
        foreach (var slot in ApplyOrder)
        {
            if (bySlot[slot] is not { State: RowState.Upgrade, Pick: { } pick } row) continue;

            var run = new RetainerEquipBatch.Row
            {
                Slot = slot,
                Label = SlotName(slot),
                IsWeapon = IsWeaponSlot(slot),
                New = new RetainerEquipBatch.ItemKey(pick.Facts.ItemId, pick.Hq),
                NewName = Name(pick),
                NewAt = new RetainerEquipBatch.Loc(pick.Container, pick.Index),
                FromArmory = pick.Source == GearSource.Armory,
                FromRetainerBag = pick.Source == GearSource.RetainerBag,
            };
            if (row.Current is { } cur)
            {
                run.HasOld = true;
                run.Old = new RetainerEquipBatch.ItemKey(cur.Facts.ItemId, cur.Hq);
                run.OldName = Name(cur);
            }

            rows.Add(run);
        }

        batch = new RetainerEquipBatch(new GameWorld(retainerId), rows);

        Svc.Log.Information($"{LogPrefix} 開始套用 {rows.Count} 件：{DescribePlanForLog(fresh)}");
        Svc.Chat.Print($"[TC Toolbox] 僱員換裝開始：共 {rows.Count} 件，約 {EstimateApplySeconds(rows)} 秒套用完；" +
                       "套完就能換下一個僱員，最後確認在背景進行（這個僱員視窗開著時才做）。");

        queue.Enqueue("套用", TickBatch, BatchTimeoutMs);
    }

    private static int EstimateApplySeconds(List<RetainerEquipBatch.Row> rows)
    {
        var steps = 0;
        foreach (var r in rows) steps += (r.FromArmory || r.FromRetainerBag ? 1 : 0) + (!r.IsWeapon && r.HasOld ? 2 : 1);
        return Math.Max(1, (int)Math.Ceiling(steps * (RetainerEquipBatch.StepIntervalMs + 50) / 1000.0));
    }

    private string StatusText() => batch?.Describe(DateTime.UtcNow) ?? queue.CurrentStep ?? string.Empty;

    private bool? TickBatch()
    {
        if (batch is not { } b) return null;

        var phase = b.Tick(DateTime.UtcNow);
        LogNewSteps(b);
        AnnouncePause(b);

        switch (phase)
        {
            case RetainerEquipBatch.Phase.Done:
                EndRun(Finish(b, failuresReported: false));
                return queue.Finish();
            case RetainerEquipBatch.Phase.Stopped:
                return Fail(b.StopRow, b.StopWhat, b.StopReason, b.StopDiagnostic);
            case RetainerEquipBatch.Phase.Settle:
                HandBack(b);
                return queue.Finish();
            default:
                return false;
        }
    }

    /// <summary>暫停開始時聊天欄說一次、Information 記開始與繼續。</summary>
    private void AnnouncePause(RetainerEquipBatch b)
    {
        if (b.PausedReason == announcedPause) return;
        if (b.PausedReason is { } reason)
        {
            Svc.Log.Information($"{LogPrefix} 暫停：{reason}；已套用 {b.AppliedCount}/{b.Rows.Count} 件。");
            Svc.Chat.PrintError($"[TC Toolbox] 僱員換裝暫停：{reason}。結束後會自動繼續；離開這位僱員就停止。");
        }
        else
        {
            Svc.Log.Information($"{LogPrefix} 繼續套用（暫停原因已消失：{announcedPause}）。");
        }

        announcedPause = b.PausedReason;
    }

    /// <summary>被拒後放回兵裝庫的結果：Information 記全部，聊天欄說一次（沒放回的逐件說在哪）。</summary>
    private void ReportRestore(RetainerEquipBatch b)
    {
        if (b.RestoreTargets.Count == 0) return;

        var back = new List<string>();
        var left = new List<string>();
        foreach (var r in b.RestoreTargets)
        {
            var why = "放回途中停止";
            var returned = false;
            foreach (var res in b.Restores)
            {
                if (res.Row != r) continue;
                returned = res.Returned;
                why = res.Why;
            }

            if (returned) back.Add($"「{r.NewName}」");
            else left.Add($"「{r.NewName}」目前{Locate(r.New, r.Slot)}（{why}）");
        }

        Svc.Log.Information($"{LogPrefix} 放回兵裝庫：要放回 {b.RestoreTargets.Count} 件；已放回 {back.Count} 件" +
                            $"{(back.Count > 0 ? "：" + string.Join("、", back) : string.Empty)}；沒放回 {left.Count} 件" +
                            $"{(left.Count > 0 ? "：" + string.Join("、", left) : string.Empty)}。");
        if (left.Count == 0)
            Svc.Chat.Print($"[TC Toolbox] 僱員換裝：這批從兵裝庫拿出來的 {back.Count} 件已放回兵裝庫原位。");
        else
            Svc.Chat.PrintError($"[TC Toolbox] 僱員換裝：以下從兵裝庫拿出來的裝備沒放回兵裝庫：{string.Join("、", left)}。");
    }

    /// <summary>套用完：面板交還使用者，最後確認改在背景跑；已確定沒換成的這時就說，不等確認。</summary>
    private void HandBack(RetainerEquipBatch b)
    {
        batch = null;
        settling = b;
        rescanRequested = true;
        lastRunSummary = string.Empty;

        var failed = new List<RetainerEquipBatch.Row>();
        foreach (var r in b.Rows)
            if (r.Status == RetainerEquipBatch.RowStatus.Failed) failed.Add(r);

        var now = DateTime.UtcNow;
        RememberTakes(b, runRetainerId);
        Svc.Log.Information($"{LogPrefix} 套用完：換上 {b.AppliedCount}/{b.Rows.Count} 件、沒換成 {failed.Count} 件；" +
                            $"最後確認改在背景等（約 {b.SettleSecondsLeft(now)} 秒，離開這位僱員就放棄）。");
        if (failed.Count == 0) return;

        Svc.Chat.PrintError($"[TC Toolbox] 僱員換裝：換上 {b.AppliedCount}/{b.Rows.Count} 件，以下 {failed.Count} 件沒換成：");
        foreach (var r in failed)
            Svc.Chat.PrintError($"[TC Toolbox] ・{r.Label}「{r.NewName}」沒換成（{r.FailStep}）：{r.FailReason}。{DescribeWhereabouts(r)}");
    }

    private void TickSettling()
    {
        if (settling is not { } s) return;

        var now = DateTime.UtcNow;
        switch (s.Tick(now))
        {
            case RetainerEquipBatch.Phase.Done:
                settling = null;
                lastRunSummary = Finish(s, failuresReported: true);
                rescanRequested = true;
                break;
            case RetainerEquipBatch.Phase.Abandoned:
                settling = null;
                LogAbandoned(s);
                break;
            case RetainerEquipBatch.Phase.Settle:
                break;
            default:
                settling = null;
                Svc.Log.Information($"{LogPrefix} 背景確認意外停在 {s.Current}：{s.StopReason}");
                break;
        }
    }

    /// <summary>不跳聊天：使用者自己離開，換裝本身已套用；只有確認做完且不符才值得打擾他。</summary>
    private void AbandonSettling(string reason)
    {
        if (settling is not { } s) return;
        settling = null;
        s.Abandon(reason, DateTime.UtcNow);
        LogAbandoned(s);
    }

    private void LogAbandoned(RetainerEquipBatch s)
    {
        Svc.Log.Information($"{LogPrefix} 最後確認未完成：{s.StopReason}（已套用 {s.AppliedCount} 件）。{DescribeTimings(s)}");
        lastRunSummary = $"已套用 {s.AppliedCount} 件，沒等到最後確認（{s.StopReason}）。";
        rescanRequested = true;
    }

    private void LogNewSteps(RetainerEquipBatch b)
    {
        for (; loggedSteps < b.Steps.Count; loggedSteps++)
        {
            var s = b.Steps[loggedSteps];
            var local = s.LocalMs >= 0 ? $"本機 {s.LocalMs} ms" : "本機沒有出現";
            var code = s.Code >= 0 ? $"回傳 {s.Code}，{local}" : "沒有搬移";
            Svc.Log.Information(
                $"{LogPrefix} {s.Row.Label}：{RetainerEquipBatch.StepName(s.Kind)}「{(s.Kind == RetainerEquipBatch.StepKind.Unequip ? s.Row.OldName : s.Row.NewName)}」" +
                $"{Where(s.From)} → {Where(s.To)}，{code}");
        }
    }

    private static string Where(RetainerEquipBatch.Loc at) =>
        at == RetainerEquipBatch.Loc.None ? "?" : $"{(InventoryType)at.Container}#{at.Slot}";

    /// <summary>整批結束：沒換成或被退回的逐件在聊天欄說明，Information 記總耗時、每步本機延遲、最後確認結果；回傳面板摘要。</summary>
    /// <param name="failuresReported">套用時就沒換成的已在 <see cref="HandBack"/> 說過，這裡不重講。</param>
    private string Finish(RetainerEquipBatch b, bool failuresReported)
    {
        var problems = new List<string>();
        foreach (var r in b.Rows)
        {
            if (r.Status is RetainerEquipBatch.RowStatus.Applied) continue;
            if (failuresReported && r.Status is RetainerEquipBatch.RowStatus.Failed) continue;
            problems.Add($"{r.Label}「{r.NewName}」沒換成（{r.FailStep}）：{r.FailReason}。{DescribeWhereabouts(r)}");
        }

        foreach (var p in b.ReadbackProblems) problems.Add($"{p}。");
        ResolveTakes(b, runRetainerId);

        var done = b.AppliedCount;
        var total = b.Rows.Count;
        Svc.Log.Information($"{LogPrefix} 結束：{DescribeTimings(b)}；換上 {done}/{total} 件；" +
                            (problems.Count == 0 ? "最後確認相符。" : $"最後確認不符 {problems.Count} 項：{string.Join("；", problems)}"));

        var seconds = Seconds(b.StartedAt, b.FinishedAt);
        if (problems.Count == 0)
        {
            Svc.Chat.Print($"[TC Toolbox] 僱員換裝完成：共換上 {done} 件（最後確認相符，用時 {seconds:0} 秒）。");
            return $"完成：共換上 {done} 件。";
        }

        Svc.Chat.PrintError($"[TC Toolbox] 僱員換裝結束：換上 {done}/{total} 件，以下 {problems.Count} 項請打開僱員裝備確認：");
        foreach (var p in problems) Svc.Chat.PrintError($"[TC Toolbox] ・{p}");
        return $"換上 {done}/{total} 件，{problems.Count} 項不符（見聊天欄）。";
    }

    private static double Seconds(DateTime? from, DateTime? to) =>
        from is { } a && to is { } c ? (c - a).TotalSeconds : 0;

    private static string DescribeTimings(RetainerEquipBatch b)
    {
        var sb = new StringBuilder();
        sb.Append($"總耗時 {Seconds(b.StartedAt, b.FinishedAt):0.0} 秒（套用 {Seconds(b.StartedAt, b.ApplyEndedAt):0.0} 秒、" +
                  $"最後確認 {Seconds(b.ApplyEndedAt, b.FinishedAt):0.0} 秒{(b.SettledUnstable ? "，狀態一直在變、撐到上限才讀回" : string.Empty)}）");
        sb.Append("；每步本機延遲：");
        for (var i = 0; i < b.Steps.Count; i++)
        {
            var s = b.Steps[i];
            if (i > 0) sb.Append('、');
            sb.Append(s.Row.Label).Append(RetainerEquipBatch.StepName(s.Kind)).Append(' ')
              .Append(s.LocalMs >= 0 ? $"{s.LocalMs}ms" : "沒出現");
        }

        return sb.ToString();
    }

    /// <summary>那一格是不是這件（itemId 0＝問是不是空格）；容器沒載入回 null。</summary>
    private static bool? SlotHolds(InventoryType type, int slot, uint itemId, bool hq)
    {
        if (!RetainerGear.TryReadSlot(type, slot, out var id, out var isHq)) return null;
        return itemId == 0 ? id == 0 : id == itemId && isHq == hq;
    }

    /// <summary>整批停下：聊天欄說一次（哪件、在哪、套用了幾件），Information 寫細節。回 null 給佇列。</summary>
    private bool? Fail(string what, string reason) => Fail(null, what, reason, string.Empty);

    private bool? Fail(RetainerEquipBatch.Row? row, string what, string reason, string diagnostic)
    {
        if (!queue.IsBusy && batch == null) return null;

        var where = row == null ? string.Empty : DescribeWhereabouts(row);
        var subject = row == null ? what : $"{row.Label}「{row.NewName}」沒換成（{what}）";
        var progress = $"已套用 {RunDone}/{RunTotal} 件（還沒經過最後確認）";
        Svc.Log.Information(
            $"{LogPrefix} 停止：{subject}；原因：{reason}；{(row == null ? string.Empty : DescribeWhereaboutsForLog(row))}" +
            $"{progress}。{(batch != null ? DescribeTimings(batch) + "。" : string.Empty)}{diagnostic}");
        Svc.Chat.PrintError($"[TC Toolbox] 僱員換裝已停止：{subject}：{reason}。{where}{progress}。");

        if (batch != null)
        {
            foreach (var r in batch.Rows)
            {
                if (r == row || r.Status is not RetainerEquipBatch.RowStatus.Failed) continue;
                Svc.Chat.PrintError($"[TC Toolbox] ・{r.Label}「{r.NewName}」沒換成（{r.FailStep}）：{r.FailReason}。{DescribeWhereabouts(r)}");
            }

            ReportRestore(batch);
        }

        EndRun($"已停止：{subject}（{reason}）。");
        return null;
    }

    private void EndRun(string summary)
    {
        if (batch is { Current: not RetainerEquipBatch.Phase.Done } stopped) RememberTakes(stopped, runRetainerId);
        lastRunSummary = summary;
        queue.Abort();
        batch = null;
        rescanRequested = true;
    }

    private static string DescribeWhereabouts(RetainerEquipBatch.Row row)
    {
        var sb = new StringBuilder();
        sb.Append('「').Append(row.NewName).Append("」目前").Append(Locate(row.New, row.Slot)).Append('。');
        if (row.HasOld)
            sb.Append("換下的「").Append(row.OldName).Append("」目前").Append(Locate(row.Old, row.Slot)).Append('。');
        return sb.ToString();
    }

    private static string DescribeWhereaboutsForLog(RetainerEquipBatch.Row row) =>
        $"新 {row.New.Id}{(row.New.Hq ? "HQ" : "")} 記錄位置 {Where(row.NewAt)}；" +
        (row.HasOld ? $"舊 {row.Old.Id}{(row.Old.Hq ? "HQ" : "")} 記錄位置 {Where(row.OldAt)}；" : string.Empty);

    private static string Locate(RetainerEquipBatch.ItemKey item, int slot)
    {
        if (SlotHolds(InventoryType.RetainerEquippedItems, slot, item.Id, item.Hq) == true) return "在僱員身上";
        if (RetainerGear.TryFind(InventoryScan.PlayerBags, item.Id, item.Hq, out _, out _)) return "在你的背包裡";
        if (RetainerGear.TryFind(RetainerGear.ArmoryForRetainer, item.Id, item.Hq, out _, out _)) return "在你的兵裝庫裡";
        if (RetainerGear.TryFind(InventoryScan.RetainerPages, item.Id, item.Hq, out _, out _)) return "在僱員背包裡";
        return "找不到（可能伺服器還在處理，請稍後開背包確認）";
    }

    /// <summary>批次排程的遊戲側：每個方法都在呼叫當幀重讀容器；搬移一律走 <see cref="RetainerGear.Move"/>。</summary>
    private sealed class GameWorld(ulong retainerId) : RetainerEquipBatch.IWorld
    {
        public int RetainerEquipContainer => (int)InventoryType.RetainerEquippedItems;

        public bool? Holds(RetainerEquipBatch.Loc at, RetainerEquipBatch.ItemKey item) =>
            SlotHolds((InventoryType)at.Container, at.Slot, item.Id, item.Hq);

        public IEnumerable<RetainerEquipBatch.Loc> EmptyBagSlots()
        {
            var list = new List<RetainerEquipBatch.Loc>();
            foreach (var bag in InventoryScan.PlayerBags)
            {
                if (!RetainerGear.TryGetContainer(bag, out var container)) continue;
                for (var i = 0; i < container->Size; i++)
                {
                    var item = container->GetInventorySlot(i);
                    if (item != null && item->ItemId == 0) list.Add(new RetainerEquipBatch.Loc((int)bag, i));
                }
            }

            return list;
        }

        public bool TryFindInBags(RetainerEquipBatch.ItemKey item, out RetainerEquipBatch.Loc at) =>
            Find(InventoryScan.PlayerBags, item, out at);

        public bool TryFindInArmory(RetainerEquipBatch.ItemKey item, out RetainerEquipBatch.Loc at) =>
            Find(RetainerGear.ArmoryForRetainer, item, out at);

        public bool TryFindInRetainerBag(RetainerEquipBatch.ItemKey item, out RetainerEquipBatch.Loc at) =>
            Find(InventoryScan.RetainerPages, item, out at);

        private static bool Find(InventoryType[] types, RetainerEquipBatch.ItemKey item, out RetainerEquipBatch.Loc at)
        {
            var ok = RetainerGear.TryFind(types, item.Id, item.Hq, out var t, out var i);
            at = ok ? new RetainerEquipBatch.Loc((int)t, i) : RetainerEquipBatch.Loc.None;
            return ok;
        }

        public string? BatchStopReason()
        {
            if (RetainerGear.TryGetOpenConfirm(out var confirm)) return $"出現確認框（{confirm}），不會去按它";
            if (!UiHelper.IsAddonReady(RetainerGear.CharacterAddon)) return "僱員裝備視窗已關閉";

            var manager = RetainerManager.Instance();
            return manager != null && manager->IsReady && manager->LastSelectedRetainerId == retainerId ? null : "已換成別的僱員";
        }

        public string? RunBlockReason() => CheckRunConditions(retainerId, out var why) ? null : why;

        public string? PauseReason() => RetainerGear.TryGetDutyPopBlock(out var why) ? why : null;

        public RetainerEquipBatch.MoveOutcome Move(RetainerEquipBatch.Loc from, RetainerEquipBatch.Loc to)
        {
            var ok = RetainerGear.Move(retainerId, (InventoryType)from.Container, from.Slot, (InventoryType)to.Container, to.Slot,
                                       out var result, out var reason, out var diagnostic);
            var kind = ok ? RetainerEquipBatch.MoveKind.Sent
                : result == -1 ? RetainerEquipBatch.MoveKind.Blocked
                : RetainerEquipBatch.MoveKind.Refused;
            if (kind == RetainerEquipBatch.MoveKind.Refused) reason = DescribeRefusal(from, to, result);
            return new RetainerEquipBatch.MoveOutcome(kind, result, reason, diagnostic);
        }

        /// <summary>遊戲拒絕時：Information 記當下各容器空格與兩格的道具，回傳給聊天欄的原因。只讀已載入的容器。</summary>
        private static string DescribeRefusal(RetainerEquipBatch.Loc from, RetainerEquipBatch.Loc to, int code)
        {
            var bags = new List<MoveItemSlotCodes.Space>();
            foreach (var bag in InventoryScan.PlayerBags) bags.Add(new($"{bag}", FreeSlots(bag)));
            var mainHand = new MoveItemSlotCodes.Space("兵裝庫主手", FreeSlots(InventoryType.ArmoryMainHand));
            var offHand = new MoveItemSlotCodes.Space("兵裝庫副手", FreeSlots(InventoryType.ArmoryOffHand));
            var pages = new List<MoveItemSlotCodes.Space>();
            foreach (var page in InventoryScan.RetainerPages) pages.Add(new($"{page}", FreeSlots(page)));

            List<MoveItemSlotCodes.Space> groups =
                [new("玩家背包", Total(bags)), mainHand, offHand, new("僱員背包", Total(pages))];
            List<MoveItemSlotCodes.Space> detail = [.. bags, mainHand, offHand, .. pages];
            Svc.Log.Information($"{LogPrefix} 遊戲拒絕搬移：{Where(from)} → {Where(to)} 回傳 {code}；" +
                                $"空格：{MoveItemSlotCodes.DescribeSpaces(detail)}；{DescribeSlot("來源格", from)}；{DescribeSlot("目的格", to)}");
            return MoveItemSlotCodes.Describe(code, groups);
        }

        private static int FreeSlots(InventoryType type)
        {
            if (!RetainerGear.TryGetContainer(type, out var container)) return -1;
            var free = 0;
            for (var i = 0; i < container->Size; i++)
            {
                var item = container->GetInventorySlot(i);
                if (item != null && item->ItemId == 0) free++;
            }

            return free;
        }

        /// <summary>任一處讀不到＝整組讀不到（不把「不知道」算成有空位）。</summary>
        private static int Total(List<MoveItemSlotCodes.Space> parts)
        {
            var sum = 0;
            foreach (var p in parts)
            {
                if (p.Free < 0) return -1;
                sum += p.Free;
            }

            return sum;
        }

        private static string DescribeSlot(string label, RetainerEquipBatch.Loc at)
        {
            if (!RetainerGear.TryReadSlot((InventoryType)at.Container, at.Slot, out var id, out var hq)) return $"{label}讀不到";
            if (id == 0) return $"{label}是空的";
            return $"{label} {id}{(hq ? "HQ" : "")}（你這邊共 {RetainerEquipBest.CountPlayerSide(id, hq)} 件）";
        }

        public int CountPlayerSide(RetainerEquipBatch.ItemKey item) => RetainerEquipBest.CountPlayerSide(item.Id, item.Hq);
    }

    private static int CountPlayerSide(uint id, bool hq)
    {
        var bags = RetainerGear.Count(InventoryScan.PlayerBags, id, hq);
        var armory = RetainerGear.Count(RetainerGear.ArmoryForRetainer, id, hq);
        return bags < 0 || armory < 0 ? -1 : bags + armory;
    }

    // ──────────────────────────── 繪製 ────────────────────────────

    private static readonly Vector4 UpgradeColor = new(0.5f, 0.9f, 0.55f, 1f);
    private static Vector4 WarnColor => TcUi.ToneColor(TcTone.Warning);

    private void DrawOverlay()
    {
        DrawOverviewWindow();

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
            ImGui.TextUnformatted($"套用中：{StatusText()}（{RunDone}/{RunTotal}）");
            ImGui.SameLine();
            if (ImGui.Button("停止##retainer-equip-best"))
            {
                Svc.Log.Information($"{LogPrefix} 使用者停止：中止於「{StatusText()}」，已套用 {RunDone}/{RunTotal} 件。");
                Svc.Chat.Print($"[TC Toolbox] 僱員換裝已停止（已套用 {RunDone}/{RunTotal} 件，還沒經過最後確認）。");
                EndRun($"已由使用者停止（已套用 {RunDone} 件）。");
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
        if (plan is { Notice.Length: > 0 } blocked)
            ImGui.TextColored(WarnColor, $"最高品級建議：？（{blocked.Notice}） {arrow}");
        else if (plan is { } p)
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

        if (settling is { } s)
        {
            ImGui.TextUnformatted(
                $"已套用 {s.AppliedCount}/{s.Rows.Count} 件，背景確認中（約 {s.SettleSecondsLeft(DateTime.UtcNow)} 秒），可直接換下一個僱員");
            if (ImGui.IsItemHovered())
                HelpText.Tooltip("伺服器偶爾會在幾秒後退回換裝；這個視窗開著時會等狀態穩定再讀回一次，有不符才在聊天欄說明。\n" +
                                 "關掉視窗或換僱員就不再確認，也不會提示。");
        }
        else if (lastRunSummary.Length > 0)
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
                : "照上面清單更換（兵裝庫或僱員背包來的先搬到你的背包；防具先卸到背包再穿上，武器最後直接替換）。所有部位先依序套用，套完面板就交還給你，可直接換下一個僱員；" +
                  "這個視窗開著時會在背景等伺服器確認一次。沒換成或被退回的會在聊天欄逐件說明；套用途中出現確認框或視窗關掉就整批停下，不會自動復原。" +
                  "遊戲不明原因拒絕給僱員穿脫或拿出時也整批停下，並把從兵裝庫拿出來、還沒穿上的放回原位；任務搜尋器排到副本時暫停。");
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
            "戰鬥職僱員自己背包裡更好的也會拿出來穿；採集職僱員的僱員背包只提示。" +
            "第一版不處理：限種族／性別、限大國防聯軍、會占用其他部位的裝備。");
        ImGui.Spacing();

        var includeGearset = Config.IncludeGearsetItems;
        if (ImGui.Checkbox("套裝使用中的裝備也拿來給僱員", ref includeGearset))
        {
            Config.IncludeGearsetItems = includeGearset;
            Plugin.Instance.Config.Save();
            rescanRequested = true;
        }

        if (ImGui.IsItemHovered())
            HelpText.Tooltip("預設不拿：每款保留套裝要用到的件數（同一套用兩件就留兩件），多出來的同款才拿。" +
                             "讀不到套裝資料時不列可換。勾了之後套裝要用的也會拿，清單上會註明是哪一套在用。");

        var onRight = Config.PanelOnRight;
        if (ImGui.Checkbox("面板放在裝備視窗右側", ref onRight))
        {
            Config.PanelOnRight = onRight;
            Plugin.Instance.Config.Save();
        }

        DrawOverviewConfig();
    }
}
