using System;
using System.Collections.Generic;
using System.Text;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;
using TCToolbox.Core;
using TcUiKit;
using Planner = TCToolbox.Core.RetainerStackPlanner;

namespace TCToolbox.Modules;

/// <summary>
/// 僱員：跨僱員堆疊合併——把分散在好幾位僱員（可選連背包）的同一款道具併成較少的疊。
/// </summary>
/// <remarks>
/// 🔴 純手動：「掃描」與「開始合併」都要使用者按；狀態與掃描結果不存檔，載入／登入／進區都不會自己開始。
/// 開僱員與關傳喚鈴一律交給 AutoRetainer（與「僱員：批次取回」整輪同一套 <see cref="RetainerRoundFlow"/>）；
/// 本模組不按任何確認框。取回／存入走遊戲自己的僱員道具命令（<see cref="RetainerItemTransfer"/>），
/// 僱員道具欄內的收尾合併走 <c>MoveItemSlot(…, a6: true)</c>（省略 a6＝只改本機、不送伺服器）。
/// 🔴 不存原生指標：計畫與帳本只存容器／格號／數量，每一步當場重查並核對，對不上就略過那一疊。
/// </remarks>
public sealed unsafe class RetainerStackConsolidate : TcModule
{
    public override string InternalName => "RetainerStackConsolidate";

    public override string DisplayName => "僱員：跨僱員堆疊合併";

    public override string Description =>
        "把分散在好幾位僱員（可選連背包）的同一款道具併成較少的疊、空出格子。" +
        "先按「掃描全部僱員」請 AutoRetainer 依序開每位僱員的道具欄（只看不搬），看過預覽再按「開始合併」。" +
        "只併同一道具、同 HQ 的未滿疊，滿疊不動。需要 AutoRetainer，站在傳喚鈴旁使用；不會自動執行。";

    public override ModuleCategory Category => ModuleCategory.Inventory;

    /// <inheritdoc/>
    /// <remarks>開著不按按鈕＝遊戲行為完全不變。</remarks>
    public override bool IsManualTrigger => true;

    public override bool HasConfigUI => true;

    private static readonly string[] RetainerInventoryAddons = ["InventoryRetainer", "InventoryRetainerLarge"];
    private static readonly string[] PlayerInventoryAddons = ["Inventory", "InventoryLarge", "InventoryExpansion"];

    private const string StepThrottleKey = "RetainerStackConsolidate-Step";

    /// <summary>整輪上限（失控保險絲）。</summary>
    private const int MaxRoundMs = 45 * 60 * 1_000;

    /// <summary>道具欄開好之後等容器載入、僱員編號對上的上限。</summary>
    private const int LoadTimeoutMs = 8_000;

    /// <summary>編號對不上時最多等這麼久就照樣讀（編號欄位的更新時機沒有實機證據，見 <see cref="RetainerRoundFlow"/>）。</summary>
    private const int IdSettleMs = 3_000;

    /// <summary>取回／存入送出後等對應格子變化的上限；台服拒絕是靜默的。</summary>
    private const int ConfirmTimeoutMs = 6_000;

    /// <summary>僱員內合併送出後等變化的上限；逾時＝這條路在這裡不通，改請使用者用遊戲的「整理」。</summary>
    private const int MergeConfirmTimeoutMs = 2_000;

    /// <summary>每一位僱員內合併的次數上限（失控保險絲）。</summary>
    private const int MaxMergesPerVisit = 200;

    private RetainerStackConsolidateConfig Config => Plugin.Instance.Config.RetainerStackConsolidate;

    private enum Mode
    {
        Idle = 0,
        Scanning,
        Executing,
    }

    private enum RoundEnd
    {
        Completed = 0,
        UserStopped,
        Failed,
    }

    private enum PendingKind
    {
        Retrieve = 0,
        Entrust,
        Merge,
    }

    private enum DepositStage
    {
        Verify = 0,
        Entrust,
        Merge,
    }

    private sealed class ScannedRetainer
    {
        public required string Name { get; init; }
        public required ulong Id { get; init; }
        public int Free { get; set; }
        public List<(InventoryType Container, int Slot, uint ItemId, bool Hq, int Quantity)> Stacks { get; } = [];
    }

    private sealed class Visit
    {
        public required string Name { get; init; }
        public required ulong Id { get; init; }
        public required int Location { get; init; }
        public required bool Deposit { get; init; }
        public List<Planner.GroupPlan> Groups { get; } = [];
    }

    private readonly record struct Pending(
        PendingKind Kind, Planner.GroupPlan Group,
        InventoryType Container, int Slot, int Before,
        InventoryType OtherContainer, int OtherSlot, int OtherBefore, long SentAt);

    // ── 狀態（只在 framework tick 與模組停用時改寫；繪製端只讀參考與純量） ──────────

    private Mode mode;
    private RetainerRoundFlow? flow;
    private long roundStartTick;

    private bool scanRequested;
    private bool startRequested;
    private bool stopRequested;
    private bool replanRequested;

    /// <summary>本輪的僱員清單（掃描）或拜訪清單（執行），索引與 <see cref="flow"/> 的 Index 一致。</summary>
    private (string Name, ulong Id)[] roundQueue = [];

    private readonly List<ScannedRetainer> scanBuffer = [];
    private List<ScannedRetainer>? scanned;
    private int scanMissed;

    private Planner.Plan? plan;
    private string planSignature = string.Empty;
    private string planLine = string.Empty;
    private string planDetail = string.Empty;
    private string skippedLine = string.Empty;
    private string skippedDetail = string.Empty;

    private List<Visit> visits = [];
    private readonly Dictionary<(uint, bool), int> toDeposit = [];
    private readonly Dictionary<(uint, bool), int> expectedPlayerQty = [];

    private bool jobActive;
    private long jobStartedAt;
    private bool jobLoaded;
    private long jobLoadedAt;
    private int jobGroup;
    private int jobStack;
    private DepositStage jobStage;
    private int jobMerges;
    private Pending? pending;
    private (InventoryType, int, InventoryType, int)? lastMergePair;

