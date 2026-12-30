using System;
using System.Collections.Generic;

namespace TCToolbox.Core;

/// <summary>「僱員：批次取回」的指定數量模式：照清單逐項取回指定品質、指定件數，絕不多取。</summary>
/// <remarks>
/// 純邏輯（讀數量、看下一格、送指令都由 <see cref="IWorld"/> 提供），離線探針直接編這個檔。
/// 契約：
/// ① 一次只有一發在途；送出前預測 AutoRetainer 會取哪一格（它只取「第一個符合的格子」、只能整格），
///    那一格比剩餘量多就不送（跳過這一項），所以永遠不會多取。
/// ② 只有「僱員減少量」與「背包增加量」都等於那一格的件數才扣剩餘量；任一邊讀不到、對不上或逾時就停下，不扣、不重送。
/// ③ 送出前任一邊讀不到就停下（保守），不猜。
/// </remarks>
public sealed class RetainerQuotaRetrieve
{
    // 結果碼逐字對齊 AutoRetainer 的 RetainerRetrieve 常數（與 RetainerRetrievePipeline 相同）。
    public const int ResultNotPresent = 0;
    public const int ResultRetainerUnavailable = -1;
    public const int ResultCommandInFlight = -2;
    public const int ResultInventoryFull = -3;
    public const int ResultBlockedUnique = -4;
    public const int ResultInCrystals = -5;

    /// <summary>單輪最多送幾次指令（失控保險絲）。</summary>
    public const int MaxCommandsPerRun = 200;

    public enum SlotLookup
    {
        /// <summary>讀不到。零值刻意給這個：預設是「不知道」。</summary>
        Unreadable = 0,
        Found,
        NotPresent,
        OnlyInCrystals,
    }

    /// <summary>AutoRetainer 這次會取的那一格。</summary>
    public readonly record struct SlotPeek(SlotLookup Kind, int Quantity, bool IsHq);

    public interface IWorld
    {
        /// <summary>照 AutoRetainer 的走訪順序找第一個符合的格子（<paramref name="hqOnly"/>＝只看優質品）。</summary>
        SlotPeek PeekFirstSlot(uint itemId, bool hqOnly);

        /// <summary>僱員身上這款的件數（不分品質）；-1＝讀不到。</summary>
        int RetainerQuantity(uint itemId);

        /// <summary>玩家背包裡這款的件數（不分品質）；-1＝讀不到。</summary>
        int PlayerQuantity(uint itemId);

        /// <summary>送一發取回：(IPC 打得通嗎, 結果碼或那一格的件數)。</summary>
        (bool Ok, int Result) Fire(uint itemId, bool hqOnly);
    }

    public enum StopKind
    {
        /// <summary>還沒結束。</summary>
        None = 0,
        Done,
        Unreadable,
        Unconfirmed,
        Mismatch,
        InventoryFull,
        ProviderGone,
        CommandLimit,
    }

    /// <summary>清單的一項。<see cref="Remaining"/> 由本類別在確認後扣減。</summary>
    public sealed class Target
    {
        public required uint ItemId { get; init; }
        public required bool HqOnly { get; init; }
        public required bool NqOnly { get; init; }
        public required int Remaining { get; set; }
    }

    private sealed class InFlight
    {
        public required int TargetIndex;
        public required uint ItemId;
        public required int Expected;
        public required int RetainerBefore;
        public required int PlayerBefore;
        public required long SentAt;
        public required bool Unexpected;
        public long RetainerSeenAt;
        public long PlayerSeenAt;
    }

    private readonly IReadOnlyList<Target> targets;
    private readonly int fireGapMs;
    private readonly int confirmTimeoutMs;
    private readonly HashSet<int> skipped = [];
    private InFlight? inFlight;
    private bool hasFired;
    private long lastFireAt;
    private StopKind stop;

    public RetainerQuotaRetrieve(IReadOnlyList<Target> targets, int fireGapMs, int confirmTimeoutMs)
    {
        this.targets = targets;
        this.fireGapMs = fireGapMs;
        this.confirmTimeoutMs = confirmTimeoutMs;
    }

    /// <summary>給記錄用的一行字（Information 級診斷）。</summary>
    public Action<string>? Log { get; init; }

