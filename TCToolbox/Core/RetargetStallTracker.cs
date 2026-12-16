using System.Text;

namespace TCToolbox.Core;

/// <summary><see cref="Modules.AutoRetarget"/> 每一拍停在哪裡；每個早退條件各一個值，新增早退就要新增值與 <see cref="RetargetStallTracker.Label"/>。</summary>
internal enum RetargetGate : byte
{
    NoPlayer,
    SelfDead,
    NotSettled,
    OnlyInCombat,
    ForlornHeld,
    ForlornPicked,
    TargetHeld,
    DeadTargetHeld,
    AutoDutyYield,
    NoCandidate,
    Picked,
    ForbiddenSwapped,
}

/// <summary>
/// 「戰鬥中沒有活的目標、卻一直沒自動選中」的空窗追蹤（純邏輯，只記錄、不影響選擇），模組與離線探針共用。
/// 空窗＝連續的「戰鬥中、自己活著、拍開始時沒有活的目標」的拍；滿 <see cref="StallMs"/> 交出一次 <see cref="Step.WantStart"/>，
/// 呼叫端看範圍內有沒有敵人決定 <see cref="MarkLogged"/>（記一行）或 <see cref="Defer"/>（隔 <see cref="RecheckMs"/> 再問）；
/// 空窗結束時記過開始行的才交出 <see cref="Step.End"/>。非執行緒安全，只在框架執行緒用。
/// </summary>
internal sealed class RetargetStallTracker
{
    internal const long StallMs = 1_000;
    internal const long RecheckMs = 1_000;
    internal const int MaxGapsLoggedPerArea = 20;

    internal enum Step
    {
        None,
        WantStart,
        /// <summary>記過開始行的空窗結束：寫結束行。</summary>
        End,
        /// <summary>滿 <see cref="StallMs"/> 但範圍內一直沒有敵人：只進彙總。</summary>
        EndNothingNearby,
        /// <summary>本區已記滿 <see cref="MaxGapsLoggedPerArea"/> 段：只進彙總。</summary>
        EndOverCap,
    }

    private static readonly string[] Labels =
    [
        "沒有自己的角色（讀圖中）",
        "自己倒地",
        "忙碌閘門（讀圖／過場／任務事件旗標未熄滅滿 1 秒）",
        "設定只在戰鬥中生效、目前不在戰鬥",
        "迷失者優先：已選著迷失者",
        "迷失者優先：剛選中迷失者",
        "目前目標仍可選取（本模組當作有效目標）",
        "目前目標已倒下但仍可選取（本模組當作有效目標、不換）",
        "冒險者小隊路段讓給 AutoDuty",
        "範圍內沒有通過條件的敵人",
        "已送出選中、下一拍仍沒有目標",
        "目前目標被 BMR 標成不要打、已換",
    ];

    private readonly int[] gateTicks = new int[Labels.Length];
    private bool active;
    private bool logged;
    private bool deferred;
    private bool overCap;
    private int picks;
    private long startMs;
    private long nextCheckMs = ElapsedGate.Never;
    private uint area;
    private int gapsLoggedInArea;

    internal static string Label(RetargetGate gate) => Labels[(int)gate];

    /// <summary>最近一段（進行中或剛結束）的空窗長度。</summary>
    internal long LastGapMs { get; private set; }

    internal static bool IsPick(RetargetGate gate) =>
        gate is RetargetGate.Picked or RetargetGate.ForlornPicked or RetargetGate.ForbiddenSwapped;

