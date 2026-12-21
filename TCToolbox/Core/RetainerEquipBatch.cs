using System;
using System.Collections.Generic;
using System.Text;

namespace TCToolbox.Core;

/// <summary>僱員換裝的批次排程：先照順序把每一步套用到本機，全部做完再統一等一次伺服器確認、最後讀回。</summary>
/// <remarks>
/// 契約：純邏輯，只透過 <see cref="IWorld"/> 讀寫、時間由呼叫端傳入；離線探針直接編這個檔，所以只能用 BCL。
/// 同一部位的後一步依賴前一步的本機結果；某步本機結果沒出現或遊戲拒絕＝該部位剩下的步驟跳過，其他部位照做。
/// 套用時 <see cref="IWorld.BatchStopReason"/>／<see cref="IWorld.RunBlockReason"/> 有值、或搬移被守衛擋下＝整批停，不讀回。
/// 遊戲拒絕涉及僱員容器的搬移、且不是空間不足＝整批停：先把這批從兵裝庫拿出、還沒穿上的放回原格（<see cref="Phase.Restoring"/>），放回也被拒就停。
/// <see cref="IWorld.PauseReason"/> 有值＝套用暫停、不搬下一步（放回不暫停：只動玩家自己的容器）。
/// 最後確認時 <see cref="IWorld.BatchStopReason"/> 有值或呼叫端 <see cref="Abandon"/>＝<see cref="Phase.Abandoned"/>：不讀回，由呼叫端安靜收尾。
/// 背包空格每一步當下依本機狀態挑，優先挑這一批還沒碰過的格（被退回時不會跟後面的搬移搶同一格）。
/// </remarks>
public sealed class RetainerEquipBatch
{
    /// <summary>每一步等本機狀態出現的上限（看到一次即可）。</summary>
    public const int LocalLimitMs = 2_000;

    public const int StepIntervalMs = 200;

    /// <summary>最後確認：觀察到的狀態要連續這麼久不變。</summary>
    public const int StableMs = 3_000;

    /// <summary>伺服器退回實測最慢約 10.6 秒：最後讀回至少在最後一次搬移後這麼久，和 <see cref="StableMs"/> 重疊計算、不疊加。</summary>
    public const int SettleAfterLastMoveMs = 11_000;

    /// <summary>從最後一次搬移算起，狀態一直在變也在這時候讀回（並註明）。</summary>
    public const int SettleLimitMs = 20_000;

    public const int ObserveIntervalMs = 100;

    public readonly record struct ItemKey(uint Id, bool Hq)
    {
        public static readonly ItemKey Empty = default;
    }

    /// <param name="Container">原生容器編號（InventoryType 的整數值）。</param>
    public readonly record struct Loc(int Container, int Slot)
    {
        public static readonly Loc None = new(-1, -1);
    }

    public enum MoveKind
    {
        /// <summary>守衛擋下、沒有呼叫（零值＝最保守：整批停）。</summary>
        Blocked = 0,
        Sent = 1,
        Refused = 2,
    }

    public readonly record struct MoveOutcome(MoveKind Kind, int Code, string Reason, string Diagnostic);

    /// <summary>遊戲側；每個方法都只在呼叫當幀讀寫，不保存任何原生指標。</summary>
    public interface IWorld
    {
        int RetainerEquipContainer { get; }

        /// <summary>那一格是不是這件（<see cref="ItemKey.Empty"/>＝問是不是空格）；讀不到回 null。</summary>
        bool? Holds(Loc at, ItemKey item);

        /// <summary>玩家背包目前的空格，依容器、格號順序。</summary>
        IEnumerable<Loc> EmptyBagSlots();

        bool TryFindInBags(ItemKey item, out Loc at);

        bool TryFindInArmory(ItemKey item, out Loc at);

        bool TryFindInRetainerBag(ItemKey item, out Loc at);

        /// <summary>每幀檢查：確認框、裝備視窗關掉。</summary>
        string? BatchStopReason();

