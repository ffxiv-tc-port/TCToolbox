using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Interface.Utility.Raii;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using TCToolbox.Core;
using static TCToolbox.Core.BingoAutoDutyRules;

namespace TCToolbox.Modules;

/// <summary>
/// 「用 AutoDuty 跑這格」（<see cref="WeeklyBingoAdvisorConfig.RunWithAutoDuty"/>，預設關）：
/// 「下一個印花貼哪一格」表多一欄，按一下就請 AutoDuty 用劇情輔助器或解除限制單人跑那個副本一輪。
/// </summary>
/// <remarks>
/// 🔴 按鈕只記下目標（<see cref="pendingAutoDutyRun"/>），IPC 在下一次 <c>Framework.Update</c> 才打；Draw 只讀快照。
/// 🔴 模式、解除限制、輪數一律走 AutoDuty 的暫時覆寫層；端點不在或拒收就不跑，<b>刻意不退回 <c>SetConfig</c></b>
/// （那會永久改掉使用者的 AutoDuty 設定）。
/// 📌 覆寫是全域的（任何外掛 Pop 都會清掉），所以輪數另外用 <c>Run</c> 的參數給，不靠被覆寫的 <c>LoopTimes</c>。
/// 🔴 每按一次只跑一輪；刻意不串下一格（AutoDuty 停下來時不會自動開別格）。任務搜尋器與確認框只由 AutoDuty 按。
/// 🔴 開跑後有看門狗（<see cref="WatchAutoDutyRun"/>）：限時內沒進入排隊或副本就請 AutoDuty 停下，由它自己還原暫時設定。
/// </remarks>
public sealed unsafe partial class WeeklyBingoAdvisor
{
    /// <summary>每按一次只跑一輪。</summary>
    private const int AutoDutyLoops = 1;

    /// <summary>不做 AutoDuty 的開跑前／輪間／結束後動作（修裝、回旅館、結束指令等）：按一次只跑那一趟。</summary>
    private const bool AutoDutyBareMode = true;

    /// <summary>AutoDuty 的狀態多久問一次（只在選項與面板都開著時問）。</summary>
    private const int AutoDutyPollMs = 1_000;

    /// <summary>上一次按下去的結果在面板上留多久。</summary>
    private const long AutoDutyResultShowMs = 60_000;

    /// <summary>開跑後多久還沒進入排隊或副本就請 AutoDuty 停下。正常報名幾秒內就會進排隊。</summary>
    private const long RunWatchTimeoutMs = 45_000;

    /// <summary>看門狗多久看一次（問一次 AutoDuty 停了沒）。</summary>
    private const long RunWatchCheckMs = 500;

    private const string AutoDutyPollKey = "WeeklyBingoAdvisor-AutoDutyPoll";

    private const string AutoDutyBlockedLogKey = "WeeklyBingoAdvisor-AutoDutyBlocked";

    private const int AutoDutyBlockedLogMs = 600_000;

    private const string SupportRunTooltip =
        "用 NPC 隊友進去，不排任務搜尋器、不和路人組隊；每按一次只跑一次。\n"
        + "模式與輪數是暫時設定，AutoDuty 停下來就恢復你自己的設定；"
        + "也不做 AutoDuty 的開跑前／輪間／結束後動作（修裝、回旅店、結束指令等）。\n"
        + "副本要已經解鎖、平均品級要夠，否則 AutoDuty 會停在劇情輔助器視窗；45 秒內沒進入副本會自動請 AutoDuty 停下。\n"
        + "⚠ 天書承不承認劇情輔助器通關，遊戲資料裡查不到："
        + "跑完聊天欄沒出現「完成了天書奇談中指定的任務」就是不算，請改用任務搜尋器。";

    private const string UnsyncRunTooltip =
        "一個人用任務搜尋器的「解除限制」報名（不同步等級），由 AutoDuty 選副本、按參加、按出發；每按一次只跑一次。\n"
        + "模式與輪數是暫時設定，AutoDuty 停下來就恢復你自己的設定；"
        + "也不做 AutoDuty 的開跑前／輪間／結束後動作（修裝、回旅店、結束指令等）。\n"
        + "45 秒內沒進入排隊或副本（例如任務搜尋器一直選不到這個副本）會自動請 AutoDuty 停下，並在聊天欄說一聲。\n"
        + "⚠ 只有不是現行資料片的副本才有按鈕：現行資料片解除限制通關不算天書。"
        + "跑完聊天欄沒出現「完成了天書奇談中指定的任務」就是不算。";

