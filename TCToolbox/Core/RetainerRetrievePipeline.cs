using System;
using System.Collections.Generic;

namespace TCToolbox.Core;

/// <summary>「僱員：批次取回」單一僱員的送出與確認帳本：連續送出、在途另外追蹤、事後確認。</summary>
/// <remarks>
/// 本檔只有純邏輯：讀存量、送指令、讀背包空格都由呼叫端以委派提供，離線探針直接編這個檔。
/// 契約：
/// ① 只有僱員存量真的下降才算「已確認」；在途逾時一律記「未確認」並跳過那一款，絕不併進成功數。
/// ② 同一款同時最多一發在途：存量下降一定是那一發造成的，不必猜是哪一疊。
/// ③ 在途時先扣掉在途件數再比 AutoRetainer 的背包保留格；保留格不知道時只准一發在途（＝逐件確認）。
/// ④ 正常收尾（跑完、到上限、背包到保留格、讀不到、提供端失聯）先停送、等在途確認完才回報。
/// </remarks>
public sealed class RetainerRetrievePipeline
{
    // 結果碼逐字對齊 AutoRetainer 的 RetainerRetrieve 常數。
    public const int ResultNotPresent = 0;
    public const int ResultRetainerUnavailable = -1;
    public const int ResultCommandInFlight = -2;
    public const int ResultInventoryFull = -3;
    public const int ResultBlockedUnique = -4;
    public const int ResultInCrystals = -5;

    /// <summary>連續幾次「讀不到僱員容器」就收尾。</summary>
    public const int MaxUnavailableStreak = 12;

    /// <summary>同一款連續拿到「指令還在飛」幾次就跳過它。</summary>
    public const int MaxInFlightStreak = 40;

    /// <summary>單輪最多送幾次指令（失控保險絲）。</summary>
    public const int MaxCommandsPerRun = 400;

    public enum StopKind
    {
        /// <summary>還沒結束。零值刻意給這個。</summary>
        None = 0,
        Done,
        CapReached,
        InventoryFull,
        Unavailable,
        ProviderGone,
        CommandLimit,
    }

    /// <summary>節奏與上限。</summary>
    /// <param name="MaxInFlight">同時在途的上限；1＝逐件確認。</param>
    /// <param name="FireGapMs">兩次送出之間的最小間隔。</param>
    /// <param name="ReserveSlots">AutoRetainer 的背包保留格；<c>null</c>＝不知道（此時只准一發在途）。</param>
    /// <param name="SlotCap">最多取幾格；<c>null</c>＝不限。</param>
    /// <param name="Targets">每款要取的件數；<c>null</c>＝不限，查不到的款＝不取。</param>
    public sealed record Options(int MaxInFlight, int FireGapMs, int ConfirmTimeoutMs, int? ReserveSlots, int? SlotCap, IReadOnlyDictionary<uint, uint>? Targets);

    private readonly record struct InFlight(int QtyBefore, long SentAt);

    private readonly Options options;
    private readonly List<uint> plan;
    private int planIndex;

    /// <summary>確認過（可能還有下一疊）或要重試的款，優先於還沒開始的款。</summary>
    private readonly List<uint> again = [];

    private readonly Dictionary<uint, InFlight> inFlight = [];
    private readonly Dictionary<uint, int> retrievedPerItem = [];
    private readonly Dictionary<uint, int> inFlightStreak = [];
    private bool hasFired;
    private long lastFireAt;
    private int unavailableStreak;
    private StopKind pendingStop;

    public RetainerRetrievePipeline(IReadOnlyList<uint> plan, Options options)
    {
        this.plan = [.. plan];
        this.options = options;
    }

    /// <summary>給記錄用的一行字（逾時、跳過）。</summary>
    public Action<string>? Log { get; init; }

    public int PlanCount => plan.Count;

    /// <summary>已經開始處理的款數（進度顯示用）。</summary>
    public int StartedItems => planIndex;

    public int InFlightCount => inFlight.Count;

    public int CommandsFired { get; private set; }

    public int CommandedQuantity { get; private set; }

    /// <summary>已確認離開僱員的件數。</summary>
    public int ConfirmedQuantity { get; private set; }

    /// <summary>已確認的次數（＝格數）。</summary>
    public int ConfirmedCommands { get; private set; }

    /// <summary>送出後沒看到存量下降的次數。⚠️ 這不是成功。</summary>
    public int UnconfirmedCommands { get; private set; }

    public int SkippedUnique { get; private set; }