        /// <summary>每次搬移前檢查：外部插件忙碌、探險中等。</summary>
        string? RunBlockReason();

        /// <summary>每次搬移前檢查：任務搜尋器確認這類會自己過去的狀態；有值就暫停、不停批次。</summary>
        string? PauseReason();

        MoveOutcome Move(Loc from, Loc to);

        /// <summary>玩家背包＋兵裝庫的件數；讀不到回 -1。</summary>
        int CountPlayerSide(ItemKey item);
    }

    public enum StepKind
    {
        ArmoryToBag,
        Unequip,
        Equip,
        SwapWeapon,
        RetainerBagToBag,
        ReturnToArmory,
    }

    public enum RowStatus
    {
        Pending,
        Applied,
        Failed,
        Reverted,
    }

    public sealed class Row
    {
        public int Slot;
        public string Label = string.Empty;
        public bool IsWeapon;
        public ItemKey New;
        public string NewName = string.Empty;
        public Loc NewAt;
        public bool FromArmory;

        /// <summary>新裝備在僱員背包：先拿到玩家背包再穿（和 <see cref="FromArmory"/> 互斥）。</summary>
        public bool FromRetainerBag;

        /// <summary>從兵裝庫搬到背包成功時的原格；沒搬過＝<see cref="Loc.None"/>。</summary>
        public Loc ArmoryOrigin = Loc.None;
        public bool HasOld;
        public ItemKey Old;
        public string OldName = string.Empty;
        public Loc OldAt = Loc.None;

        public RowStatus Status;
        public string FailStep = string.Empty;
        public string FailReason = string.Empty;

        internal readonly List<StepKind> Steps = [];
    }

    /// <param name="LocalMs">搬移到本機狀態出現的毫秒數；-1＝沒出現或沒送出。</param>
    public readonly record struct StepRecord(Row Row, StepKind Kind, Loc From, Loc To, int Code, int LocalMs);

    public enum Phase
    {
        Apply,
        Settle,
        Done,
        Stopped,

        /// <summary>最後確認途中放棄（離開僱員、出現確認框、開始新的一批）：沒有讀回。</summary>
        Abandoned,

        /// <summary>遊戲拒絕涉及僱員的搬移後，把兵裝庫拿出來的放回去；做完轉 <see cref="Stopped"/>。</summary>
        Restoring,
    }

    /// <param name="Why">沒放回的原因；放回成功為空。</param>
    public readonly record struct RestoreResult(Row Row, bool Returned, string Why);

    private readonly IWorld world;
    private readonly HashSet<Loc> touched = [];
    private readonly Dictionary<ItemKey, int> baseline = [];
    private readonly Dictionary<ItemKey, int> delta = [];
    private readonly HashSet<ItemKey> uncertain = [];
    private readonly Dictionary<ItemKey, string> names = [];
    private readonly List<Row> restoreTargets = [];
    private int restoreIndex;

    private int rowIndex;
    private int stepIndex;
    private DateTime nextAt = DateTime.MinValue;
    private bool awaiting;
    private DateTime movedAt;
    private Loc pendingFrom;
    private Loc pendingTo;
    private int pendingCode;
    private DateTime? lastMoveAt;
    private string lastSignature = string.Empty;
    private DateTime stableSince;
    private DateTime nextObserve = DateTime.MinValue;

    public RetainerEquipBatch(IWorld world, IEnumerable<Row> rows)
    {
        this.world = world;
        foreach (var row in rows)
        {
            if (row.FromArmory) row.Steps.Add(StepKind.ArmoryToBag);
            else if (row.FromRetainerBag) row.Steps.Add(StepKind.RetainerBagToBag);
            if (row.IsWeapon)
            {
                row.Steps.Add(StepKind.SwapWeapon);
            }
            else
            {
                if (row.HasOld) row.Steps.Add(StepKind.Unequip);
                row.Steps.Add(StepKind.Equip);
            }

            Rows.Add(row);
            Track(row.New, row.NewName);
            if (row.HasOld) Track(row.Old, row.OldName);
        }
    }