    private const string AutoDutyConfigTooltip =
        "開啟後，「下一個印花貼哪一格」表多一欄 AutoDuty。\n"
        + "能掛機的格子會出現「跑一輪」按鈕：這一格對得到副本（不是輪盤）、還沒完成、AutoDuty 有路徑檔、AutoDuty 目前停著，"
        + "而且那個副本有劇情輔助器，或能解除限制（不是現行資料片、允許人數不足）。\n"
        + "兩種都能跑時主按鈕用解除限制，下面另有一顆劇情輔助器。\n"
        + "「51-59級迷宮」「德爾塔幻境1-4」這類一格對到好幾個副本的，會在裡面挑 AutoDuty 有路徑檔、"
        + "目前職業等級進得去的裡面平均品級要求最低的（同分挑等級低的），按鈕下面寫出挑的是哪個。\n"
        + "沒有按鈕的格子標出「要排真人」「要排真人（24 人）」或「可掛機（現在不能按）」。\n"
        + "不在副本裡、沒在排隊、不在小隊裡、也沒有別的自動化在動時才會開跑；"
        + "開跑後 45 秒內沒進入排隊或副本就請 AutoDuty 停下。\n"
        + "模式與輪數只是暫時設定，AutoDuty 停下來就恢復你自己的設定；"
        + "AutoDuty 版本太舊、不支援暫時設定時就不跑，不會去改你的 AutoDuty 設定。\n"
        + "⚠ 天書承不承認劇情輔助器通關，遊戲資料裡查不到："
        + "跑完聊天欄沒出現「完成了天書奇談中指定的任務」就是不算。";

    private static readonly Vector4 AutoDutyWarnColor = new(1f, 0.8f, 0.35f, 1f);

    /// <summary>按鈕按下去時記下的目標（下一次 Update 才執行）。FromBand＝從一格的多個副本裡挑出來的。</summary>
    private readonly record struct PendingAutoDutyRun(int Slot, uint CfcId, string Name, bool FromBand, RunMethod Method);

    /// <summary>
    /// 某一格某種跑法上一次輪詢的判定。Blocker 不是空字串＝按鈕在，但現在不能按；CfcId／Name＝按下去會跑的副本；
    /// Reason＝不給按鈕的原因；PickNote 不是空字串＝一格多副本，內容是挑選說明。
    /// </summary>
    private readonly record struct MethodState(
        RunButtonVerdict Verdict, string Blocker, uint CfcId, string Name, string Reason, string PickNote);

    private readonly record struct AutoDutyRowState(MethodState Unsync, MethodState Support, AfkClass Afk);

    /// <summary>看門狗在看的那一趟。</summary>
    private readonly record struct RunWatch(int Slot, string Name, uint Territory, RunMethod Method);

    // ── 以下欄位只在遊戲主執行緒讀寫（Framework.Update 與 ImGui 的 Draw）──

    private PendingAutoDutyRun? pendingAutoDutyRun;

    /// <summary>這次啟用之後問過 AutoDuty 沒有。</summary>
    private bool autoDutyPolled;

    private AutoDutyState autoDutyState;

    /// <summary>格子編號 → 上一次輪詢的判定。整份換掉，不就地改。</summary>
    private IReadOnlyDictionary<int, AutoDutyRowState> autoDutyRows = new Dictionary<int, AutoDutyRowState>();

    private string autoDutyResult = string.Empty;

    private bool autoDutyResultIsError;

    private long autoDutyResultAt;

    private RunWatch? runWatch;

    private long runWatchStartedAt = ElapsedGate.Never;

    private long runWatchCheckedAt = ElapsedGate.Never;

    private void ResetAutoDuty()
    {
        pendingAutoDutyRun = null;
        autoDutyPolled = false;
        autoDutyState = AutoDutyState.Unknown;
        autoDutyRows = new Dictionary<int, AutoDutyRowState>();
        autoDutyResult = string.Empty;
        autoDutyResultIsError = false;
        autoDutyResultAt = 0;
        ClearRunWatch();
        Throttle.Reset(AutoDutyPollKey);
    }

    private void ClearRunWatch()
    {
        runWatch = null;
        runWatchStartedAt = ElapsedGate.Never;
        runWatchCheckedAt = ElapsedGate.Never;
    }

    private static string MethodName(RunMethod method) => method == RunMethod.Unsync ? "解除限制單人" : "劇情輔助器";

    /// <summary>執行上一幀按下的「跑一輪」。只在 <c>Framework.Update</c> 呼叫。</summary>
    private void RunPendingAutoDuty()
    {
        if (pendingAutoDutyRun is not { } run) return;
        pendingAutoDutyRun = null;

        uint territory = 0;
        string mode;
        bool started;
        string outcome;
        try
        {
            started = TryStartAutoDutyRun(run, out territory, out mode, out outcome);
        }
        catch (Exception ex)
        {
            started = false;
            mode = "?";
            outcome = $"發生例外：{ex.Message}";
            Svc.Log.Information($"[{InternalName}] 請 AutoDuty 開跑時發生例外：{ex}");
        }

        // 要使用者回報的診斷：「按了之後 AutoDuty 為什麼沒動」只能從這一行回推。
        Svc.Log.Information(
            $"[{InternalName}] 用 AutoDuty 跑天書第 {run.Slot + 1} 格「{run.Name}」"
            + $"（CFC {run.CfcId}／區域 {territory}{(run.FromBand ? "，從多個副本裡挑出" : string.Empty)}，"
            + $"{MethodName(run.Method)}（模式 {mode}）、{AutoDutyLoops} 輪、不做前後動作）："
            + $"{(started ? "已開跑" : "沒有開跑")}。{outcome}");

        autoDutyResult = started
            ? $"已請 AutoDuty 用{MethodName(run.Method)}跑「{run.Name}」一輪。{outcome}"
            : $"沒有開跑「{run.Name}」：{outcome}";
        autoDutyResultIsError = !started;
        autoDutyResultAt = Environment.TickCount64;

        if (started)
        {
            runWatch = new RunWatch(run.Slot, run.Name, territory, run.Method);
            runWatchStartedAt = Environment.TickCount64;
            runWatchCheckedAt = ElapsedGate.Never;
            Svc.Chat.Print($"[TC Toolbox] {autoDutyResult}");
        }
        else
        {
            Svc.Chat.PrintError($"[TC Toolbox] {autoDutyResult}");
        }

        Throttle.Reset(AutoDutyPollKey);
    }