    private bool mergeDisabled;
    private int retrievedStacks;
    private int entrustedStacks;
    private int mergeMoves;
    private int skippedStacks;

    private readonly List<string> roundResults = [];
    private string roundResultsText = string.Empty;
    private string lastSummary = string.Empty;

    private readonly TextCache<(Mode, int, int)> noticeText = new();
    private readonly TextCache<(Mode, int, int, RetainerRoundFlow.Phase, int, int, int)> progressText = new();

    // ── 生命週期 ─────────────────────────────────────────────────────────────

    protected override void OnEnable()
    {
        ResetRequests();
        Svc.Framework.Update += OnFrameworkUpdate;
    }

    protected override void OnDisable()
    {
        if (mode != Mode.Idle) FinishRound("模組已關閉", RoundEnd.UserStopped, notify: false);
        Svc.Framework.Update -= OnFrameworkUpdate;
        ResetRequests();
        scanned = null;
        SetPlan(null);
        lastSummary = string.Empty;
    }

    public override string? StopForFleetEmergency()
    {
        if (mode == Mode.Idle) return null;

        // 只設旗標，下一個 framework tick 收尾（與停止鈕同一條路）。
        stopRequested = true;
        return $"{DisplayName}（{(mode == Mode.Scanning ? "掃描" : "合併")}中，已要求停止）";
    }

    public override ModuleNotice? RowNotice =>
        mode != Mode.Idle && flow is { } f
            ? new ModuleNotice(
                ModuleNoticeLevel.Warning,
                noticeText.Get((mode, Math.Min(f.Index + 1, f.Count), f.Count),
                    static k => $"{(k.Item1 == Mode.Scanning ? "掃描" : "合併")}中 {k.Item2}/{k.Item3}"),
                roundResultsText)
            : null;

    private void ResetRequests()
    {
        // 🔴 請求旗標跟著清：按下開始、tick 還沒接手前就關模組，不可留到下次啟用變成「沒人按卻自己開跑」。
        scanRequested = false;
        startRequested = false;
        stopRequested = false;
        replanRequested = false;
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        try
        {
            if (stopRequested)
            {
                ResetRequests();
                if (mode != Mode.Idle) FinishRound(WithWhere("已由使用者停止"), RoundEnd.UserStopped);
                return;
            }

            if (scanRequested)
            {
                scanRequested = false;
                if (mode == Mode.Idle) StartScan();
                return;
            }

            if (startRequested)
            {
                startRequested = false;
                if (mode == Mode.Idle) StartExecute();
                return;
            }

            if (replanRequested)
            {
                replanRequested = false;
                if (mode == Mode.Idle && scanned != null) Replan();
            }

            if (mode == Mode.Idle) return;

            RoundStep();
            if (jobActive) JobStep();
        }
        catch (Exception ex)
        {
            Svc.Log.Error(ex, $"[{InternalName}] 流程擲出例外，已停止。");
            if (mode != Mode.Idle) FinishRound(WithWhere("已停止：流程發生未預期的錯誤"), RoundEnd.Failed);
        }
    }

    // ── 開始 ─────────────────────────────────────────────────────────────────

    /// <summary>掃描與執行共用的前置檢查；<c>null</c>＝可以開始。</summary>
    private static string? GetStartBlockedReason(out bool bellSession)
    {
        bellSession = false;

        if (AutomationGate.GetManualBasicBlockedReason() is { } basic) return basic;
        if (AutomationGate.TryGetEmergencyStopReason(out var stopReason)) return stopReason;

        if (!RetainerItemTransfer.IsAvailable)
            return "僱員道具命令特徵碼解析失敗，本功能無法使用（台服改版後可能失效，請回報）。";

        bellSession = AutoRetainerIpc.SupportsBellRound(out _);
        if (!bellSession && !AutoRetainerIpc.SupportsRetainerFlowControl(out var noFlow)) return noFlow;

        // 🔴 兩支 IsBusy 端點語意不同，兩支都要問（見 AutoRetainerIpc）。
        if (AutoRetainerIpc.TryGetIsBusy(out var busy) && busy)
            return "AutoRetainer 正在跑自己的作業，等它結束再按一次。";
        if (AutoRetainerIpc.TryGetSchedulerRunning(out var scheduled) && scheduled)
            return "AutoRetainer 的排程或多角色模式開著，會跟這裡搶同一個傳喚鈴，請先關掉再按一次。";

        foreach (var m in Plugin.Instance.Modules)
        {
            if (m is RetainerBatchRetrieve { IsRoundRunning: true })
                return "「僱員：批次取回」的整輪正在跑，等它結束再按一次。";
        }

        return null;
    }

    private void StartScan()
    {
        lastSummary = string.Empty;

        if (GetStartBlockedReason(out var bellSession) is { } blocked)
        {
            lastSummary = blocked;
            return;
        }

        var retainers = ReadRetainerList(out var problem);
        if (retainers.Length == 0)
        {
            lastSummary = problem;
            return;
        }

        scanBuffer.Clear();
        BeginRound(Mode.Scanning, bellSession, retainers);
    }

    private void StartExecute()
    {
        lastSummary = string.Empty;

        if (scanned == null || plan == null || plan.Groups.Count == 0)
        {
            lastSummary = "還沒有可執行的計畫，請先掃描。";
            return;
        }

        if (GetStartBlockedReason(out var bellSession) is { } blocked)
        {
            lastSummary = blocked;
            return;
        }

        // 背包從預覽到現在可能變了：用現在的背包重算，跟預覽不同就請使用者重看，不照舊計畫硬做。
        var previewed = planSignature;
        Replan();
        if (plan == null || plan.Groups.Count == 0 || planSignature != previewed)
        {
            lastSummary = "背包內容跟預覽時不同，計畫已重算；請看過新的預覽後再按一次「開始合併」。";
            return;
        }

        visits = BuildVisits(plan, scanned);
        toDeposit.Clear();
        expectedPlayerQty.Clear();
        var include = Config.IncludePlayerBags;
        foreach (var g in plan.Groups)
        {
            var key = (g.ItemId, g.Hq);
            toDeposit[key] = include ? g.PlayerQuantity : 0;
            expectedPlayerQty[key] = CountPlayer(g.ItemId, g.Hq) - (include ? g.PlayerQuantity : 0);
        }

        retrievedStacks = 0;
        entrustedStacks = 0;
        mergeMoves = 0;
        skippedStacks = 0;
        mergeDisabled = false;

        var queue = new (string Name, ulong Id)[visits.Count];
        for (var i = 0; i < visits.Count; i++) queue[i] = (visits[i].Name, visits[i].Id);
        BeginRound(Mode.Executing, bellSession, queue);
    }