    public int SkippedOther { get; private set; }

    /// <summary>收尾原因已經定了、正在等在途確認。</summary>
    public StopKind PendingStop => pendingStop;

    /// <summary>推進一步。</summary>
    /// <param name="readQty">僱員身上某款的件數；-1＝讀不到。</param>
    /// <param name="fire">送一發取回：(IPC 打得通嗎, 結果碼或那一格的件數)。</param>
    /// <param name="freeSlots">玩家背包空格。</param>
    /// <returns>非 <see cref="StopKind.None"/>＝這一輪結束，在途都已確認或記成未確認。</returns>
    public StopKind Step(long now, Func<uint, int> readQty, Func<uint, (bool Ok, int Result)> fire, Func<int> freeSlots)
    {
        ConfirmInFlight(now, readQty);

        if (pendingStop != StopKind.None)
            return inFlight.Count == 0 ? pendingStop : StopKind.None;

        if (options.SlotCap is { } cap && ConfirmedCommands >= cap) return RequestStop(StopKind.CapReached);
        if (CommandsFired >= MaxCommandsPerRun) return RequestStop(StopKind.CommandLimit);

        if (hasFired && now - lastFireAt < options.FireGapMs) return StopKind.None;
        if (inFlight.Count >= Math.Max(1, options.MaxInFlight)) return StopKind.None;
        if (options.SlotCap is { } cap2 && ConfirmedCommands + inFlight.Count >= cap2) return StopKind.None;

        // 有在途時先扣掉它們再比保留格；保留格不知道就等在途落地（逐件確認）。
        if (inFlight.Count > 0 && (options.ReserveSlots is not { } reserve || freeSlots() - inFlight.Count <= reserve))
            return StopKind.None;

        // 沒送出任何指令的結果（已取夠、已經沒有、獨占、只在水晶頁）不占節奏，同一步接著看下一款。
        for (var tries = 0; tries < MaxCandidatesPerStep; tries++)
        {
            if (!TryTakeNext(out var itemId))
                return inFlight.Count == 0 ? StopKind.Done : StopKind.None;

            var outcome = TryFire(now, itemId, readQty, fire);
            if (outcome != Outcome.NothingSent) return outcome == Outcome.Stop ? RequestStop(pendingStopCandidate) : StopKind.None;
        }

        return StopKind.None;
    }

    /// <summary>一步最多看幾款沒送出指令的（只是防呆上限）。</summary>
    private const int MaxCandidatesPerStep = 16;

    private enum Outcome
    {
        NothingSent = 0,
        Paced,
        Stop,
    }

    private StopKind pendingStopCandidate;

    private Outcome TryFire(long now, uint itemId, Func<uint, int> readQty, Func<uint, (bool Ok, int Result)> fire)
    {
        if (RemainingTarget(itemId) == 0)
        {
            unavailableStreak = 0;
            return Outcome.NothingSent;
        }

        // 送出前讀一次當基準；讀不到就不送（沒有基準就無法確認）。
        var before = readQty(itemId);
        if (before < 0)
        {
            again.Insert(0, itemId);
            MarkFired(now);
            return ++unavailableStreak >= MaxUnavailableStreak ? StopWith(StopKind.Unavailable) : Outcome.Paced;
        }

        if (before == 0)
        {
            // 讀得到而且確定沒有了：連續「讀不到」要歸零，否則幾款剛好拿完會被累加成讀不到而整輪停掉。
            unavailableStreak = 0;
            return Outcome.NothingSent;
        }

        var (ok, result) = fire(itemId);
        if (!ok)
        {
            MarkFired(now);
            again.Insert(0, itemId);
            return StopWith(StopKind.ProviderGone);
        }

        if (result > 0)
        {
            MarkFired(now);
            unavailableStreak = 0;
            inFlightStreak.Remove(itemId);
            CommandsFired++;
            CommandedQuantity += result;
            inFlight[itemId] = new InFlight(before, now);
            return Outcome.Paced;
        }

        switch (result)
        {
            case ResultNotPresent:
                unavailableStreak = 0;
                return Outcome.NothingSent;

            case ResultCommandInFlight:
                // 東西還在，只是提供端認為那幾格還在飛：排到後面、隔一個間隔再試，不要原地重送。
                MarkFired(now);
                unavailableStreak = 0;
                var streak = inFlightStreak.GetValueOrDefault(itemId) + 1;
                inFlightStreak[itemId] = streak;
                if (streak >= MaxInFlightStreak)
                {
                    Log?.Invoke($"道具 {itemId} 連續 {streak} 次回報「指令還在飛」，跳過這一款。");
                    SkippedOther++;
                }
                else
                {
                    again.Add(itemId);
                }

                return Outcome.Paced;

            case ResultRetainerUnavailable:
                MarkFired(now);
                again.Insert(0, itemId);
                return ++unavailableStreak >= MaxUnavailableStreak ? StopWith(StopKind.Unavailable) : Outcome.Paced;

            case ResultInventoryFull:
                MarkFired(now);
                again.Insert(0, itemId);
                return StopWith(StopKind.InventoryFull);

            case ResultBlockedUnique:
                unavailableStreak = 0;
                SkippedUnique++;
                return Outcome.NothingSent;

            case ResultInCrystals:
                unavailableStreak = 0;
                SkippedOther++;
                return Outcome.NothingSent;

            default:
                Log?.Invoke($"道具 {itemId} 拿到無法辨識的回傳值 {result}，跳過這一款。");
                SkippedOther++;
                return Outcome.NothingSent;
        }
    }