    public List<Row> Rows { get; } = [];

    public List<StepRecord> Steps { get; } = [];

    public Phase Current { get; private set; } = Phase.Apply;

    public DateTime? StartedAt { get; private set; }

    public DateTime? ApplyEndedAt { get; private set; }

    public DateTime? FinishedAt { get; private set; }

    /// <summary>讀回時狀態還沒穩定（撐到 <see cref="SettleLimitMs"/>）。</summary>
    public bool SettledUnstable { get; private set; }

    public List<string> ReadbackProblems { get; } = [];

    public Row? StopRow { get; private set; }

    public string StopWhat { get; private set; } = string.Empty;

    public string StopReason { get; private set; } = string.Empty;

    public string StopDiagnostic { get; private set; } = string.Empty;

    /// <summary>套用暫停中的原因（<see cref="IWorld.PauseReason"/>）；沒暫停為 null。</summary>
    public string? PausedReason { get; private set; }

    /// <summary>要放回兵裝庫的那幾件（沒進 <see cref="Phase.Restoring"/> 就是空的）。</summary>
    public IReadOnlyList<Row> RestoreTargets => restoreTargets;

    /// <summary>已有結果的放回；<see cref="RestoreTargets"/> 裡沒有結果的＝放回途中被外部停掉。</summary>
    public List<RestoreResult> Restores { get; } = [];

    public int AppliedCount
    {
        get
        {
            var n = 0;
            foreach (var r in Rows) if (r.Status == RowStatus.Applied) n++;
            return n;
        }
    }

    public static string StepName(StepKind kind) => kind switch
    {
        StepKind.ArmoryToBag => "從兵裝庫搬到背包",
        StepKind.RetainerBagToBag => "從僱員背包拿到你的背包",
        StepKind.Unequip => "卸下舊裝備",
        StepKind.Equip => "穿上新裝備",
        StepKind.ReturnToArmory => "放回兵裝庫",
        _ => "替換武器",
    };

    /// <summary>挑背包空格：先挑這一批沒碰過的，都碰過才用已空出來的；沒有空格回 <see cref="Loc.None"/>。</summary>
    public static Loc PickBagSlot(IEnumerable<Loc> emptyInOrder, IReadOnlySet<Loc> touchedSlots)
    {
        Loc? fallback = null;
        foreach (var e in emptyInOrder)
        {
            if (!touchedSlots.Contains(e)) return e;
            fallback ??= e;
        }

        return fallback ?? Loc.None;
    }

    public string Describe(DateTime now)
    {
        switch (Current)
        {
            case Phase.Apply when PausedReason != null:
                return $"暫停：{PausedReason}";
            case Phase.Restoring:
                return "把兵裝庫拿出來的裝備放回去";
            case Phase.Apply when rowIndex < Rows.Count:
                var row = Rows[rowIndex];
                return $"{row.Label}：{StepName(row.Steps[Math.Min(stepIndex, row.Steps.Count - 1)])}";
            case Phase.Apply or Phase.Settle:
                return $"等伺服器最後確認（約 {SettleSecondsLeft(now)} 秒）";
            default:
                return Current switch
                {
                    Phase.Done => "完成",
                    Phase.Abandoned => "最後確認未完成",
                    _ => "已停止",
                };
        }
    }

    /// <summary>離最早可讀回還有幾秒（無條件進位；還沒搬過＝0）。</summary>
    public int SettleSecondsLeft(DateTime now)
    {
        var left = lastMoveAt is { } t ? Math.Max(0, SettleAfterLastMoveMs - (now - t).TotalMilliseconds) / 1000 : 0;
        return (int)Math.Ceiling(left);
    }