    /// <summary>全部重新檢查一遍，都過了才暫時覆寫設定並請 AutoDuty 跑一輪。</summary>
    /// <returns>AutoDuty 真的開跑了才回 <see langword="true"/>；<paramref name="outcome"/> 是原因或補充說明。</returns>
    private bool TryStartAutoDutyRun(PendingAutoDutyRun run, out uint territory, out string mode, out string outcome)
    {
        mode = run.Method == RunMethod.Support ? "Support" : DutySupportData.GetUnsyncDutyMode(run.CfcId) ?? "?";
        if (!TryCheckAutoDutyTarget(run, out territory, out outcome)) return false;

        var blocker = DescribeAutoDutyBlocker(run.CfcId, run.Method);
        if (blocker.Length > 0)
        {
            outcome = $"現在不能開跑：{blocker}。";
            return false;
        }

        if (!AutoDutyIpc.TryIsStopped(out var stopped))
        {
            outcome = Describe(RunButtonVerdict.AutoDutyUnavailable);
            return false;
        }

        if (!stopped)
        {
            outcome = Describe(RunButtonVerdict.AutoDutyRunning);
            return false;
        }

        if (!AutoDutyIpc.TryContentHasPath(territory, out var hasPath))
        {
            outcome = Describe(RunButtonVerdict.PathUnknown);
            return false;
        }

        if (!hasPath)
        {
            outcome = Describe(RunButtonVerdict.NoPath);
            return false;
        }

        var overrides = BuildOverrides(run.Method, DutySupportData.GetUnsyncDutyMode(run.CfcId), AutoDutyLoops);
        if (overrides == null)
        {
            outcome = DescribeFor(run.Method, RunButtonVerdict.NoDutySupport);
            return false;
        }

        var pushed = AutoDutyIpc.PushOverrides(overrides);
        if (pushed != AutoDutyIpc.OverrideResult.Accepted)
        {
            outcome = pushed == AutoDutyIpc.OverrideResult.Rejected
                ? "AutoDuty 版本不支援暫時設定（它拒收了這組設定，原因在 AutoDuty 的 log），請更新或手動跑。"
                : "AutoDuty 版本不支援暫時設定，請更新或手動跑。";
            return false;
        }

        var runOk = AutoDutyIpc.TryRun(territory, AutoDutyLoops, AutoDutyBareMode, out var runError);

        // AutoDuty 在框架執行緒上就地執行 Run：回來時還停著＝沒開始，也就等不到它停止時自己的還原。
        // 問不到就不還原：還原是全域的，萬一它其實在跑，模式會退回使用者自己的（可能是一般模式）。
        if (!AutoDutyIpc.TryIsStopped(out var stillStopped))
        {
            outcome = "已把指令交給 AutoDuty，但之後問不到它有沒有開跑，請看 AutoDuty 的視窗。";
            return false;
        }

        if (stillStopped)
        {
            AutoDutyIpc.PopOverrides();
            outcome = runOk ? "AutoDuty 收下指令但沒有開跑（原因在 AutoDuty 的 log）。" : $"AutoDuty 沒有開跑：{runError}。";
            return false;
        }

        outcome = runOk ? string.Empty : $"（AutoDuty 回報了例外，但已經開跑：{runError}）";
        return true;
    }

    /// <summary>這一格還是不是按下去時的那個副本、那個副本還能不能用這種跑法。</summary>
    private bool TryCheckAutoDutyTarget(PendingAutoDutyRun run, out uint territory, out string reason)
    {
        territory = 0;

        if (!Config.RunWithAutoDuty)
        {
            reason = Describe(RunButtonVerdict.OptionOff);
            return false;
        }

        var playerState = PlayerState.Instance();
        if (playerState == null || !playerState->HasWeeklyBingoJournal)
        {
            reason = "讀不到天書。";
            return false;
        }

        if (playerState->GetWeeklyBingoTaskStatus(run.Slot) != PlayerState.WeeklyBingoTaskStatus.Open)
        {
            reason = Describe(RunButtonVerdict.AlreadyDone);
            return false;
        }

        var orderRowId = (uint)playerState->WeeklyBingoOrderData[run.Slot];
        if (!CellStillAccepts(orderRowId, run.CfcId))
        {
            reason = run.FromBand
                ? $"這一格已經不包含「{run.Name}」了，請看過面板再按一次。"
                : "這一格對應的副本和按下去時不一樣了，請看過面板再按一次。";
            return false;
        }

        var eligible = run.Method == RunMethod.Unsync
            ? DutySupportData.IsUnsyncCandidate(run.CfcId)
            : DutySupportData.HasSupportMode(run.CfcId);
        if (!eligible)
        {
            reason = DescribeFor(run.Method, RunButtonVerdict.NoDutySupport);
            return false;
        }

        territory = DutySupportData.GetTerritoryType(run.CfcId);
        if (territory == 0)
        {
            reason = "查不到這個副本在哪個區域。";
            return false;
        }

        reason = string.Empty;
        return true;
    }