    private void BeginRound(Mode newMode, bool bellSession, (string Name, ulong Id)[] queue)
    {
        roundResults.Clear();
        roundResultsText = string.Empty;
        roundQueue = queue;
        jobActive = false;
        pending = null;
        roundStartTick = Environment.TickCount64;
        flow = new RetainerRoundFlow(
            bellSession ? RetainerRoundFlow.Mode.BellSession : RetainerRoundFlow.Mode.Legacy, queue, roundStartTick);
        mode = newMode;
        Throttle.Reset(StepThrottleKey);

        if (!bellSession)
        {
            const string text = "AutoRetainer 太舊、不支援整輪只開一次傳喚鈴，這次退回舊流程：每位僱員都離開傳喚鈴再重開（比較慢）。";
            Svc.Chat.Print($"[TC Toolbox] 跨僱員堆疊合併：{text}");
        }
    }

    private static (string Name, ulong Id)[] ReadRetainerList(out string problem)
    {
        problem = string.Empty;
        if (Svc.Objects.LocalPlayer == null)
        {
            problem = "目前不在遊戲中。";
            return [];
        }

        var manager = RetainerManager.Instance();
        if (manager == null || !manager->IsReady)
        {
            problem = "僱員資料還沒就緒——先開一次傳喚鈴，遊戲才會把清單載進來。";
            return [];
        }

        var ordered = new List<(int Order, string Name, ulong Id)>();
        var retainers = manager->Retainers;
        for (var i = 0; i < retainers.Length; i++)
        {
            var retainer = retainers[i];
            if (retainer.RetainerId == 0) continue;
            var name = RetainerBatchRetrieve.ReadRetainerName(ref retainer);
            if (name.Length == 0) continue;
            ordered.Add((manager->DisplayOrder.IndexOf((byte)i), name, retainer.RetainerId));
        }

        ordered.Sort((a, b) => a.Order.CompareTo(b.Order));
        if (ordered.Count == 0) problem = "這個角色目前沒有僱員。";

        var result = new (string Name, ulong Id)[ordered.Count];
        for (var i = 0; i < ordered.Count; i++) result[i] = (ordered[i].Name, ordered[i].Id);
        return result;
    }

    /// <summary>先依序拜訪所有來源（取回），再拜訪所有目的地（存入）；同一位可以兩種都是。</summary>
    private static List<Visit> BuildVisits(Planner.Plan p, List<ScannedRetainer> retainers)
    {
        var result = new List<Visit>();
        for (var r = 0; r < retainers.Count; r++)
        {
            Visit? v = null;
            foreach (var g in p.Groups)
            {
                if (!g.Sources.Exists(s => s.Location == r)) continue;
                v ??= new Visit { Name = retainers[r].Name, Id = retainers[r].Id, Location = r, Deposit = false };
                v.Groups.Add(g);
            }

            if (v != null) result.Add(v);
        }

        for (var r = 0; r < retainers.Count; r++)
        {
            Visit? v = null;
            foreach (var g in p.Groups)
            {
                if (g.Target != r) continue;
                v ??= new Visit { Name = retainers[r].Name, Id = retainers[r].Id, Location = r, Deposit = true };
                v.Groups.Add(g);
            }

            if (v != null) result.Add(v);
        }

        return result;
    }

    // ── 整輪推進（狀態機在 Core/RetainerRoundFlow） ──────────────────────────

    private void RoundStep()
    {
        var now = Environment.TickCount64;
        var f = flow;
        if (f == null)
        {
            FinishRound("已停止：整輪狀態遺失", RoundEnd.Failed);
            return;
        }

        if (AutomationGate.TryGetEmergencyStopReason(out var stopReason))
        {
            FinishRound(WithWhere($"已停止：{stopReason}"), RoundEnd.Failed);
            return;
        }

        if (Svc.Objects.LocalPlayer == null)
        {
            FinishRound(WithWhere("已停止：目前不在遊戲中"), RoundEnd.Failed);
            return;
        }

        if (now - roundStartTick > MaxRoundMs)
        {
            FinishRound(WithWhere("達到整輪時間上限，已停止"), RoundEnd.Failed);
            return;
        }

        if (!AutoRetainerIpc.TryGetIsBusy(out var busy))
        {
            FinishRound(WithWhere("已停止：AutoRetainer 不再回應"), RoundEnd.Failed);
            return;
        }

        var phase = f.CurrentPhase;
        var schedulerOn = phase == RetainerRoundFlow.Phase.Opening &&
                          f.FlowMode == RetainerRoundFlow.Mode.BellSession &&
                          AutoRetainerIpc.TryGetSchedulerRunning(out var s) && s;

        var observation = new RetainerRoundFlow.Observation(
            Now: now,
            ArBusy: busy,
            InventoryOpen: IsAnyAddonReady(RetainerInventoryAddons),
            OpenRetainerId: phase == RetainerRoundFlow.Phase.WaitingOpen ? RetainerBatchRetrieve.ReadOpenRetainerId() : 0,
            BellOccupied: Svc.Condition[ConditionFlag.OccupiedSummoningBell],
            RunActive: jobActive,
            SchedulerOn: schedulerOn,
            CapReached: false);

        Execute(f, f.Next(observation), now);
    }