    public Phase Tick(DateTime now)
    {
        if (Current is Phase.Done or Phase.Stopped or Phase.Abandoned) return Current;
        StartedAt ??= now;

        if (world.BatchStopReason() is { } stop)
        {
            if (Current == Phase.Settle) return Abandon(stop, now);
            if (Current == Phase.Restoring) return EndRestore(stop, now);
            return Stop(CurrentRow(), "套用時", stop, string.Empty, now);
        }

        if (Current == Phase.Apply) TickApply(now);
        else if (Current == Phase.Restoring) TickRestore(now);
        else TickSettle(now);
        return Current;
    }

    /// <summary>放棄最後確認（只在 <see cref="Phase.Settle"/> 有效，其他階段原樣回傳）。</summary>
    public Phase Abandon(string reason, DateTime now)
    {
        if (Current != Phase.Settle) return Current;
        StopWhat = "等伺服器最後確認時";
        StopReason = reason;
        FinishedAt = now;
        Current = Phase.Abandoned;
        return Current;
    }

    // ── 第一段：套用 ──

    private Row? CurrentRow() => rowIndex < Rows.Count ? Rows[rowIndex] : null;

    private void TickApply(DateTime now)
    {
        if (awaiting)
        {
            PollLocal(now);
            return;
        }

        if (now < nextAt) return;

        if (rowIndex >= Rows.Count)
        {
            EnterSettle(now);
            return;
        }

        PausedReason = world.PauseReason();
        if (PausedReason != null) return;

        Execute(Rows[rowIndex], Rows[rowIndex].Steps[stepIndex], now);
    }

    private void Execute(Row row, StepKind kind, DateTime now)
    {
        if (world.RunBlockReason() is { } block)
        {
            Stop(row, StepName(kind), block, string.Empty, now);
            return;
        }

        if (!Prepare(row, kind, out var from, out var to, out var why))
        {
            Steps.Add(new StepRecord(row, kind, from, to, -1, -1));
            FailRow(row, kind, why);
            nextAt = now;
            return;
        }

        var outcome = world.Move(from, to);
        switch (outcome.Kind)
        {
            case MoveKind.Sent:
                touched.Add(from);
                touched.Add(to);
                awaiting = true;
                movedAt = now;
                lastMoveAt = now;
                pendingFrom = from;
                pendingTo = to;
                pendingCode = outcome.Code;
                PollLocal(now);
                return;
            case MoveKind.Refused:
                Steps.Add(new StepRecord(row, kind, from, to, outcome.Code, -1));
                // 只有空間不足的意思確定；其他碼不知道遊戲在擋什麼，接著搬只會一路被拒、把兵裝庫的東西留在背包。
                if (kind != StepKind.ArmoryToBag && outcome.Code != MoveItemSlotCodes.NoSpace)
                {
                    BeginRestore(row, kind, outcome, now);
                    return;
                }

                FailRow(row, kind, outcome.Reason);
                nextAt = now.AddMilliseconds(StepIntervalMs);
                return;
            default:
                Stop(row, StepName(kind), outcome.Reason, outcome.Diagnostic, now);
                return;
        }
    }