    /// <summary>
    /// 這一格現在還算不算數：多副本格要求副本仍在符合的清單裡，單一副本格要求解析結果仍是同一個副本。
    /// 多副本格不要求它仍是「挑中的那個」——其餘各項另外針對這個副本重檢。
    /// </summary>
    private static bool CellStillAccepts(uint orderRowId, uint cfcId)
    {
        if (orderRowId == 0) return false;

        var candidates = WeeklyBingoDutyResolver.GetCandidates(orderRowId);
        if (candidates.Count > 0) return candidates.Contains(cfcId);

        var target = WeeklyBingoDutyResolver.Resolve(orderRowId);
        return target.Kind == BingoTargetKind.Duty && target.Id == cfcId;
    }

    /// <summary>
    /// 看門狗：開跑後每 <see cref="RunWatchCheckMs"/> 看一次，限時內沒進入排隊或副本就請 AutoDuty 停下。
    /// 只在 <c>Framework.Update</c> 呼叫；面板關著也照看。
    /// </summary>
    /// <remarks>
    /// 失敗形狀是「任務搜尋器選不到副本就清除重選、一直循環」，AutoDuty 自己不會停。
    /// 停下之後由 AutoDuty 自己還原暫時設定（它停止時一律還原），這裡刻意不另外 Pop。
    /// </remarks>
    private void WatchAutoDutyRun()
    {
        if (runWatch is not { } watch) return;

        var now = Environment.TickCount64;
        if (!ElapsedGate.Due(now, runWatchCheckedAt, RunWatchCheckMs)) return;
        runWatchCheckedAt = now;

        try
        {
            var state = !AutoDutyIpc.TryIsStopped(out var stopped)
                ? AutoDutyState.Unknown
                : stopped ? AutoDutyState.Stopped : AutoDutyState.Running;
            var reached = Svc.Condition[ConditionFlag.InDutyQueue]
                          || Svc.Condition[ConditionFlag.WaitingForDutyFinder]
                          || Svc.Condition[ConditionFlag.BoundByDuty]
                          || Svc.Condition[ConditionFlag.BoundByDuty56]
                          || Svc.Condition[ConditionFlag.BoundByDuty95]
                          || Svc.ClientState.TerritoryType == watch.Territory;
            var betweenAreas = Svc.Condition[ConditionFlag.BetweenAreas] || Svc.Condition[ConditionFlag.BetweenAreas51];

            var verdict = EvaluateWatchdog(now, runWatchStartedAt, RunWatchTimeoutMs, state, reached, betweenAreas);
            if (verdict is WatchdogVerdict.Idle or WatchdogVerdict.Waiting) return;

            var seconds = (now - runWatchStartedAt) / 1000;
            ClearRunWatch();
            ReportWatchVerdict(watch, verdict, seconds);
        }
        catch (Exception ex)
        {
            ClearRunWatch();
            Svc.Log.Information($"[{InternalName}] 看門狗檢查時發生例外，不再看這一趟：{ex}");
        }
    }

    private void ReportWatchVerdict(RunWatch watch, WatchdogVerdict verdict, long seconds)
    {
        var head = $"用{MethodName(watch.Method)}跑「{watch.Name}」";
        switch (verdict)
        {
            case WatchdogVerdict.Reached:
                Svc.Log.Information($"[{InternalName}] 看門狗：{head}，{seconds} 秒內進入排隊或副本，交給 AutoDuty。");
                return;

            case WatchdogVerdict.AutoDutyStopped:
                Svc.Log.Information($"[{InternalName}] 看門狗：{head}，{seconds} 秒時 AutoDuty 在進入排隊或副本之前就停了。");
                Svc.Chat.Print($"[TC Toolbox] {head}：AutoDuty 在進入排隊或副本之前就停下來了"
                               + "（你按了停止，或它自己放棄；原因在 AutoDuty 的 log）。");
                return;

            case WatchdogVerdict.AutoDutyLost:
                Svc.Log.Information($"[{InternalName}] 看門狗：{head}，{seconds} 秒時問不到 AutoDuty 了，不再看。");
                Svc.Chat.PrintError($"[TC Toolbox] {head}：問不到 AutoDuty 了（被卸載或版本換了），請自己確認它有沒有停。");
                return;

            case WatchdogVerdict.TimedOut:
                var stopSent = AutoDutyIpc.TryStop();
                var nowStopped = AutoDutyIpc.TryIsStopped(out var s) && s;
                Svc.Log.Information(
                    $"[{InternalName}] 看門狗：{head}，{RunWatchTimeoutMs / 1000} 秒內沒進入排隊或副本，"
                    + $"請 AutoDuty 停下：{(stopSent ? "已送出" : "打不通")}，之後{(nowStopped ? "已停" : "還沒停或問不到")}。");
                Svc.Chat.PrintError(nowStopped
                    ? $"[TC Toolbox] {head}：{RunWatchTimeoutMs / 1000} 秒內沒進入排隊或副本，已經請 AutoDuty 停下"
                      + "（暫時設定隨之還原）。可能是任務搜尋器選不到這個副本或報名被擋，原因在 AutoDuty 的 log；請改按「開啟」自己報名。"
                    : $"[TC Toolbox] {head}：{RunWatchTimeoutMs / 1000} 秒內沒進入排隊或副本，想請 AutoDuty 停下但沒停成，請手動按 AutoDuty 的停止。");
                return;
        }
    }