    private void Execute(RetainerRoundFlow f, RetainerRoundFlow.Decision decision, long now)
    {
        switch (decision.Command)
        {
            case RetainerRoundFlow.Command.EnqueueOpen:
                ExecuteOpen(f, now);
                break;

            case RetainerRoundFlow.Command.StartRun:
                BeginJob(now);
                Execute(f, f.OnRunStarted(true, now), now);
                break;

            case RetainerRoundFlow.Command.EnqueueClose:
                if (f.FlowMode == RetainerRoundFlow.Mode.Legacy)
                {
                    Execute(f, f.OnCloseResult(AutoRetainerIpc.TryEnqueueCloseRetainer() ? 1 : -1, now), now);
                }
                else if (!AutoRetainerIpc.TryEnqueueCloseBell(out var code))
                {
                    FinishRound(WithWhere("已停止：AutoRetainer 不再回應「關閉傳喚鈴」的端點"), RoundEnd.Failed);
                }
                else
                {
                    Execute(f, f.OnCloseResult(code, now), now);
                }

                break;

            case RetainerRoundFlow.Command.Finish:
                FinishRound(decision.Text, decision.Failed ? RoundEnd.Failed : RoundEnd.Completed);
                break;
        }
    }

    private void ExecuteOpen(RetainerRoundFlow f, long now)
    {
        var name = f.CurrentName;
        if (f.FlowMode == RetainerRoundFlow.Mode.Legacy)
        {
            if (!AutoRetainerIpc.TryEnqueueOpenRetainerItemStorage(name, out var accepted))
            {
                FinishRound(WithWhere("已停止：AutoRetainer 不再回應「開啟僱員道具欄」的端點"), RoundEnd.Failed);
                return;
            }

            Execute(f, f.OnLegacyOpenResult(accepted, now), now);
            return;
        }

        if (!AutoRetainerIpc.TryEnqueueOpenAtBell(name, out var code))
        {
            FinishRound(WithWhere("已停止：AutoRetainer 不再回應「在傳喚鈴前開啟僱員道具欄」的端點"), RoundEnd.Failed);
            return;
        }

        var skippedBefore = f.Skipped.Count;
        var decision = f.OnOpenResult(code, now);
        if (f.Skipped.Count > skippedBefore) Record(name, f.Skipped[^1].Why);
        Execute(f, decision, now);
    }

    // ── 單一僱員的工作 ───────────────────────────────────────────────────────

    private void BeginJob(long now)
    {
        jobActive = true;
        jobStartedAt = now;
        jobLoaded = false;
        jobLoadedAt = 0;
        jobGroup = 0;
        jobStack = 0;
        jobStage = DepositStage.Verify;
        jobMerges = 0;
        pending = null;
        lastMergePair = null;
    }

    private void EndJob(string result)
    {
        jobActive = false;
        pending = null;
        Record(CurrentName, result);
    }

    private void JobStep()
    {
        var now = Environment.TickCount64;
        var manager = InventoryManager.Instance();
        if (manager == null)
        {
            FinishRound(WithWhere("已停止：讀不到背包資料"), RoundEnd.Failed);
            return;
        }

        if (!jobLoaded)
        {
            if (!TryFinishLoading(manager, now)) return;
        }
        else if (!IsAnyAddonReady(RetainerInventoryAddons))
        {
            FinishRound(WithWhere("已停止：僱員道具欄被關掉了"), RoundEnd.Failed);
            return;
        }

        if (mode == Mode.Scanning)
        {
            SnapshotCurrent(manager);
            return;
        }

        if (pending is { } p)
        {
            CheckPending(manager, p, now);
            return;
        }

        if (!Throttle.Pass(StepThrottleKey, Math.Max(100, Config.StepIntervalMs))) return;

        var visit = visits[flow!.Index];
        if (visit.Deposit) DepositStep(manager, visit, now);
        else RetrieveStep(manager, visit, now);
    }

    /// <summary>等道具欄開好、七頁都載入、開著的是預期那一位；回 true＝這一位可以開始讀。</summary>
    private bool TryFinishLoading(InventoryManager* manager, long now)
    {
        var expected = flow is { } f && f.Index < roundQueue.Length ? roundQueue[f.Index].Id : 0;
        var open = IsAnyAddonReady(RetainerInventoryAddons) &&
                   (mode == Mode.Scanning || IsAnyAddonReady(PlayerInventoryAddons));
        var loaded = open && AllRetainerPagesLoaded(manager);
        var idOk = expected == 0 || RetainerBatchRetrieve.ReadOpenRetainerId() == expected;

        if (loaded && (idOk || now - jobStartedAt > IdSettleMs))
        {
            // 載入後再等一個步距：容器旗標先立起、內容後到的情形沒有實機排除過。
            if (jobLoadedAt == 0)
            {
                jobLoadedAt = now;
                return false;
            }

            if (now - jobLoadedAt < 500) return false;
            jobLoaded = true;
            if (!idOk)
                Svc.Log.Information($"[{InternalName}] {CurrentName}：開著的僱員編號和預期不同，照樣讀；執行時逐格核對會擋掉不一致的部分。");
            return true;
        }

        if (now - jobStartedAt > LoadTimeoutMs)
        {
            EndJob(open ? "道具欄的資料沒載入完成，已跳過" : "背包或僱員道具欄沒有開好，已跳過");
        }

        return false;
    }

    private void SnapshotCurrent(InventoryManager* manager)
    {
        var entry = new ScannedRetainer { Name = CurrentName, Id = roundQueue[flow!.Index].Id };
        var occupied = 0;
        foreach (var page in InventoryScan.RetainerPages)
        {
            if (!InventoryScan.TryGet(manager, page, out var container)) continue;
            for (var i = 0; i < container->Size; i++)
            {
                var item = container->GetInventorySlot(i);
                if (item == null) continue;
                if (item->ItemId == 0)
                {
                    entry.Free++;
                    continue;
                }

                occupied++;
                if ((item->Flags & InventoryItem.ItemFlags.Collectable) != 0) continue;
                var baseId = item->GetBaseItemId();
                if (baseId == 0) continue;
                entry.Stacks.Add((page, i, baseId, (item->Flags & InventoryItem.ItemFlags.HighQuality) != 0, item->Quantity));
            }
        }

        scanBuffer.Add(entry);

        var recorded = ReadItemCount(entry.Id);
        if (recorded >= 0 && recorded != occupied)
            Svc.Log.Information($"[{InternalName}] {entry.Name}：掃到 {occupied} 格有東西，遊戲的僱員資料記 {recorded} 格（只記不擋）。");

        EndJob($"已掃描（{occupied} 格有東西、{entry.Free} 格空）");
    }