    /// <summary>確認一筆之後呼叫（清單索引, 扣掉的件數），給呼叫端立刻存檔。</summary>
    public Action<int, int>? OnConfirmed { get; init; }

    public int CommandsFired { get; private set; }

    public int ConfirmedQuantity { get; private set; }

    public int ConfirmedCommands { get; private set; }

    public bool HasInFlight => inFlight != null;

    /// <summary>停下的原因（給摘要與聊天欄）。</summary>
    public string StopDetail { get; private set; } = string.Empty;

    /// <summary>跳過的項目與原因（清單索引, 原因）。</summary>
    public List<(int TargetIndex, string Why)> Skips { get; } = [];

    /// <summary>停在「不知道成功與否」的保守停止，呼叫端要在聊天欄說一次。</summary>
    public bool StoppedConservatively => stop is StopKind.Unreadable or StopKind.Unconfirmed or StopKind.Mismatch;

    public StopKind Step(long now, IWorld world)
    {
        if (stop != StopKind.None) return stop;

        if (inFlight != null)
        {
            Confirm(now, world, inFlight);
            return stop;
        }

        if (CommandsFired >= MaxCommandsPerRun) return Stop(StopKind.CommandLimit, $"達到單輪指令上限（{MaxCommandsPerRun} 次）");
        if (hasFired && now - lastFireAt < fireGapMs) return StopKind.None;

        for (var tries = 0; tries < 16; tries++)
        {
            var index = NextIndex();
            if (index < 0) return Stop(StopKind.Done, string.Empty);

            var target = targets[index];
            var retainerBefore = world.RetainerQuantity(target.ItemId);
            var playerBefore = world.PlayerQuantity(target.ItemId);
            if (retainerBefore < 0 || playerBefore < 0)
                return Stop(StopKind.Unreadable, $"讀不到{(retainerBefore < 0 ? "僱員" : "背包")}裡道具 {target.ItemId} 的數量，沒有送出");

            var peek = world.PeekFirstSlot(target.ItemId, target.HqOnly);
            switch (peek.Kind)
            {
                case SlotLookup.Found when peek.Quantity > 0:
                    break;
                case SlotLookup.NotPresent:
                    Skip(index, "這位僱員身上沒有");
                    continue;
                case SlotLookup.OnlyInCrystals:
                    Skip(index, "只在水晶頁（沒勾「連水晶頁一起取回」）");
                    continue;
                default:
                    return Stop(StopKind.Unreadable, $"讀不到僱員道具欄裡道具 {target.ItemId} 的格子，沒有送出");
            }

            if (target.NqOnly && peek.IsHq)
            {
                Skip(index, "這位僱員身上第一格是優質品，只取普通品時無法指定要哪一格");
                continue;
            }

            if (peek.Quantity > target.Remaining)
            {
                Skip(index, $"下一格有 {peek.Quantity} 件、只差 {target.Remaining} 件，整格取回會多取");
                continue;
            }

            var (ok, result) = world.Fire(target.ItemId, target.HqOnly);
            hasFired = true;
            lastFireAt = now;
            if (!ok) return Stop(StopKind.ProviderGone, "AutoRetainer 不再回應取回端點");

            if (result > 0)
            {
                CommandsFired++;
                var unexpected = result != peek.Quantity;
                if (unexpected)
                    Log?.Invoke($"道具 {target.ItemId} 預期取 {peek.Quantity} 件那一格，AutoRetainer 回報取的是 {result} 件；確認後停下。");
                inFlight = new InFlight
                {
                    TargetIndex = index,
                    ItemId = target.ItemId,
                    Expected = result,
                    RetainerBefore = retainerBefore,
                    PlayerBefore = playerBefore,
                    SentAt = now,
                    Unexpected = unexpected,
                };
                return StopKind.None;
            }

            switch (result)
            {
                case ResultNotPresent:
                    Skip(index, "AutoRetainer 說這位僱員身上沒有");
                    continue;
                case ResultRetainerUnavailable:
                    return Stop(StopKind.Unreadable, "AutoRetainer 讀不到僱員道具欄");
                case ResultCommandInFlight:
                    Skip(index, "AutoRetainer 說那一格的指令還在途");
                    continue;
                case ResultInventoryFull:
                    return Stop(StopKind.InventoryFull, "背包空格已到 AutoRetainer 的保留格數");
                case ResultBlockedUnique:
                    Skip(index, "獨占道具，身上已經有一個（遊戲永遠拒絕）");
                    continue;
                case ResultInCrystals:
                    Skip(index, "只在水晶頁（沒勾「連水晶頁一起取回」）");
                    continue;
                default:
                    Skip(index, $"AutoRetainer 回了無法辨識的值 {result}");
                    continue;
            }
        }

        return StopKind.None;
    }