    /// <summary>現在不能開跑的原因；可以開跑時回空字串。只在框架執行緒呼叫。</summary>
    private static string DescribeAutoDutyBlocker(uint cfcId, RunMethod method)
    {
        var shared = DescribeSharedAutoDutyBlocker(method);
        return shared.Length > 0 ? shared : DescribeJobBlocker(cfcId, method);
    }

    /// <summary>與哪一格無關的原因：角色在忙、已經在副本裡或在排隊、在小隊裡、別的自動化在動。</summary>
    private static string DescribeSharedAutoDutyBlocker(RunMethod method)
    {
        if (AutomationGate.TryGetBusyReason(out var busy)) return busy;

        if (Svc.Condition[ConditionFlag.BoundByDuty56] || Svc.Condition[ConditionFlag.BoundByDuty95]) return "副本中";

        if (Svc.Condition[ConditionFlag.InDutyQueue] || Svc.Condition[ConditionFlag.WaitingForDutyFinder])
            return "正在申請參加任務";

        // 與 AutoDuty 自己介面上的判準相同：劇情輔助器只能一個人進去；解除限制這裡只做單人。
        if (Svc.Party.PartyId > 0)
            return method == RunMethod.Unsync ? "在小隊裡（這裡的解除限制是一個人報名）" : "在小隊裡（劇情輔助器只能一個人進入）";

        var questRunning = QuestionableIpc.TryIsRunning(out var running)
            ? running
            : PluginPresence.IsLoaded("Questionable") != false;
        return questRunning ? "Questionable 正在跑任務（或問不到它）" : string.Empty;
    }

    /// <summary>目前的職業能不能用這種跑法進這個副本；可以時回空字串。</summary>
    private static string DescribeJobBlocker(uint cfcId, RunMethod method)
    {
        if (Svc.PlayerState.ClassJob.ValueNullable is not { } job) return "讀不到目前的職業";

        var unsync = method == RunMethod.Unsync;
        if (job.Role == 0)
            return unsync ? "目前是製作或採集職業，請換成戰鬥職業" : "目前是製作或採集職業，劇情輔助器只能用戰鬥職業";
        if (job.IsLimitedJob)
            return unsync ? $"{job.Name.ExtractText()}不在這個功能的支援範圍" : $"{job.Name.ExtractText()}不能用劇情輔助器";

        var required = DutySupportData.GetRequiredLevel(cfcId);
        var level = Svc.PlayerState.Level;
        if (level < required) return $"目前職業 {level} 級，這個副本要 {required} 級";

        return unsync && IsDutyUnlocked(cfcId) == false ? "這個副本你還沒解鎖" : string.Empty;
    }

    /// <summary>副本解鎖了沒；問不到（不是 InstanceContent，或遊戲函式在這一版對不上）回 <see langword="null"/>。</summary>
    /// <remarks>🔴 對不上的遊戲函式要先判指標：直接呼叫會是 try/catch 攔不到的 AccessViolation。</remarks>
    private static bool? IsDutyUnlocked(uint cfcId)
    {
        var instanceContentId = DutySupportData.GetInstanceContentId(cfcId);
        if (instanceContentId == 0 || UIState.MemberFunctionPointers.IsInstanceContentUnlocked == null) return null;
        return UIState.IsInstanceContentUnlocked(instanceContentId);
    }