    private void RetrieveStep(InventoryManager* manager, Visit visit, long now)
    {
        while (jobGroup < visit.Groups.Count)
        {
            var g = visit.Groups[jobGroup];
            while (jobStack < g.Sources.Count)
            {
                var s = g.Sources[jobStack++];
                if (s.Location != visit.Location) continue;

                var container = (InventoryType)s.Container;
                if (ReadQuantity(manager, container, s.Slot, g.ItemId, g.Hq) != s.Quantity)
                {
                    skippedStacks++;
                    continue;
                }

                if (!InventoryScan.TryFindEmptySlot(manager, InventoryScan.PlayerBags, out _, out _))
                {
                    FinishRound(WithWhere("已停止：背包沒有空格了"), RoundEnd.Failed);
                    return;
                }

                if (!RetainerItemTransfer.Move(container, s.Slot, toRetainer: false))
                {
                    FinishRound(WithWhere("已停止：僱員道具命令目前不可用"), RoundEnd.Failed);
                    return;
                }

                pending = new Pending(PendingKind.Retrieve, g, container, s.Slot, s.Quantity, InventoryType.Invalid, -1, 0, now);
                return;
            }

            jobGroup++;
            jobStack = 0;
        }

        EndJob($"取回完成（累計已取回 {retrievedStacks} 疊）");
    }

    private void DepositStep(InventoryManager* manager, Visit visit, long now)
    {
        while (jobGroup < visit.Groups.Count)
        {
            var g = visit.Groups[jobGroup];
            var key = (g.ItemId, g.Hq);

            if (jobStage == DepositStage.Verify)
            {
                if (!AnchorsMatch(manager, g))
                {
                    Record(CurrentName, $"「{ItemNames.Get(g.ItemId, g.Hq)}」這位身上的那幾疊跟掃描時不同，沒有存入（留在背包）");
                    NextDepositGroup();
                    continue;
                }

                jobStage = DepositStage.Entrust;
            }

            if (jobStage == DepositStage.Entrust)
            {
                var remaining = toDeposit.GetValueOrDefault(key);
                if (remaining > 0 && TryFindPlayerStack(manager, g.ItemId, g.Hq, remaining, out var bag, out var slot, out var qty))
                {
                    if (!RetainerItemTransfer.Move(bag, slot, toRetainer: true))
                    {
                        FinishRound(WithWhere("已停止：僱員道具命令目前不可用"), RoundEnd.Failed);
                        return;
                    }

                    pending = new Pending(PendingKind.Entrust, g, bag, slot, qty, InventoryType.Invalid, -1, 0, now);
                    return;
                }

                jobStage = DepositStage.Merge;
                lastMergePair = null;
            }

            if (jobStage == DepositStage.Merge && !mergeDisabled && jobMerges < MaxMergesPerVisit &&
                TryPickMerge(manager, g, out var src, out var dst))
            {
                var pair = (src.Container, src.Slot, dst.Container, dst.Slot);
                if (lastMergePair == pair)
                {
                    // 同一組格子連續被挑中＝上一次沒有合併（可能是交換），不再試。
                    DisableMerge("僱員道具欄內的合併沒有把兩疊併起來");
                    NextDepositGroup();
                    continue;
                }

                lastMergePair = pair;
                jobMerges++;

                // 🔴 a6: true 不可省：省略＝只改本機、不送伺服器（畫面上併好、換區就散開）。
                manager->MoveItemSlot(src.Container, (ushort)src.Slot, dst.Container, (ushort)dst.Slot, a6: true);

                var newSrc = ReadQuantity(manager, src.Container, src.Slot, g.ItemId, g.Hq);
                var newDst = ReadQuantity(manager, dst.Container, dst.Slot, g.ItemId, g.Hq);
                if (newSrc != src.Quantity || newDst != dst.Quantity) mergeMoves++;
                else pending = new Pending(PendingKind.Merge, g, src.Container, src.Slot, src.Quantity, dst.Container, dst.Slot, dst.Quantity, now);
                return;
            }

            NextDepositGroup();
        }

        EndJob($"存入完成（累計已存入 {entrustedStacks} 疊、僱員內合併 {mergeMoves} 次）");
    }

    private void NextDepositGroup()
    {
        jobGroup++;
        jobStage = DepositStage.Verify;
        lastMergePair = null;
    }

    private void CheckPending(InventoryManager* manager, Pending p, long now)
    {
        var g = p.Group;
        var key = (g.ItemId, g.Hq);
        var current = ReadQuantity(manager, p.Container, p.Slot, g.ItemId, g.Hq);

        switch (p.Kind)
        {
            case PendingKind.Retrieve:
                if (current != p.Before)
                {
                    toDeposit[key] = toDeposit.GetValueOrDefault(key) + (p.Before - current);
                    retrievedStacks++;
                    pending = null;
                }
                else if (now - p.SentAt > ConfirmTimeoutMs)
                {
                    FinishRound(WithWhere($"已停止：取回「{ItemNames.Get(g.ItemId, g.Hq)}」沒有生效（伺服器沒有受理）"), RoundEnd.Failed);
                }

                return;

            case PendingKind.Entrust:
                if (current != p.Before)
                {
                    toDeposit[key] = toDeposit.GetValueOrDefault(key) - (p.Before - current);
                    entrustedStacks++;
                    pending = null;
                }
                else if (now - p.SentAt > ConfirmTimeoutMs)
                {
                    FinishRound(WithWhere($"已停止：存入「{ItemNames.Get(g.ItemId, g.Hq)}」沒有生效（這位僱員可能沒有空格）"), RoundEnd.Failed);
                }

                return;

            case PendingKind.Merge:
                var other = ReadQuantity(manager, p.OtherContainer, p.OtherSlot, g.ItemId, g.Hq);
                if (current != p.Before || other != p.OtherBefore)
                {
                    mergeMoves++;
                    pending = null;
                }
                else if (now - p.SentAt > MergeConfirmTimeoutMs)
                {
                    pending = null;
                    DisableMerge("僱員道具欄內的合併沒有生效");
                    NextDepositGroup();
                }

                return;
        }
    }