    private Outcome StopWith(StopKind kind)
    {
        pendingStopCandidate = kind;
        return Outcome.Stop;
    }

    /// <summary>不等了（停止、視窗關了、換人）：最後確認一次，還在途的全部記成未確認。</summary>
    /// <returns>記成未確認的發數。</returns>
    public int Abandon(long now, Func<uint, int> readQty)
    {
        ConfirmInFlight(now, readQty);
        var left = inFlight.Count;
        UnconfirmedCommands += left;
        inFlight.Clear();
        return left;
    }

    /// <summary>這一款還差幾件才到上限；沒有上限回 <see cref="int.MaxValue"/>，上限表裡沒有回 0（＝不要取）。</summary>
    /// <remarks>取回是整格送出，最後一格常會超過上限；刻意不拆格：拆格要另開數量對話框，是另一條路徑。</remarks>
    public int RemainingTarget(uint itemId)
    {
        if (options.Targets == null) return int.MaxValue;
        if (!options.Targets.TryGetValue(itemId, out var want)) return 0;

        var remaining = (long)want - retrievedPerItem.GetValueOrDefault(itemId);
        return (int)Math.Clamp(remaining, 0, int.MaxValue);
    }

    private StopKind RequestStop(StopKind kind)
    {
        if (pendingStop == StopKind.None) pendingStop = kind;
        return inFlight.Count == 0 ? pendingStop : StopKind.None;
    }

    private void MarkFired(long now)
    {
        hasFired = true;
        lastFireAt = now;
    }

    private void ConfirmInFlight(long now, Func<uint, int> readQty)
    {
        if (inFlight.Count == 0) return;

        List<uint>? resolved = null;
        foreach (var (itemId, entry) in inFlight)
        {
            var qty = readQty(itemId);
            if (qty >= 0 && qty < entry.QtyBefore)
            {
                var moved = entry.QtyBefore - qty;
                ConfirmedQuantity += moved;
                ConfirmedCommands++;
                retrievedPerItem[itemId] = retrievedPerItem.GetValueOrDefault(itemId) + moved;
                // 同一款可能還有下一疊：排回去，下一發會打到下一疊，直到提供端回 0。
                again.Add(itemId);
                (resolved ??= []).Add(itemId);
                continue;
            }

            if (now - entry.SentAt <= options.ConfirmTimeoutMs) continue;

            UnconfirmedCommands++;
            Log?.Invoke(
                $"道具 {itemId} 送出取回後 {options.ConfirmTimeoutMs}ms 內僱員存量沒有變化" +
                $"（送出前 {entry.QtyBefore}、現在 {(qty < 0 ? "讀不到" : qty.ToString())}），" +
                "當成伺服器沒有受理，跳過這一款。這一件不會計入已取回件數。");
            (resolved ??= []).Add(itemId);
        }

        if (resolved == null) return;
        foreach (var id in resolved) inFlight.Remove(id);
    }

    private bool TryTakeNext(out uint itemId)
    {
        for (var i = 0; i < again.Count; i++)
        {
            if (inFlight.ContainsKey(again[i])) continue;
            itemId = again[i];
            again.RemoveAt(i);
            return true;
        }

        while (planIndex < plan.Count)
        {
            itemId = plan[planIndex++];
            if (!inFlight.ContainsKey(itemId)) return true;
        }

        itemId = 0;
        return false;
    }
}