    /// <summary>每秒問一次 AutoDuty，把「下一個印花貼哪一格」每一列的判定整份換掉。只在 <c>Framework.Update</c> 呼叫。</summary>
    private void PollAutoDuty()
    {
        if (!Config.RunWithAutoDuty || !Throttle.Pass(AutoDutyPollKey, AutoDutyPollMs)) return;

        autoDutyState = !AutoDutyIpc.TryIsStopped(out var stopped)
            ? AutoDutyState.Unknown
            : stopped ? AutoDutyState.Stopped : AutoDutyState.Running;
        autoDutyPolled = true;

        var playerState = PlayerState.Instance();
        var rows = new Dictionary<int, AutoDutyRowState>(NextCell.Count);
        var paths = new Dictionary<uint, PathState>();
        var shared = new string?[2];

        foreach (var row in NextCell)
        {
            var done = playerState == null
                       || playerState->GetWeeklyBingoTaskStatus(row.Slot) != PlayerState.WeeklyBingoTaskStatus.Open;
            var orderRowId = playerState == null ? 0u : (uint)playerState->WeeklyBingoOrderData[row.Slot];
            rows[row.Slot] = PollRow(row, orderRowId, done, paths, shared);
        }

        var previous = autoDutyRows;
        autoDutyRows = rows;

        if (Config.PreferAfkOnTie && rows.Any(kv => !previous.TryGetValue(kv.Key, out var old) || old.Afk != kv.Value.Afk))
            SortSuggestions();

        // 按鈕在卻按不下去時留一行：萬一某個狀態一直擋著（例如開著天書本身就算「事件中」），從 log 就看得出來。
        var blocked = shared[0] is { Length: > 0 } ? shared[0] : shared[1];
        if (!string.IsNullOrEmpty(blocked) && Throttle.Pass(AutoDutyBlockedLogKey, AutoDutyBlockedLogMs))
            Svc.Log.Information($"[{InternalName}] 「跑一輪」按鈕現在按不下去：{blocked}（10 分鐘內只記一次）。");
    }

    /// <summary>
    /// 一列：單一副本格只看解析出來的那一個副本；多副本格（等級區間、「…1-4」）在符合的副本裡各自挑一個。
    /// 兩種跑法分開判定；能不能掛機的標記只看資料與路徑檔。
    /// </summary>
    private AutoDutyRowState PollRow(
        BingoSuggestion row, uint orderRowId, bool done, Dictionary<uint, PathState> paths, string?[] shared)
    {
        var multi = orderRowId == 0 ? [] : WeeklyBingoDutyResolver.GetCandidates(orderRowId);
        var fromBand = multi.Count > 0;
        IReadOnlyList<uint> candidates = fromBand
            ? multi
            : row.Target.Kind == BingoTargetKind.Duty ? [row.Target.Id] : [];

        var count = candidates.Count;
        var support = new bool[count];
        var unsync = new bool[count];
        var pathStates = new PathState[count];
        var levels = new int[count];
        var itemLevels = new int[count];
        bool supportWithPath = false, unsyncWithPath = false, pathUnknown = false, all24 = count > 0;
        for (var i = 0; i < count; i++)
        {
            support[i] = DutySupportData.HasSupportMode(candidates[i]);
            unsync[i] = DutySupportData.IsUnsyncCandidate(candidates[i]);
            levels[i] = DutySupportData.GetRequiredLevel(candidates[i]);
            itemLevels[i] = DutySupportData.GetItemLevelRequired(candidates[i]);
            all24 &= DutySupportData.IsFullParty24(candidates[i]);
            if ((support[i] || unsync[i]) && !done && autoDutyState != AutoDutyState.Unknown)
                pathStates[i] = QueryAutoDutyPath(DutySupportData.GetTerritoryType(candidates[i]), paths);

            supportWithPath |= support[i] && pathStates[i] == PathState.Has;
            unsyncWithPath |= unsync[i] && pathStates[i] == PathState.Has;
            pathUnknown |= (support[i] || unsync[i]) && pathStates[i] == PathState.Unknown;
        }

        var afk = Classify(count > 0, done, supportWithPath, unsyncWithPath, pathUnknown, all24);
        var supportState = PollMethod(RunMethod.Support, row, candidates, fromBand, done, support, pathStates, levels, itemLevels, shared);
        var unsyncState = PollMethod(RunMethod.Unsync, row, candidates, fromBand, done, unsync, pathStates, levels, itemLevels, shared);
        return new AutoDutyRowState(unsyncState, supportState, afk);
    }

    private MethodState PollMethod(
        RunMethod method, BingoSuggestion row, IReadOnlyList<uint> candidates, bool fromBand, bool done,
        bool[] eligible, PathState[] pathStates, int[] levels, int[] itemLevels, string?[] shared)
    {
        uint cfcId;
        RunButtonVerdict verdict;
        if (fromBand)
        {
            verdict = EvaluateBand(
                true, done, autoDutyState, eligible, pathStates, levels, itemLevels, Svc.PlayerState.Level, out var pick);
            if (verdict != RunButtonVerdict.Show)
                return new MethodState(verdict, string.Empty, 0, string.Empty, DescribeBandFor(method, verdict, candidates.Count), string.Empty);
            cfcId = candidates[pick];
        }
        else
        {
            var isDuty = candidates.Count == 1;
            verdict = Evaluate(true, isDuty, done, isDuty && eligible[0], autoDutyState, isDuty ? pathStates[0] : PathState.Unknown);
            if (verdict != RunButtonVerdict.Show)
                return new MethodState(verdict, string.Empty, 0, string.Empty, DescribeFor(method, verdict), string.Empty);
            cfcId = candidates[0];
        }

        var name = fromBand ? DutySupportData.GetDutyName(cfcId) : row.Target.Name;
        var note = fromBand ? DescribePick(method, cfcId, name, eligible, pathStates) : string.Empty;

        var slot = (int)method;
        shared[slot] ??= DescribeSharedAutoDutyBlocker(method);
        var blocker = shared[slot]!.Length > 0 ? shared[slot]! : DescribeJobBlocker(cfcId, method);
        return new MethodState(verdict, blocker, cfcId, name, string.Empty, note);
    }