    /// <summary>僱員內合併這條路不通：本輪不再試，聊天欄說一次退回什麼。</summary>
    private void DisableMerge(string why)
    {
        if (mergeDisabled) return;
        mergeDisabled = true;
        var text = $"{why}，本輪其餘僱員改成只存入不合併；剩下的零散疊請在僱員道具欄按遊戲的「整理」。";
        Svc.Log.Information($"[{InternalName}] {CurrentName}：{text}");
        Svc.Chat.Print($"[TC Toolbox] 跨僱員堆疊合併：{text}");
    }

    // ── 讀容器（每次當場重查，指標不出這個方法） ─────────────────────────────

    private static int ReadQuantity(InventoryManager* manager, InventoryType type, int slot, uint itemId, bool hq)
    {
        if (!InventoryScan.TryGet(manager, type, out var container)) return 0;
        if (slot < 0 || slot >= container->Size) return 0;
        var item = container->GetInventorySlot(slot);
        if (item == null || item->ItemId == 0) return 0;
        if ((item->Flags & InventoryItem.ItemFlags.Collectable) != 0) return 0;
        if (item->GetBaseItemId() != itemId) return 0;
        if (((item->Flags & InventoryItem.ItemFlags.HighQuality) != 0) != hq) return 0;
        return item->Quantity;
    }

    private static bool AllRetainerPagesLoaded(InventoryManager* manager)
    {
        foreach (var page in InventoryScan.RetainerPages)
            if (!InventoryScan.TryGet(manager, page, out _)) return false;
        return true;
    }

    private static bool AnchorsMatch(InventoryManager* manager, Planner.GroupPlan g)
    {
        foreach (var a in g.Anchors)
            if (ReadQuantity(manager, (InventoryType)a.Container, a.Slot, g.ItemId, g.Hq) != a.Quantity) return false;
        return true;
    }

    /// <summary>背包裡這款最小、而且不超過 <paramref name="limit"/> 的一疊（只存「該存的量」，不多拿使用者自己的）。</summary>
    private static bool TryFindPlayerStack(InventoryManager* manager, uint itemId, bool hq, int limit,
                                           out InventoryType bag, out int slot, out int quantity)
    {
        bag = InventoryType.Invalid;
        slot = -1;
        quantity = int.MaxValue;
        foreach (var b in InventoryScan.PlayerBags)
        {
            if (!InventoryScan.TryGet(manager, b, out var container)) continue;
            for (var i = 0; i < container->Size; i++)
            {
                var q = ReadQuantity(manager, b, i, itemId, hq);
                if (q <= 0 || q > limit || q >= quantity) continue;
                bag = b;
                slot = i;
                quantity = q;
            }
        }

        return slot >= 0;
    }

    /// <summary>目的地僱員身上這款的未滿疊：來源挑最少、目的地挑最多（每次盡量清掉一整格）。</summary>
    private static bool TryPickMerge(InventoryManager* manager, Planner.GroupPlan g,
                                     out (InventoryType Container, int Slot, int Quantity) src,
                                     out (InventoryType Container, int Slot, int Quantity) dst)
    {
        src = default;
        dst = default;
        var found = 0;
        foreach (var page in InventoryScan.RetainerPages)
        {
            if (!InventoryScan.TryGet(manager, page, out var container)) continue;
            for (var i = 0; i < container->Size; i++)
            {
                var q = ReadQuantity(manager, page, i, g.ItemId, g.Hq);
                if (q <= 0 || q >= g.StackSize) continue;
                if (found == 0 || q > dst.Quantity) dst = (page, i, q);
                if (found == 0 || q <= src.Quantity) src = (page, i, q);
                found++;
            }
        }

        if (found < 2) return false;
        if (src.Container == dst.Container && src.Slot == dst.Slot) return false;
        return true;
    }

    private static int CountPlayer(uint itemId, bool hq)
    {
        var manager = InventoryManager.Instance();
        if (manager == null) return 0;
        var total = 0;
        foreach (var b in InventoryScan.PlayerBags)
        {
            if (!InventoryScan.TryGet(manager, b, out var container)) continue;
            for (var i = 0; i < container->Size; i++) total += ReadQuantity(manager, b, i, itemId, hq);
        }

        return total;
    }

    /// <summary>遊戲僱員資料裡這一位的道具格數；找不到回 -1。</summary>
    private static int ReadItemCount(ulong retainerId)
    {
        try
        {
            var manager = RetainerManager.Instance();
            if (manager == null || retainerId == 0) return -1;
            var retainers = manager->Retainers;
            for (var i = 0; i < retainers.Length; i++)
                if (retainers[i].RetainerId == retainerId) return retainers[i].ItemCount;
        }
        catch (InvalidOperationException)
        {
        }

        return -1;
    }

    private static bool IsAnyAddonReady(string[] names)
    {
        foreach (var n in names)
            if (UiHelper.IsAddonReady(n)) return true;
        return false;
    }

    // ── 規劃 ─────────────────────────────────────────────────────────────────