    private bool Prepare(Row row, StepKind kind, out Loc from, out Loc to, out string why)
    {
        var equip = new Loc(world.RetainerEquipContainer, row.Slot);
        from = Loc.None;
        to = Loc.None;
        why = string.Empty;

        switch (kind)
        {
            case StepKind.ArmoryToBag:
                if (world.Holds(row.NewAt, row.New) != true)
                {
                    if (!world.TryFindInArmory(row.New, out var found))
                    {
                        why = $"兵裝庫裡找不到「{row.NewName}」了";
                        return false;
                    }

                    row.NewAt = found;
                }

                from = row.NewAt;
                to = PickBagSlot(world.EmptyBagSlots(), touched);
                break;

            case StepKind.RetainerBagToBag:
                if (world.Holds(row.NewAt, row.New) != true)
                {
                    if (!world.TryFindInRetainerBag(row.New, out var found))
                    {
                        why = $"僱員背包裡找不到「{row.NewName}」了";
                        return false;
                    }

                    row.NewAt = found;
                }

                from = row.NewAt;
                to = PickBagSlot(world.EmptyBagSlots(), touched);
                break;

            case StepKind.Unequip:
                if (world.Holds(equip, row.Old) != true)
                {
                    why = $"僱員{row.Label}已經不是「{row.OldName}」";
                    return false;
                }

                // 新的那件不在背包（例如從僱員背包拿出後被伺服器退回）就不卸舊的，免得這格變空。
                if (!world.TryFindInBags(row.New, out _))
                {
                    uncertain.Add(row.New);
                    why = $"背包裡找不到要換上的「{row.NewName}」，舊的先不卸";
                    return false;
                }

                from = equip;
                to = PickBagSlot(world.EmptyBagSlots(), touched);
                break;

            case StepKind.Equip:
            case StepKind.SwapWeapon:
                if (world.Holds(row.NewAt, row.New) != true)
                {
                    if (!world.TryFindInBags(row.New, out var found))
                    {
                        why = $"背包裡找不到「{row.NewName}」了";
                        return false;
                    }

                    row.NewAt = found;
                }

                var expected = kind == StepKind.SwapWeapon && row.HasOld ? row.Old : ItemKey.Empty;
                if (world.Holds(equip, expected) != true)
                {
                    why = kind == StepKind.SwapWeapon ? $"僱員{row.Label}跟清單上的不一樣了" : $"僱員{row.Label}不是空的";
                    return false;
                }

                from = row.NewAt;
                to = equip;
                break;
        }

        if (to == Loc.None)
        {
            why = "背包已滿";
            return false;
        }

        return true;
    }

    private void PollLocal(DateTime now)
    {
        var row = Rows[rowIndex];
        var kind = row.Steps[stepIndex];
        var elapsed = (int)(now - movedAt).TotalMilliseconds;

        if (ProbeLocal(row, kind) == true)
        {
            Steps.Add(new StepRecord(row, kind, pendingFrom, pendingTo, pendingCode, elapsed));
            awaiting = false;
            OnLocal(row, kind);
            nextAt = now.AddMilliseconds(StepIntervalMs);
            if (++stepIndex >= row.Steps.Count) NextRow();
            return;
        }

        if (elapsed < LocalLimitMs) return;

        Steps.Add(new StepRecord(row, kind, pendingFrom, pendingTo, pendingCode, -1));
        awaiting = false;
        MarkUncertain(row, kind);
        FailRow(row, kind, $"{LocalLimitMs / 1000} 秒內本機狀態沒有變成預期結果");
        nextAt = now.AddMilliseconds(StepIntervalMs);
    }

    /// <remarks>替換武器只看新武器上身：舊武器回到哪裡由最後確認的件數檢查（伺服器回應後才出現在背包的情形也算對）。</remarks>
    private bool? ProbeLocal(Row row, StepKind kind)
    {
        var equip = new Loc(world.RetainerEquipContainer, row.Slot);
        return kind switch
        {
            StepKind.ArmoryToBag or StepKind.RetainerBagToBag => world.Holds(pendingTo, row.New),
            StepKind.Unequip => world.Holds(equip, ItemKey.Empty) == true ? world.Holds(pendingTo, row.Old) : false,
            _ => world.Holds(equip, row.New),
        };
    }

    private void OnLocal(Row row, StepKind kind)
    {
        switch (kind)
        {
            case StepKind.ArmoryToBag:
                row.ArmoryOrigin = pendingFrom;
                row.NewAt = pendingTo;
                break;
            case StepKind.RetainerBagToBag:
                row.NewAt = pendingTo;
                Add(row.New, +1);
                break;
            case StepKind.Unequip:
                row.OldAt = pendingTo;
                Add(row.Old, +1);
                break;
            case StepKind.Equip:
                Add(row.New, -1);
                row.Status = RowStatus.Applied;
                break;
            case StepKind.SwapWeapon:
                Add(row.New, -1);
                if (row.HasOld)
                {
                    row.OldAt = pendingFrom;
                    Add(row.Old, +1);
                }

                row.Status = RowStatus.Applied;
                break;
        }
    }

