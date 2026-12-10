using System;
using System.Collections.Generic;

namespace TCToolbox.Core;

/// <summary>「僱員：批次取回」整輪的狀態機：依序開每一位僱員的道具欄、取回、換下一位。</summary>
/// <remarks>
/// 本檔只有純邏輯：IPC 與讀遊戲狀態都在呼叫端，這裡只吃觀察值、吐下一個動作，離線探針直接編這個檔。
/// 兩種模式：
/// <see cref="Mode.BellSession"/>＝整輪只開一次傳喚鈴，每位僱員都是「從清單選他→開道具欄→取回」，下一位的開啟
/// 由 AutoRetainer 先回到清單；整輪結束才關鈴。<see cref="Mode.Legacy"/>＝舊版 AutoRetainer：每位都開鈴、關鈴。
/// 契約：每一段都有上限；AutoRetainer 手上的步驟結束（不忙）而畫面不是預期的樣子＝那一段失敗，立刻停，
/// 不等到上限；停止原因一律寫出停在哪一位、哪一步。
/// </remarks>
public sealed class RetainerRoundFlow
{
    public enum Mode
    {
        BellSession = 0,
        Legacy = 1,
    }

    /// <summary>零值是合法起點。</summary>
    public enum Phase
    {
        Opening = 0,
        WaitingOpen,
        Retrieving,
        Closing,
        WaitingClose,
        Finished,
    }

    public enum Command
    {
        None = 0,

        /// <summary>請 AutoRetainer 開 <see cref="CurrentName"/> 的道具欄，結果交給 <see cref="OnOpenResult"/>。</summary>
        EnqueueOpen,

        /// <summary>道具欄開好了：啟動單一僱員取回，結果交給 <see cref="OnRunStarted"/>。</summary>
        StartRun,

        /// <summary>請 AutoRetainer 關鈴（舊模式：關這一位的視窗），結果交給 <see cref="OnCloseResult"/>。</summary>
        EnqueueClose,

        /// <summary>整輪結束，原因在 <see cref="Decision.Text"/>。</summary>
        Finish,
    }

    public readonly record struct Decision(Command Command, string Text = "", bool Failed = false);

    /// <summary>這一幀看到的狀態（呼叫端從遊戲與 IPC 抄來的純量）。</summary>
    /// <param name="OpenRetainerId">目前開著的僱員；0＝讀不到。</param>
    /// <param name="SchedulerOn">AutoRetainer 自己的排程／多角色模式開著。</param>
    /// <param name="CapReached">「可上市場」的整輪上限已經取滿。</param>
    public readonly record struct Observation(
        long Now, bool ArBusy, bool InventoryOpen, ulong OpenRetainerId, bool BellOccupied, bool RunActive, bool SchedulerOn, bool CapReached);

    // AutoRetainer 新端點的結果碼（逐字對齊 RetainerBellRound）。
    public const int OpenRefusedPlayerUnavailable = -1;
    public const int OpenRefusedBusy = -2;
    public const int OpenRefusedNotARetainer = -3;
    public const int OpenRefusedNoBell = -4;
    public const int OpenRefusedNoName = -5;

    /// <summary>送出之後多久內「AutoRetainer 不忙」還不能當成它已經做完（排入與開始執行之間的空檔）。</summary>
    public const int SettleGraceMs = 1_000;

    /// <summary>等道具欄開好的上限（含走到傳喚鈴）。</summary>
    public const int OpenTimeoutMs = 180_000;

    /// <summary>等關鈴（舊模式：關視窗）的上限。</summary>
    public const int CloseTimeoutMs = 60_000;

    private readonly (string Name, ulong Id)[] queue;
    private string closingReason = "完成";

    public RetainerRoundFlow(Mode mode, IReadOnlyList<(string Name, ulong Id)> queue, long now)
    {
        FlowMode = mode;
        this.queue = [.. queue];
        PhaseSince = now;
    }

    public Mode FlowMode { get; }

    public Phase CurrentPhase { get; private set; }

    public long PhaseSince { get; private set; }

    public int Index { get; private set; }

    public int Count => queue.Length;

    public string CurrentName => Index < queue.Length ? queue[Index].Name : string.Empty;

    /// <summary>沒開成而跳過的僱員與原因（給逐位結果用）。</summary>
    public List<(string Name, string Why)> Skipped { get; } = [];

    /// <summary>這一步的白話描述（停止訊息與進度顯示用）。</summary>
    public string DescribePhase() => CurrentPhase switch
    {
        Phase.Opening => "準備開下一位的道具欄",
        Phase.WaitingOpen => FlowMode == Mode.BellSession ? "選僱員、開道具欄" : "走到傳喚鈴、開道具欄",
        Phase.Retrieving => "取回中",
        Phase.Closing => FlowMode == Mode.BellSession ? "準備關傳喚鈴" : "準備關掉僱員視窗",
        Phase.WaitingClose => FlowMode == Mode.BellSession ? "關傳喚鈴" : "等視窗關掉",
        _ => "已結束",
    };