    /// <summary>用掃描到的僱員庫存＋現在的背包重算計畫。</summary>
    private void Replan()
    {
        var list = scanned;
        if (list == null)
        {
            SetPlan(null);
            return;
        }

        var manager = InventoryManager.Instance();
        var stacks = new List<Planner.Stack>();
        var free = new int[list.Count];
        for (var r = 0; r < list.Count; r++)
        {
            free[r] = list[r].Free;
            foreach (var s in list[r].Stacks)
                stacks.Add(new Planner.Stack(r, (int)s.Container, s.Slot, s.ItemId, s.Hq, s.Quantity));
        }

        var playerFree = 0;
        if (manager != null)
        {
            foreach (var b in InventoryScan.PlayerBags)
            {
                if (!InventoryScan.TryGet(manager, b, out var container)) continue;
                for (var i = 0; i < container->Size; i++)
                {
                    var item = container->GetInventorySlot(i);
                    if (item == null) continue;
                    if (item->ItemId == 0)
                    {
                        playerFree++;
                        continue;
                    }

                    if ((item->Flags & InventoryItem.ItemFlags.Collectable) != 0) continue;
                    var baseId = item->GetBaseItemId();
                    if (baseId == 0) continue;
                    stacks.Add(new Planner.Stack(Planner.PlayerLocation, (int)b, i, baseId,
                        (item->Flags & InventoryItem.ItemFlags.HighQuality) != 0, item->Quantity));
                }
            }
        }

        var sheet = Svc.Data.GetExcelSheet<Item>();
        SetPlan(Planner.Build(stacks, free, playerFree,
            id => sheet.GetRowOrDefault(id) is { } row ? (int)row.StackSize : 0,
            Config.IncludePlayerBags));
    }

    /// <summary>換計畫＋一次組好預覽用的字串（繪製端只讀這幾格）。</summary>
    private void SetPlan(Planner.Plan? p)
    {
        plan = p;
        if (p == null || scanned is not { } list)
        {
            planSignature = planLine = planDetail = skippedLine = skippedDetail = string.Empty;
            return;
        }

        var sig = new StringBuilder();
        var detail = new StringBuilder();
        foreach (var g in p.Groups)
        {
            sig.Append(g.ItemId).Append(g.Hq ? 'H' : 'N').Append('>').Append(g.Target).Append(':').Append(g.Steps).Append(';');
            if (detail.Length > 0) detail.Append('\n');
            detail.Append($"{ItemNames.Get(g.ItemId, g.Hq)}：{g.StacksBefore} → {g.StacksAfter} 疊，存進「{list[g.Target].Name}」" +
                          $"（取回 {g.Retrieves} 疊、存入 {g.Sources.Count} 疊）");
        }

        planSignature = sig.ToString();
        planLine = p.Groups.Count == 0
            ? "沒有需要跨僱員合併的道具。"
            : $"可合併 {p.Groups.Count} 款：{p.StacksBefore} → {p.StacksAfter} 疊（空出 {p.StacksBefore - p.StacksAfter} 格），約 {p.Steps} 步";
        planDetail = (detail.Length > 0 ? detail.ToString() + "\n\n" : string.Empty) +
                     "步數＝每疊取回一次＋存入一次，不含最後在目的地道具欄裡的合併。\n" +
                     $"掃描了 {list.Count} 位僱員" + (scanMissed > 0 ? $"，另有 {scanMissed} 位沒掃到（沒算進去）" : string.Empty) + "。";

        var skipped = new StringBuilder();
        foreach (var (id, hq, why) in p.Skipped)
        {
            if (skipped.Length > 0) skipped.Append('\n');
            skipped.Append(ItemNames.Get(id, hq)).Append('：').Append(why switch
            {
                Planner.SkipReason.PlayerHasPartial => "背包裡也有零散疊（沒勾「背包也一起」時整款略過）",
                Planner.SkipReason.TargetFull => "目的地僱員空格不夠",
                Planner.SkipReason.PlayerBagFull => "背包空格不夠，這一趟先略過",
                _ => "略過",
            });
        }

        if (p.SingleRetainerCount > 0)
        {
            if (skipped.Length > 0) skipped.Append('\n');
            skipped.Append($"另有 {p.SingleRetainerCount} 款的零散疊都在同一位僱員身上：在那位的道具欄按遊戲的「整理」就能併。");
        }

        skippedDetail = skipped.ToString();
        skippedLine = p.Skipped.Count + p.SingleRetainerCount == 0
            ? string.Empty
            : $"略過 {p.Skipped.Count} 款" + (p.SingleRetainerCount > 0 ? $"，{p.SingleRetainerCount} 款用遊戲的整理即可" : string.Empty);
    }

    // ── 收尾 ─────────────────────────────────────────────────────────────────

    private string CurrentName => flow is { } f && f.Index < roundQueue.Length ? roundQueue[f.Index].Name : "（未知僱員）";

    private string WithWhere(string reason) =>
        flow is { } f ? $"{reason}（停在第 {Math.Min(f.Index + 1, f.Count)}/{f.Count} 位「{CurrentName}」・{f.DescribePhase()}）" : reason;

    private void Record(string retainer, string text)
    {
        roundResults.Add($"{retainer}：{text}");
        roundResultsText = string.Join("\n", roundResults);
    }