    private void MarkUncertain(Row row, StepKind kind)
    {
        if (kind is StepKind.Unequip or StepKind.SwapWeapon && row.HasOld) uncertain.Add(row.Old);
        if (kind is StepKind.Equip or StepKind.SwapWeapon or StepKind.RetainerBagToBag) uncertain.Add(row.New);
    }

    private void FailRow(Row row, StepKind kind, string reason)
    {
        row.Status = RowStatus.Failed;
        row.FailStep = StepName(kind);
        row.FailReason = reason;
        NextRow();
    }

    private void NextRow()
    {
        rowIndex++;
        stepIndex = 0;
    }

    private Phase Stop(Row? row, string what, string reason, string diagnostic, DateTime now)
    {
        awaiting = false;
        StopRow = row;
        StopWhat = what;
        StopReason = reason;
        StopDiagnostic = diagnostic;
        FinishedAt = now;
        Current = Phase.Stopped;
        return Current;
    }

    // ── 被拒後放回兵裝庫 ──

    /// <remarks>本機結果沒出現過的（<see cref="uncertain"/>）不放：伺服器可能還在處理那一步。</remarks>
    private void BeginRestore(Row row, StepKind kind, MoveOutcome outcome, DateTime now)
    {
        awaiting = false;
        PausedReason = null;
        StopRow = row;
        StopWhat = StepName(kind);
        StopReason = $"{outcome.Reason}；遊戲拒絕了涉及僱員的搬移，其餘部位不再嘗試";
        StopDiagnostic = outcome.Diagnostic;
        foreach (var r in Rows)
            if (r.ArmoryOrigin != Loc.None && r.Status != RowStatus.Applied && !uncertain.Contains(r.New))
                restoreTargets.Add(r);

        Current = Phase.Restoring;
        nextAt = now.AddMilliseconds(StepIntervalMs);
        if (restoreTargets.Count == 0) EndRestore(string.Empty, now);
    }

    private void TickRestore(DateTime now)
    {
        if (awaiting)
        {
            PollRestore(now);
            return;
        }

        if (now < nextAt) return;
        if (restoreIndex >= restoreTargets.Count)
        {
            EndRestore(string.Empty, now);
            return;
        }

        if (world.RunBlockReason() is { } block)
        {
            EndRestore(block, now);
            return;
        }

        var row = restoreTargets[restoreIndex];
        if (world.Holds(row.NewAt, row.New) != true)
        {
            if (!world.TryFindInBags(row.New, out var found))
            {
                SkipRestore(row, "背包裡找不到", now);
                return;
            }

            row.NewAt = found;
        }

        if (world.Holds(row.ArmoryOrigin, ItemKey.Empty) != true)
        {
            SkipRestore(row, "兵裝庫原來那格已經有東西", now);
            return;
        }

        var outcome = world.Move(row.NewAt, row.ArmoryOrigin);
        if (outcome.Kind != MoveKind.Sent)
        {
            Steps.Add(new StepRecord(row, StepKind.ReturnToArmory, row.NewAt, row.ArmoryOrigin, outcome.Code, -1));
            EndRestore(outcome.Kind == MoveKind.Refused ? $"放回也被遊戲拒絕（{outcome.Reason}）" : outcome.Reason, now);
            return;
        }

        awaiting = true;
        movedAt = now;
        pendingFrom = row.NewAt;
        pendingTo = row.ArmoryOrigin;
        pendingCode = outcome.Code;
        PollRestore(now);
    }