    public Decision Next(in Observation o)
    {
        switch (CurrentPhase)
        {
            case Phase.Opening:
                if (o.CapReached) return BeginClose(o.Now, "已取到上限");
                if (Index >= queue.Length) return BeginClose(o.Now, "完成");
                if (o.ArBusy) return Fail("AutoRetainer 開始跑自己的作業");
                if (FlowMode == Mode.BellSession && o.SchedulerOn) return Fail("AutoRetainer 自己的排程或多角色模式被打開了");
                return new Decision(Command.EnqueueOpen);

            case Phase.WaitingOpen:
                if (!o.ArBusy && o.InventoryOpen)
                {
                    // 只記不擋：編號欄位在這個時機是否已更新沒有實機證據，擋錯會讓整輪每次都停在第一位。
                    return queue[Index].Id != 0 && o.OpenRetainerId != queue[Index].Id
                        ? new Decision(Command.StartRun, $"開著的僱員編號（{o.OpenRetainerId:X}）和預期（{queue[Index].Id:X}）不同，照樣取回開著的這一位")
                        : new Decision(Command.StartRun);
                }

                if (!o.ArBusy && o.Now - PhaseSince > SettleGraceMs)
                    return Fail("AutoRetainer 沒能把道具欄開好（它那邊的步驟逾時或被中斷）");
                if (o.Now - PhaseSince > OpenTimeoutMs) return Fail("等道具欄開好等太久");
                return default;

            case Phase.Retrieving:
                if (o.RunActive)
                    return o.ArBusy ? Fail("AutoRetainer 在取回途中開始跑自己的作業") : default;
                return AfterRetainer(o.Now);

            case Phase.Closing:
                return new Decision(Command.EnqueueClose);

            case Phase.WaitingClose:
                if (FlowMode == Mode.BellSession)
                {
                    if (!o.ArBusy && !o.BellOccupied) return Done(closingReason);
                    if (!o.ArBusy && o.Now - PhaseSince > SettleGraceMs)
                        return Fail("AutoRetainer 沒能關掉傳喚鈴（它那邊的步驟逾時或被中斷）");
                }
                else if (!o.ArBusy && !o.InventoryOpen)
                {
                    Index++;
                    SetPhase(Phase.Opening, o.Now);
                    return default;
                }

                if (o.Now - PhaseSince > CloseTimeoutMs)
                    return Fail(FlowMode == Mode.BellSession ? "等傳喚鈴關掉等太久" : "等僱員視窗關閉等太久");
                return default;

            default:
                return default;
        }
    }

    /// <summary>新模式：開道具欄端點的結果碼。</summary>
    public Decision OnOpenResult(int code, long now)
    {
        if (code >= 1)
        {
            SetPhase(Phase.WaitingOpen, now);
            return default;
        }

        if (code == OpenRefusedNotARetainer)
        {
            // 單一位的資料問題，不是整輪的問題：記下來換下一位。
            Skipped.Add((CurrentName, "AutoRetainer 說這不是目前角色的僱員，已跳過"));
            Index++;
            SetPhase(Phase.Opening, now);
            return default;
        }

        return Fail(code switch
        {
            OpenRefusedPlayerUnavailable => "AutoRetainer 說角色現在不能操作",
            OpenRefusedBusy => "AutoRetainer 正在忙別的事",
            OpenRefusedNoBell => "附近沒有構得到的傳喚鈴（或角色正在做別的事）",
            OpenRefusedNoName => "沒有僱員名稱",
            _ => $"AutoRetainer 回了無法辨識的結果 {code}",
        });
    }

    /// <summary>舊模式：開道具欄端點收下了沒有。</summary>
    public Decision OnLegacyOpenResult(bool accepted, long now)
    {
        if (!accepted) return Fail("AutoRetainer 不接受開啟道具欄（原因寫在它自己的記錄裡）");
        SetPhase(Phase.WaitingOpen, now);
        return default;
    }

    /// <summary>單一僱員取回有沒有真的開跑；沒開跑（這位身上沒有符合的東西）是正常結果，換下一位。</summary>
    public Decision OnRunStarted(bool started, long now)
    {
        if (started)
        {
            SetPhase(Phase.Retrieving, now);
            return default;
        }

        return AfterRetainer(now);
    }

    /// <summary>關鈴端點的結果：新模式 1＝排入、0＝沒有開著的鈴、負數＝拒絕；舊模式 1＝打得通。</summary>
    public Decision OnCloseResult(int code, long now)
    {
        if (code >= 1)
        {
            SetPhase(Phase.WaitingClose, now);
            return default;
        }

        if (FlowMode == Mode.BellSession && code == 0) return Done(closingReason);
        return Fail(FlowMode == Mode.BellSession ? "AutoRetainer 不接受關閉傳喚鈴" : "AutoRetainer 不再回應「關閉僱員視窗」的端點");
    }

    private Decision AfterRetainer(long now)
    {
        if (FlowMode == Mode.Legacy)
        {
            SetPhase(Phase.Closing, now);
            return default;
        }

        Index++;
        SetPhase(Phase.Opening, now);
        return default;
    }

    private Decision BeginClose(long now, string reason)
    {
        closingReason = reason;
        if (FlowMode == Mode.Legacy) return Done(reason);
        SetPhase(Phase.Closing, now);
        return default;
    }

    private Decision Fail(string why)
    {
        var at = $"停在第 {Math.Min(Index + 1, Math.Max(queue.Length, 1))}/{queue.Length} 位「{(CurrentName.Length > 0 ? CurrentName : "？")}」・{DescribePhase()}";
        CurrentPhase = Phase.Finished;
        return new Decision(Command.Finish, $"已停止：{why}（{at}）", Failed: true);
    }

    private Decision Done(string reason)
    {
        CurrentPhase = Phase.Finished;
        return new Decision(Command.Finish, reason);
    }

    private void SetPhase(Phase phase, long now)
    {
        CurrentPhase = phase;
        PhaseSince = now;
    }
}