    /// <param name="noLiveTarget">戰鬥中、自己活著、拍開始時沒有活的目標；這一拍有選中（<see cref="IsPick"/>）時忽略。</param>
    /// <param name="gate">這一拍停在哪裡；選中的拍不開新空窗，已開的空窗留到下一拍看到活目標才收。</param>
    internal Step Observe(long nowMs, uint areaId, bool noLiveTarget, RetargetGate gate)
    {
        if (areaId != area)
        {
            area = areaId;
            gapsLoggedInArea = 0;
        }

        if (IsPick(gate))
        {
            if (!active) return Step.None;
            gateTicks[(int)gate]++;
            picks++;
            LastGapMs = nowMs - startMs;
            // 第一次選中後下一拍就會收；連選兩次還沒收＝遊戲沒採用，算卡住。
            return picks >= 2 ? WantStartIfDue(nowMs) : Step.None;
        }

        if (!noLiveTarget)
        {
            if (!active) return Step.None;
            active = false;
            LastGapMs = nowMs - startMs;
            if (logged) return Step.End;
            if (overCap) return Step.EndOverCap;
            return deferred ? Step.EndNothingNearby : Step.None;
        }

        if (!active)
        {
            active = true;
            logged = deferred = overCap = false;
            picks = 0;
            startMs = nowMs;
            nextCheckMs = ElapsedGate.Never;
            System.Array.Clear(gateTicks);
        }

        gateTicks[(int)gate]++;
        LastGapMs = nowMs - startMs;
        return WantStartIfDue(nowMs);
    }

    private Step WantStartIfDue(long nowMs)
    {
        if (logged || overCap || nowMs - startMs < StallMs) return Step.None;
        if (nextCheckMs != ElapsedGate.Never && nowMs < nextCheckMs) return Step.None;
        if (gapsLoggedInArea >= MaxGapsLoggedPerArea)
        {
            overCap = true;
            return Step.None;
        }
        return Step.WantStart;
    }

    internal void MarkLogged()
    {
        logged = true;
        gapsLoggedInArea++;
    }

    internal void Defer(long nowMs)
    {
        deferred = true;
        nextCheckMs = nowMs + RecheckMs;
    }

    internal void Reset()
    {
        active = logged = deferred = overCap = false;
        LastGapMs = 0;
    }

    /// <summary>空窗裡每個閘門擋了幾拍、送出選中幾次；只在要寫結束行時呼叫。</summary>
    internal string DescribeTicks()
    {
        var sb = new StringBuilder();
        for (var i = 0; i < gateTicks.Length; i++)
        {
            if (gateTicks[i] == 0) continue;
            if (sb.Length > 0) sb.Append('、');
            sb.Append(Labels[i]).Append(' ').Append(gateTicks[i]).Append(" 拍");
        }
        return sb.Length == 0 ? "（無）" : sb.ToString();
    }
}

/// <summary>一隻候選敵人在各過濾條件上的事實；<c>null</c>＝這一拍沒問（判斷函式解不到、清單沒讀）。</summary>
internal readonly record struct RetargetCandidateFacts(
    bool Targetable,
    bool InRange3D,
    bool Hostile,
    bool Forlorn,
    bool? GameSaysEnemy,
    bool? BmrForbidden);

/// <summary>
/// 水平範圍內、敵方種類、活著的戰鬥 NPC 逐隻統計：各條件分開數（一隻可同時落在多個）。
/// <see cref="Passing"/> 照 <c>AutoRetarget.FindNearest</c> 的條件順序；改了那邊要同步改這裡。
/// </summary>
internal struct RetargetCandidateTally
{
    internal int Total;
    internal int Untargetable;
    internal int OutOfRange3D;
    internal int NotHostile;
    internal int Asked;
    internal int GameEnemy;
    internal int Forbidden;
    internal int ForbiddenUnknown;
    internal int Passing;

    internal static bool Passes(in RetargetCandidateFacts f, bool isPvp) =>
        f.Targetable && f.InRange3D &&
        (f.Forlorn || f.Hostile) &&
        (f.Forlorn || isPvp || f.GameSaysEnemy == true) &&
        f.BmrForbidden != true;

    internal void Add(in RetargetCandidateFacts f, bool isPvp)
    {
        Total++;
        if (!f.Targetable) Untargetable++;
        if (!f.InRange3D) OutOfRange3D++;
        if (!f.Hostile) NotHostile++;
        if (f.GameSaysEnemy is { } enemy)
        {
            Asked++;
            if (enemy) GameEnemy++;
        }
        if (f.BmrForbidden == true) Forbidden++;
        else if (f.BmrForbidden == null) ForbiddenUnknown++;
        if (Passes(f, isPvp)) Passing++;
    }
}