    private void PollRestore(DateTime now)
    {
        var row = restoreTargets[restoreIndex];
        var elapsed = (int)(now - movedAt).TotalMilliseconds;
        if (world.Holds(pendingTo, row.New) == true)
        {
            Steps.Add(new StepRecord(row, StepKind.ReturnToArmory, pendingFrom, pendingTo, pendingCode, elapsed));
            awaiting = false;
            row.NewAt = pendingTo;
            Restores.Add(new RestoreResult(row, true, string.Empty));
            restoreIndex++;
            nextAt = now.AddMilliseconds(StepIntervalMs);
            return;
        }

        if (elapsed < LocalLimitMs) return;

        Steps.Add(new StepRecord(row, StepKind.ReturnToArmory, pendingFrom, pendingTo, pendingCode, -1));
        EndRestore($"放回後 {LocalLimitMs / 1000} 秒內本機狀態沒有變", now);
    }

    private void SkipRestore(Row row, string why, DateTime now)
    {
        Restores.Add(new RestoreResult(row, false, why));
        restoreIndex++;
        nextAt = now;
    }

    /// <summary>剩下沒放的都記成沒放回（原因 <paramref name="why"/>），轉 <see cref="Phase.Stopped"/>。</summary>
    private Phase EndRestore(string why, DateTime now)
    {
        for (; restoreIndex < restoreTargets.Count; restoreIndex++)
            Restores.Add(new RestoreResult(restoreTargets[restoreIndex], false, why.Length > 0 ? why : "沒有放回"));

        awaiting = false;
        FinishedAt = now;
        Current = Phase.Stopped;
        return Current;
    }

    // ── 第二段：最後確認 ──

    private void EnterSettle(DateTime now)
    {
        ApplyEndedAt = now;
        Current = Phase.Settle;
        if (lastMoveAt == null) Readback(now);
    }

    private void TickSettle(DateTime now)
    {
        if (now < nextObserve) return;
        nextObserve = now.AddMilliseconds(ObserveIntervalMs);

        var signature = Observe();
        if (signature != lastSignature)
        {
            lastSignature = signature;
            stableSince = now;
        }

        var sinceLast = (now - lastMoveAt!.Value).TotalMilliseconds;
        var stable = (now - stableSince).TotalMilliseconds >= StableMs;
        if (sinceLast >= SettleAfterLastMoveMs && stable) Readback(now);
        else if (sinceLast >= SettleLimitMs)
        {
            SettledUnstable = true;
            Readback(now);
        }
    }

    private string Observe()
    {
        var sb = new StringBuilder();
        foreach (var r in Rows)
        {
            if (r.Status != RowStatus.Applied) continue;
            sb.Append(world.Holds(new Loc(world.RetainerEquipContainer, r.Slot), r.New) == true ? 'Y' : 'N');
        }

        foreach (var key in baseline.Keys) sb.Append('|').Append(world.CountPlayerSide(key));
        return sb.ToString();
    }

    private void Readback(DateTime now)
    {
        foreach (var r in Rows)
        {
            if (r.Status != RowStatus.Applied) continue;
            if (world.Holds(new Loc(world.RetainerEquipContainer, r.Slot), r.New) == true) continue;

            r.Status = RowStatus.Reverted;
            r.FailStep = "最後確認";
            r.FailReason = $"僱員{r.Label}不是「{r.NewName}」（伺服器退回了）";
        }

        foreach (var (key, before) in baseline)
        {
            if (uncertain.Contains(key)) continue;

            var expected = before < 0 ? -1 : before + delta.GetValueOrDefault(key);
            var actual = world.CountPlayerSide(key);
            if (before < 0 || actual < 0)
                ReadbackProblems.Add($"「{names[key]}」在你這邊的件數讀不到");
            else if (actual != expected)
                ReadbackProblems.Add($"「{names[key]}」在你這邊有 {actual} 件（預期 {expected}）");
        }

        FinishedAt = now;
        Current = Phase.Done;
    }

    private void Track(ItemKey key, string name)
    {
        names.TryAdd(key, name);
        if (!baseline.ContainsKey(key)) baseline[key] = world.CountPlayerSide(key);
    }

    private void Add(ItemKey key, int change) => delta[key] = delta.GetValueOrDefault(key) + change;
}