    /// <summary>不等了（使用者停止、換人、視窗關了）：最後確認一次，還在途就記成未確認（不扣）。</summary>
    /// <returns>有一發沒能確認＝<see langword="true"/>（呼叫端要提醒使用者檢查）。</returns>
    public bool Abandon(long now, IWorld? world)
    {
        if (inFlight is { } f && world != null) Confirm(now, world, f);
        if (inFlight == null) return false;

        Log?.Invoke($"道具 {inFlight.ItemId} 停止時還在途，沒能確認，不扣剩餘量。");
        inFlight = null;
        return true;
    }

    private void Confirm(long now, IWorld world, InFlight f)
    {
        var retainer = world.RetainerQuantity(f.ItemId);
        var player = world.PlayerQuantity(f.ItemId);
        int? dropped = retainer >= 0 ? f.RetainerBefore - retainer : null;
        int? gained = player >= 0 ? player - f.PlayerBefore : null;

        if (dropped > 0 && f.RetainerSeenAt == 0) f.RetainerSeenAt = now;
        if (gained > 0 && f.PlayerSeenAt == 0) f.PlayerSeenAt = now;

        if (dropped == f.Expected && gained == f.Expected)
        {
            var target = targets[f.TargetIndex];
            var deduct = Math.Min(f.Expected, target.Remaining);
            target.Remaining -= deduct;
            ConfirmedQuantity += f.Expected;
            ConfirmedCommands++;
            inFlight = null;
            OnConfirmed?.Invoke(f.TargetIndex, deduct);
            Log?.Invoke(
                $"確認取回道具 {f.ItemId}×{f.Expected}：僱員減少在送出後 {f.RetainerSeenAt - f.SentAt}ms 看到、" +
                $"背包增加在 {f.PlayerSeenAt - f.SentAt}ms 看到；剩餘 {target.Remaining}。");
            if (f.Unexpected) Stop(StopKind.Mismatch, $"AutoRetainer 取的那一格和預期不同（道具 {f.ItemId}）");
            return;
        }

        var dropBad = dropped is { } d && (d < 0 || d > f.Expected);
        var gainBad = gained is { } g && (g < 0 || g > f.Expected);
        if (dropBad || gainBad)
        {
            inFlight = null;
            Stop(StopKind.Mismatch, $"道具 {f.ItemId} 的數量變化對不上：{DescribeDelta(f, dropped, gained)}，沒有扣剩餘量");
            return;
        }

        if (now - f.SentAt <= confirmTimeoutMs) return;

        inFlight = null;
        if (dropped is 0 && gained is 0)
            Stop(StopKind.Unconfirmed, $"道具 {f.ItemId} 送出後 {confirmTimeoutMs}ms 內兩邊都沒有變化（伺服器可能沒受理），沒有扣剩餘量");
        else
            Stop(StopKind.Mismatch, $"道具 {f.ItemId} 送出後 {confirmTimeoutMs}ms 內兩邊沒對上：{DescribeDelta(f, dropped, gained)}，沒有扣剩餘量");
    }

    private static string DescribeDelta(InFlight f, int? dropped, int? gained) =>
        $"預期 {f.Expected} 件，僱員減少 {(dropped is { } d ? d.ToString() : "讀不到")}、背包增加 {(gained is { } g ? g.ToString() : "讀不到")}";

    private int NextIndex()
    {
        for (var i = 0; i < targets.Count; i++)
        {
            if (targets[i].Remaining > 0 && !skipped.Contains(i)) return i;
        }

        return -1;
    }

    private void Skip(int index, string why)
    {
        skipped.Add(index);
        Skips.Add((index, why));
        Log?.Invoke($"跳過道具 {targets[index].ItemId}：{why}");
    }

    private StopKind Stop(StopKind kind, string detail)
    {
        if (stop == StopKind.None)
        {
            stop = kind;
            StopDetail = detail;
        }

        return stop;
    }
}