    private static string DescribePick(RunMethod method, uint cfcId, string name, bool[] eligible, PathState[] pathStates)
    {
        var runnable = 0;
        for (var i = 0; i < eligible.Length; i++)
        {
            if (eligible[i] && pathStates[i] == PathState.Has) runnable++;
        }

        var level = DutySupportData.GetRequiredLevel(cfcId);
        var itemLevel = DutySupportData.GetItemLevelRequired(cfcId);
        var itemText = itemLevel > 0 ? $"平均品級要求 {itemLevel}" : "沒有平均品級要求";
        var how = method == RunMethod.Unsync ? "能解除限制" : "有劇情輔助器";
        return $"這一格對到好幾個副本：符合又{how}、AutoDuty 有路徑檔的有 {runnable} 個，"
               + "挑目前職業等級進得去的裡面平均品級要求最低的（同分挑等級低的）。\n"
               + $"這次挑的是「{name}」（{level} 級、{itemText}）；換職業或升級後可能換一個。";
    }

    private static PathState QueryAutoDutyPath(uint territory, Dictionary<uint, PathState> cache)
    {
        if (territory == 0) return PathState.Missing;
        if (cache.TryGetValue(territory, out var known)) return known;

        var state = !AutoDutyIpc.TryContentHasPath(territory, out var has)
            ? PathState.Unknown
            : has ? PathState.Has : PathState.Missing;
        cache[territory] = state;
        return state;
    }

    /// <summary>「機率相同時優先能掛機」的比較：機率變化大的先，同分比掛機標記，再同比格子編號（排序結果固定）。</summary>
    private int CompareWithAfk(BingoSuggestion a, BingoSuggestion b, int metric)
    {
        var byChance = b.Delta[metric].CompareTo(a.Delta[metric]);
        if (byChance != 0) return byChance;

        var byAfk = AfkSortRank(AfkOf(a.Slot)).CompareTo(AfkSortRank(AfkOf(b.Slot)));
        return byAfk != 0 ? byAfk : a.Slot.CompareTo(b.Slot);
    }

    private AfkClass AfkOf(int slot) => autoDutyRows.TryGetValue(slot, out var state) ? state.Afk : AfkClass.Unknown;