    /// <summary>唯一的收尾點：所有結束路徑都走這裡（每趟一行 Information）。</summary>
    private void FinishRound(string reason, RoundEnd kind, bool notify = true)
    {
        var wasMode = mode;
        var elapsed = Environment.TickCount64 - roundStartTick;
        mode = Mode.Idle;
        jobActive = false;
        pending = null;

        var leftOpen = string.Empty;
        if (kind != RoundEnd.Completed)
        {
            if (IsAnyAddonReady(RetainerInventoryAddons)) leftOpen = "僱員道具欄還開著，可以自己按 Esc 關掉。";
            else if (Svc.Condition[ConditionFlag.OccupiedSummoningBell]) leftOpen = "還站在傳喚鈴前，可以自己按 Esc 離開。";
        }

        string summary;
        if (wasMode == Mode.Scanning)
        {
            scanned = [.. scanBuffer];
            scanMissed = Math.Max(0, roundQueue.Length - scanBuffer.Count);
            Replan();
            summary = $"{reason}：掃描了 {scanBuffer.Count}/{roundQueue.Length} 位僱員；{planLine}";
        }
        else
        {
            var leftovers = new List<string>();
            try
            {
                foreach (var g in plan?.Groups ?? [])
                {
                    var extra = CountPlayer(g.ItemId, g.Hq) - expectedPlayerQty.GetValueOrDefault((g.ItemId, g.Hq));
                    if (extra > 0) leftovers.Add($"{ItemNames.Get(g.ItemId, g.Hq)} {extra} 個");
                }
            }
            catch (Exception ex)
            {
                // 收尾可能就是從讀容器擲例外的路徑進來的：讀不到就不報殘留，不讓例外再往外丟。
                Svc.Log.Warning(ex, $"[{InternalName}] 收尾時讀背包失敗，略過殘留檢查。");
            }

            summary = $"{reason}：取回 {retrievedStacks} 疊、存入 {entrustedStacks} 疊、僱員內合併 {mergeMoves} 次" +
                      (skippedStacks > 0 ? $"、{skippedStacks} 疊跟掃描時不同而略過" : string.Empty) + "。" +
                      (leftovers.Count > 0 ? $"背包裡還留著搬到一半的：{string.Join("、", leftovers)}。" : string.Empty) +
                      "庫存已變動，要再合併請重新掃描。";

            // 執行過就作廢：僱員庫存已經跟掃描時不同。
            scanned = null;
            SetPlan(null);
        }

        summary += $"（耗時 {elapsed / 1000.0:0.0} 秒）" + leftOpen;
        lastSummary = summary;
        flow = null;

        Svc.Log.Information($"[{InternalName}] {(wasMode == Mode.Scanning ? "掃描" : "合併")}結束：{summary}" +
                            (roundResultsText.Length > 0 ? $" 逐位：{roundResultsText.Replace('\n', '；')}" : string.Empty));

        if (notify && (kind == RoundEnd.Failed || Config.NotifyOnFinish))
            Svc.Chat.Print($"[TC Toolbox] 跨僱員堆疊合併：{summary}");
    }

    // ── 介面 ─────────────────────────────────────────────────────────────────

    public override void DrawConfig()
    {
        if (!RetainerItemTransfer.IsAvailable)
        {
            TcUi.Status(TcTone.Error, "僱員道具命令特徵碼解析失敗，本功能無法使用（台服改版後可能失效，請回報）。");
            return;
        }

        if (mode != Mode.Idle)
        {
            DrawProgress();
        }
        else
        {
            DrawIdle();
        }

        ImGui.Separator();
        ManualStepUi.DrawStepSettings(ref Config.StepIntervalMs, ref Config.NotifyOnFinish,
            "每一步之間的間隔（毫秒）##retainerStackConsolidate", 100, 1_000,
            "結束時在聊天欄報告##retainerStackConsolidate", lastSummary);
    }

    private void DrawIdle()
    {
        if (ImGui.Button("掃描全部僱員##retainerStackConsolidateScan")) scanRequested = true;
        TcUi.InfoMarker(
            "站在傳喚鈴旁按下：請 AutoRetainer 依序開每一位僱員的道具欄，只讀庫存、不搬東西，掃完自動離開傳喚鈴。\n" +
            "AutoRetainer 正在跑自己的排程（或多角色模式開著）時會拒絕開始；過程中隨時可以停。");

        var include = Config.IncludePlayerBags;
        if (ImGui.Checkbox("背包裡同款的零散疊也一起存進僱員##retainerStackConsolidateIncludePlayer", ref include))
        {
            Config.IncludePlayerBags = include;
            Plugin.Instance.Config.Save();
            replanRequested = true;
        }

        TcUi.InfoMarker(
            "關閉（預設）時不動身上帶著的東西：背包裡有某款的零散疊，那一款就整款略過（取回時遊戲會把它併進背包那疊，之後分不出哪些是你的）。\n" +
            "背包的滿疊一律不動。");

        if (scanned == null || plan == null)
        {
            TcUi.Status(TcTone.Unknown, "還沒掃描：不知道僱員身上有什麼（?）");
            return;
        }

        if (TcUi.Status(plan.Groups.Count > 0 ? TcTone.Ok : TcTone.Unknown, planLine))
            TcUi.Tooltip(planDetail.Length > 0 ? planDetail : planLine);

        if (scanMissed > 0)
            TcUi.Status(TcTone.Warning, "有僱員沒掃到，他們身上的東西沒算進去（詳見上一行的說明）");

        if (skippedLine.Length > 0 && TcUi.Status(TcTone.Unknown, skippedLine))
            TcUi.Tooltip(skippedDetail);

        var blocked = plan.Groups.Count == 0;
        if (blocked) ImGui.BeginDisabled();
        var clicked = ImGui.Button("開始合併##retainerStackConsolidateStart");
        if (blocked) ImGui.EndDisabled();

        if (TcUi.Hovered())
        {
            TcUi.Tooltip(blocked
                ? "沒有可合併的道具。"
                : "先依序開每一位要取出的僱員、把零散疊取回背包，再開目的地僱員存進去，最後在目的地道具欄裡把零散疊併起來。\n" +
                  "每一步都確認格子真的變了才算數；跟掃描時不同的疊會略過。卡住就停下來，在聊天欄說停在哪一位。\n" +
                  "背包從預覽到現在有變的話會先重算，請看過新的預覽再按一次。");
        }

        if (clicked && !blocked) startRequested = true;
    }

    private void DrawProgress()
    {
        if (ImGui.Button("停止##retainerStackConsolidateStop")) stopRequested = true;

        if (flow is not { } f) return;

        var text = progressText.Get(
            (mode, Math.Min(f.Index + 1, f.Count), f.Count, f.CurrentPhase, retrievedStacks, entrustedStacks, mergeMoves),
            this, static self => self.BuildProgressText());

        if (TcUi.Status(TcTone.Caution, text, sameLine: true) && roundResultsText.Length > 0)
            TcUi.Tooltip(roundResultsText);
    }

    private string BuildProgressText()
    {
        if (flow is not { } f) return string.Empty;
        var head = $"{(mode == Mode.Scanning ? "掃描" : "合併")}中 {Math.Min(f.Index + 1, f.Count)}/{f.Count} 位（{CurrentName}・{f.DescribePhase()}）";
        return mode == Mode.Scanning
            ? head
            : $"{head}：已取回 {retrievedStacks} 疊、已存入 {entrustedStacks} 疊、合併 {mergeMoves} 次";
    }
}