    private void DrawAutoDutyConfig()
    {
        var runWithAutoDuty = Config.RunWithAutoDuty;
        if (ImGui.Checkbox("「用 AutoDuty 跑這格」：建議表多一顆「跑一輪」按鈕##wtAutoDuty", ref runWithAutoDuty))
        {
            Config.RunWithAutoDuty = runWithAutoDuty;
            Plugin.Instance.Config.Save();
            ResetAutoDuty();
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(AutoDutyConfigTooltip);

        using (ImRaii.PushIndent())
        {
            HelpText.Fold("預設關。需要另外安裝 AutoDuty；有劇情輔助器、或能解除限制單人跑（不是現行資料片）的副本才有按鈕。", sameLine: true);

            var preferAfk = Config.PreferAfkOnTie;
            using (ImRaii.Disabled(!Config.RunWithAutoDuty))
            {
                if (ImGui.Checkbox("機率相同時，能掛機的格子排前面##wtPreferAfk", ref preferAfk))
                {
                    Config.PreferAfkOnTie = preferAfk;
                    Plugin.Instance.Config.Save();
                    SortSuggestions();
                }
            }

            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                ImGui.SetTooltip("只影響「下一個印花貼哪一格」：連線機率一樣時，只差貼印花的排最前，其次能用 AutoDuty 掛機的，"
                                 + "要排真人的（24 人副本最後）排後面。\n要先打開上面的「用 AutoDuty 跑這格」才有分類可用。");
        }
    }

    /// <summary>「下一個印花貼哪一格」表上方的 AutoDuty 狀態、看門狗與上一次的結果。只讀快照。</summary>
    private void DrawAutoDutyStatus()
    {
        using var indent = ImRaii.PushIndent();
        using var wrap = ImRaii.TextWrapPos(ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X);

        if (!autoDutyPolled)
            ImGui.TextDisabled("AutoDuty：？（還沒問過，一秒內會更新）");
        else if (autoDutyState == AutoDutyState.Unknown)
            ImGui.TextDisabled("AutoDuty：？ 問不到（沒安裝、沒載入，或版本太舊），不會出現「跑一輪」按鈕。");
        else if (autoDutyState == AutoDutyState.Running)
            ImGui.TextDisabled("AutoDuty 正在跑（或暫停中），停下來之後才會出現「跑一輪」按鈕。");

        if (runWatch is { } watch && runWatchStartedAt != ElapsedGate.Never)
        {
            var elapsed = Math.Max(0, (Environment.TickCount64 - runWatchStartedAt) / 1000);
            ImGui.TextDisabled($"正在等「{watch.Name}」進入排隊或副本（{elapsed}／{RunWatchTimeoutMs / 1000} 秒，逾時會請 AutoDuty 停下）。");
        }

        if (autoDutyResult.Length == 0 || Environment.TickCount64 - autoDutyResultAt > AutoDutyResultShowMs) return;

        if (autoDutyResultIsError)
            ImGui.TextColored(AutoDutyWarnColor, autoDutyResult);
        else
            ImGui.TextUnformatted(autoDutyResult);
    }

    /// <summary>表格裡 AutoDuty 那一格：「跑一輪」按鈕（兩種都能跑時多一顆）、或能不能掛機的標記。只讀快照，不打 IPC。</summary>
    private void DrawAutoDutyCell(BingoSuggestion row, string id)
    {
        if (!autoDutyRows.TryGetValue(row.Slot, out var state))
        {
            ImGui.TextDisabled("?");
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("還沒向 AutoDuty 問過這一格（一秒內會更新）。");
            return;
        }

        var primary = PickButtons(state.Unsync.Verdict, state.Support.Verdict, out var secondary);
        if (primary is not { } first)
        {
            DrawAfkTag(state);
            return;
        }

        DrawRunButton(row, id, first, MethodStateOf(state, first), primaryButton: true);
        if (secondary is { } second)
            DrawRunButton(row, id, second, MethodStateOf(state, second), primaryButton: false);
    }

    private static MethodState MethodStateOf(AutoDutyRowState state, RunMethod method) =>
        method == RunMethod.Unsync ? state.Unsync : state.Support;

    private void DrawRunButton(BingoSuggestion row, string id, RunMethod method, MethodState state, bool primaryButton)
    {
        var fromBand = state.PickNote.Length > 0;
        var blocked = state.Blocker.Length > 0 || pendingAutoDutyRun != null || runWatch != null;
        var label = primaryButton
            ? $"跑一輪（{(method == RunMethod.Unsync ? "解除限制" : "劇情輔助器")}）"
            : "或用劇情輔助器";
        using (ImRaii.Disabled(blocked))
        {
            if (ImGui.SmallButton($"{label}{id}-ad-{row.Slot}-{(int)method}"))
                pendingAutoDutyRun = new PendingAutoDutyRun(row.Slot, state.CfcId, state.Name, fromBand, method);
        }

        var hovered = ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled);

        // 多副本格跑的不一定是「會開啟」那欄的副本，所以實際會跑的名字直接畫在列上。
        if (fromBand)
        {
            using (ImRaii.TextWrapPos(0f))
                ImGui.TextDisabled(state.Name);
            hovered |= ImGui.IsItemHovered();
        }

        if (!hovered) return;

        var help = method == RunMethod.Unsync ? UnsyncRunTooltip : SupportRunTooltip;
        var what = $"請 AutoDuty 用{MethodName(method)}跑「{state.Name}」一輪。";
        var note = fromBand ? $"\n{state.PickNote}" : string.Empty;
        ImGui.SetTooltip(state.Blocker.Length > 0
            ? $"現在不能開跑「{state.Name}」：{state.Blocker}。{note}"
            : runWatch != null
                ? $"上一趟還在等它進入排隊或副本。{note}"
                : $"{what}{note}\n{help}");
    }

    /// <summary>沒有按鈕時的標記：能不能掛機、要不要排真人；原因放 tooltip。</summary>
    private static void DrawAfkTag(AutoDutyRowState state)
    {
        var text = state.Afk switch
        {
            AfkClass.Both => "可掛機（兩種）",
            AfkClass.Support => "可掛機（劇情輔助器）",
            AfkClass.Unsync => "可掛機（解除限制）",
            AfkClass.NeedsPlayers => "要排真人",
            AfkClass.NeedsPlayers24 => "要排真人（24 人）",
            AfkClass.Unknown => "?",
            _ => "—",
        };
        ImGui.TextDisabled(text);

        if (!ImGui.IsItemHovered()) return;

        var why = state.Unsync.Reason == state.Support.Reason
            ? state.Unsync.Reason
            : $"解除限制：{state.Unsync.Reason}\n劇情輔助器：{state.Support.Reason}";
        ImGui.SetTooltip(state.Afk switch
        {
            AfkClass.Both or AfkClass.Support or AfkClass.Unsync => $"這一格能用 AutoDuty 掛機，但現在沒有按鈕。\n{why}",
            AfkClass.NeedsPlayers or AfkClass.NeedsPlayers24 => $"AutoDuty 跑不了這一格，要用任務搜尋器和路人排。\n{why}",
            AfkClass.Unknown => $"問不到 AutoDuty 有沒有路徑檔，還不知道能不能掛機。\n{why}",
            _ => why,
        });
    }
}
