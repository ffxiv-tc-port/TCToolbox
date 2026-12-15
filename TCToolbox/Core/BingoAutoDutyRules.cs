using System;
using System.Collections.Generic;
using System.Globalization;

namespace TCToolbox.Core;

/// <summary>
/// 天書建議面板「用 AutoDuty 跑這格」的判定。全部是純函式：不碰遊戲、不打 IPC，好離線驗。
/// </summary>
internal static class BingoAutoDutyRules
{
    /// <summary>AutoDuty 現在的狀態。零值是「問不到」：失敗方向是不給按鈕。</summary>
    public enum AutoDutyState
    {
        /// <summary>問不到（沒裝、沒載入，或版本太舊）。</summary>
        Unknown = 0,

        Stopped = 1,

        /// <summary>不是停止狀態（在跑或暫停中）。</summary>
        Running = 2,
    }

    /// <summary>AutoDuty 有沒有某個副本的路徑檔。零值是「問不到」。</summary>
    public enum PathState
    {
        Unknown = 0,

        Has = 1,

        Missing = 2,
    }

    /// <summary>「跑一輪」按鈕的判定。只有 <see cref="Show"/> 會畫出按鈕；零值是「不畫」。</summary>
    public enum RunButtonVerdict
    {
        OptionOff = 0,

        NotSingleDuty = 1,

        AlreadyDone = 2,

        NoDutySupport = 3,

        AutoDutyUnavailable = 4,

        PathUnknown = 5,

        NoPath = 6,

        AutoDutyRunning = 7,

        Show = 8,
    }

    /// <summary>「跑一輪」的跑法。零值是劇情輔助器（加入解除限制之前唯一的跑法）。</summary>
    public enum RunMethod
    {
        /// <summary>劇情輔助器（NPC 隊友，同步等級）。</summary>
        Support = 0,

        /// <summary>任務搜尋器解除限制、單人、不同步等級。</summary>
        Unsync = 1,
    }

    /// <summary>建議表上「這一格能不能掛機」的標記。零值是「不知道」。</summary>
    public enum AfkClass
    {
        Unknown = 0,

        /// <summary>輪盤或對不到副本。</summary>
        NotDuty = 1,

        /// <summary>已完成，只差貼印花。</summary>
        Done = 2,

        Support = 3,

        Unsync = 4,

        Both = 5,

        NeedsPlayers = 6,

        /// <summary>要排真人，而且是 24 人副本。</summary>
        NeedsPlayers24 = 7,
    }

    /// <summary>看門狗這一次的判定。零值是「沒有在看」。</summary>
    public enum WatchdogVerdict
    {
        Idle = 0,

        Waiting = 1,

        /// <summary>已經進入排隊或副本：看門狗功成身退。</summary>
        Reached = 2,

        /// <summary>還沒進入排隊或副本，AutoDuty 就停了（使用者按停止，或它自己放棄）。</summary>
        AutoDutyStopped = 3,

        /// <summary>問不到 AutoDuty 了（被卸載或版本換了）。</summary>
        AutoDutyLost = 4,

        TimedOut = 5,
    }

    /// <summary>
    /// DawnContent 的某一列算不算「有劇情輔助器」，與 AutoDuty 自己的 Support 判準逐項相同：
    /// 列號不能小於該資料片的起始列，而且能參加的隊員（DawnContentParticipable 的子列）不只一筆。
    /// </summary>
    /// <remarks>起始列照抄 AutoDuty <c>ContentHelper.DawnIndex</c>；不認得的資料片一律不算。</remarks>
    public static bool IsSupportRow(uint dawnRowId, uint exVersion, int participableSubrows)
    {
        long start = exVersion switch
        {
            0 => 200,
            1 => 215,
            2 => 224,
            3 => 1,
            4 => 12,
            5 => 24,
            _ => -1,
        };

        return start >= 0 && dawnRowId >= 1 && dawnRowId >= start && participableSubrows > 1;
    }

    /// <summary>某一格要不要畫「跑一輪」按鈕。</summary>
    /// <param name="optionOn">子選項開著。</param>
    /// <param name="isSingleDuty">這一格解析成單一副本（不是輪盤、不是對不到）。</param>
    /// <param name="alreadyDone">這一格已經完成（只差貼印花）。</param>
    /// <param name="hasDutySupport">那個副本有劇情輔助器。</param>
    /// <param name="autoDuty">AutoDuty 現在的狀態。</param>
    /// <param name="path">AutoDuty 有沒有那個副本的路徑檔。</param>
    public static RunButtonVerdict Evaluate(
        bool optionOn, bool isSingleDuty, bool alreadyDone, bool hasDutySupport, AutoDutyState autoDuty, PathState path)
    {
        if (!optionOn) return RunButtonVerdict.OptionOff;
        if (!isSingleDuty) return RunButtonVerdict.NotSingleDuty;
        if (alreadyDone) return RunButtonVerdict.AlreadyDone;
        if (!hasDutySupport) return RunButtonVerdict.NoDutySupport;
        if (autoDuty == AutoDutyState.Unknown) return RunButtonVerdict.AutoDutyUnavailable;
        if (path == PathState.Missing) return RunButtonVerdict.NoPath;
        if (path != PathState.Has) return RunButtonVerdict.PathUnknown;
        if (autoDuty != AutoDutyState.Stopped) return RunButtonVerdict.AutoDutyRunning;

        return RunButtonVerdict.Show;
    }

    /// <summary>
    /// 等級區間類格子（例：「51-59級迷宮」）要不要畫按鈕、跑哪一個副本。候選照任務搜尋器順序傳入，四個清單逐項對應。
    /// 判定的先後與 <see cref="Evaluate"/> 相同；不是 <see cref="RunButtonVerdict.Show"/> 時 <paramref name="pick"/> 為 <c>-1</c>。
    /// </summary>
    /// <remarks>
    /// 挑法：有劇情輔助器、AutoDuty 有路徑檔、目前職業等級進得去的候選裡，挑平均品級要求最低的；同分挑要求等級最低的，
    /// 再同就挑清單前面的。天書只看通關，品級要求低＝最不容易卡在劇情輔助器視窗。
    /// 一個都進不去時挑要求等級最低的（按鈕照樣畫，由呼叫端以「等級不夠」擋著）。
    /// </remarks>
    public static RunButtonVerdict EvaluateBand(
        bool optionOn,
        bool alreadyDone,
        AutoDutyState autoDuty,
        IReadOnlyList<bool> hasSupport,
        IReadOnlyList<PathState> paths,
        IReadOnlyList<int> levels,
        IReadOnlyList<int> itemLevels,
        int playerLevel,
        out int pick)
    {
        pick = -1;
        var count = hasSupport.Count;
        if (paths.Count != count || levels.Count != count || itemLevels.Count != count)
            throw new ArgumentException("候選清單的長度不一致。");

        if (!optionOn) return RunButtonVerdict.OptionOff;
        if (count == 0) return RunButtonVerdict.NotSingleDuty;
        if (alreadyDone) return RunButtonVerdict.AlreadyDone;

        bool anySupport = false, anyPath = false, anyUnknown = false;
        for (var i = 0; i < count; i++)
        {
            if (!hasSupport[i]) continue;
            anySupport = true;
            anyPath |= paths[i] == PathState.Has;
            anyUnknown |= paths[i] == PathState.Unknown;
        }

        if (!anySupport) return RunButtonVerdict.NoDutySupport;
        if (autoDuty == AutoDutyState.Unknown) return RunButtonVerdict.AutoDutyUnavailable;
        if (!anyPath) return anyUnknown ? RunButtonVerdict.PathUnknown : RunButtonVerdict.NoPath;
        if (autoDuty != AutoDutyState.Stopped) return RunButtonVerdict.AutoDutyRunning;

        var bestFits = false;
        for (var i = 0; i < count; i++)
        {
            if (!hasSupport[i] || paths[i] != PathState.Has) continue;

            var fits = levels[i] <= playerLevel;
            if (pick >= 0 && !IsBetterBandPick(fits, levels[i], itemLevels[i], bestFits, levels[pick], itemLevels[pick]))
                continue;

            pick = i;
            bestFits = fits;
        }

        return RunButtonVerdict.Show;
    }

    /// <summary>候選 A 有沒有比目前挑中的 B 好。完全同分回 false，所以先出現的留著。</summary>
    private static bool IsBetterBandPick(bool fitsA, int levelA, int itemLevelA, bool fitsB, int levelB, int itemLevelB)
    {
        if (fitsA != fitsB) return fitsA;
        if (!fitsA) return levelA != levelB ? levelA < levelB : itemLevelA < itemLevelB;
        return itemLevelA != itemLevelB ? itemLevelA < itemLevelB : levelA < levelB;
    }

    /// <summary>等級區間類格子不給按鈕的原因；和單一副本說法不同的幾種另外寫，其餘同 <see cref="Describe"/>。</summary>
    public static string DescribeBand(RunButtonVerdict verdict, int candidates) => verdict switch
    {
        RunButtonVerdict.NotSingleDuty => "這一格在台服找不到符合的副本，不給按鈕。",
        RunButtonVerdict.NoDutySupport =>
            $"符合這一格的 {candidates} 個副本都沒有劇情輔助器。一般模式會帶你去任務搜尋器和路人排隊，所以不給按鈕。",
        RunButtonVerdict.PathUnknown => "問不到 AutoDuty 有沒有這一格副本的路徑檔。",
        RunButtonVerdict.NoPath => "符合這一格又有劇情輔助器的副本，AutoDuty 都沒有路徑檔，跑不了。",
        _ => Describe(verdict),
    };

    /// <summary>
    /// 能不能用解除限制單人跑：任務搜尋器分類是迷宮（2）／討伐殲滅戰（4）／大型任務（5）、副本允許人數不足、
    /// 而且不是現行資料片（現行資料片的副本解除限制通關不算天書）。
    /// </summary>
    /// <param name="exVersion">副本所在區域的資料片；查不到時傳 <see cref="uint.MaxValue"/>（＝不算）。</param>
    /// <param name="currentExVersion">ExVersion 表的最大列號。</param>
    public static bool IsUnsyncCandidate(uint contentType, bool allowUndersized, uint exVersion, uint currentExVersion) =>
        UnsyncDutyMode(contentType) != null && allowUndersized && exVersion < currentExVersion;

    /// <summary>解除限制時交給 AutoDuty 的任務模式名（與 AutoDuty 自己依 ContentType 分的模式一致）；不支援的分類回 <see langword="null"/>。</summary>
    public static string? UnsyncDutyMode(uint contentType) => contentType switch
    {
        2 => "Regular",
        4 => "Trial",
        5 => "Raid",
        _ => null,
    };

    /// <summary>交給 AutoDuty 暫時覆寫層的設定：模式、解除限制、輪數。解除限制卻沒有模式名時回 <see langword="null"/>（不跑）。</summary>
    /// <remarks>LoopTimes 一起覆寫，只是讓 <c>Run</c> 自己寫回的輪數落在被覆寫的欄位上（存檔寫使用者的值）。</remarks>
    public static Dictionary<string, string>? BuildOverrides(RunMethod method, string? unsyncDutyMode, int loops)
    {
        var loopText = loops.ToString(CultureInfo.InvariantCulture);
        if (method == RunMethod.Support)
            return new() { ["Unsynced"] = "False", ["dutyModeEnum"] = "Support", ["LoopTimes"] = loopText };

        if (unsyncDutyMode is not ("Regular" or "Trial" or "Raid")) return null;
        return new() { ["Unsynced"] = "True", ["dutyModeEnum"] = unsyncDutyMode, ["LoopTimes"] = loopText };
    }

    /// <summary>同一格兩種跑法都能出按鈕時，主按鈕用解除限制、劇情輔助器當旁邊的第二顆。</summary>
    /// <returns>主按鈕的跑法；兩種都不能出按鈕時回 <see langword="null"/>。<paramref name="secondary"/> 是第二顆（沒有就是 null）。</returns>
    public static RunMethod? PickButtons(RunButtonVerdict unsync, RunButtonVerdict support, out RunMethod? secondary)
    {
        secondary = null;
        if (unsync == RunButtonVerdict.Show)
        {
            if (support == RunButtonVerdict.Show) secondary = RunMethod.Support;
            return RunMethod.Unsync;
        }

        return support == RunButtonVerdict.Show ? RunMethod.Support : null;
    }

    /// <summary>「這一格能不能掛機」的分類：只看資料與路徑檔，不看此刻能不能按。</summary>
    /// <param name="isDuty">對得到副本（不是輪盤、不是對不到）。</param>
    /// <param name="supportWithPath">有一個候選副本有劇情輔助器、AutoDuty 也有路徑檔。</param>
    /// <param name="unsyncWithPath">有一個候選副本能解除限制、AutoDuty 也有路徑檔。</param>
    /// <param name="pathUnknown">有一個能用某種跑法的候選副本問不到路徑檔。</param>
    /// <param name="allFullParty24">候選副本全部是 24 人副本。</param>
    public static AfkClass Classify(
        bool isDuty, bool done, bool supportWithPath, bool unsyncWithPath, bool pathUnknown, bool allFullParty24)
    {
        if (!isDuty) return AfkClass.NotDuty;
        if (done) return AfkClass.Done;
        if (supportWithPath && unsyncWithPath) return AfkClass.Both;
        if (supportWithPath) return AfkClass.Support;
        if (unsyncWithPath) return AfkClass.Unsync;
        if (pathUnknown) return AfkClass.Unknown;
        return allFullParty24 ? AfkClass.NeedsPlayers24 : AfkClass.NeedsPlayers;
    }

    /// <summary>「機率相同時優先能掛機的格子」的次排序鍵，小的排前面：只差貼印花的最前，其次能掛機，再來不知道，要排真人最後。</summary>
    public static int AfkSortRank(AfkClass afk) => afk switch
    {
        AfkClass.Done => 0,
        AfkClass.Both or AfkClass.Support or AfkClass.Unsync => 1,
        AfkClass.Unknown => 2,
        AfkClass.NeedsPlayers or AfkClass.NotDuty => 3,
        AfkClass.NeedsPlayers24 => 4,
        _ => 2,
    };

    /// <summary>
    /// 「跑一輪」之後的看門狗：AutoDuty 有沒有在 <paramref name="timeoutMs"/> 內讓角色進入排隊或副本。
    /// 先看「到了沒」，再看 AutoDuty 停了沒、問不問得到，最後才看時間；換區讀取中不判逾時。
    /// </summary>
    /// <param name="startedAtMs">開跑的時間；<see cref="ElapsedGate.Never"/>＝沒有在看（回 <see cref="WatchdogVerdict.Idle"/>）。</param>
    /// <param name="reached">已經在排隊、在副本裡，或已經在目標區域。</param>
    public static WatchdogVerdict EvaluateWatchdog(
        long nowMs, long startedAtMs, long timeoutMs, AutoDutyState autoDuty, bool reached, bool betweenAreas)
    {
        if (startedAtMs == ElapsedGate.Never) return WatchdogVerdict.Idle;
        if (reached) return WatchdogVerdict.Reached;
        if (autoDuty == AutoDutyState.Stopped) return WatchdogVerdict.AutoDutyStopped;
        if (autoDuty == AutoDutyState.Unknown) return WatchdogVerdict.AutoDutyLost;
        if (betweenAreas) return WatchdogVerdict.Waiting;
        return ElapsedGate.Due(nowMs, startedAtMs, timeoutMs) ? WatchdogVerdict.TimedOut : WatchdogVerdict.Waiting;
    }

    /// <summary>單一副本不給按鈕的原因，依跑法分開說；劇情輔助器的說法同 <see cref="Describe"/>。</summary>
    public static string DescribeFor(RunMethod method, RunButtonVerdict verdict) =>
        method == RunMethod.Unsync && verdict == RunButtonVerdict.NoDutySupport
            ? "不能用解除限制單人跑（現行資料片的副本不算天書，或這個副本不允許人數不足）。"
            : Describe(verdict);

    /// <summary>多副本格不給按鈕的原因，依跑法分開說；劇情輔助器的說法同 <see cref="DescribeBand"/>。</summary>
    public static string DescribeBandFor(RunMethod method, RunButtonVerdict verdict, int candidates)
    {
        if (method == RunMethod.Support) return DescribeBand(verdict, candidates);

        return verdict switch
        {
            RunButtonVerdict.NoDutySupport =>
                $"符合這一格的 {candidates} 個副本都不能用解除限制單人跑（現行資料片的副本不算天書，或不允許人數不足）。",
            RunButtonVerdict.NoPath => "符合這一格又能解除限制的副本，AutoDuty 都沒有路徑檔，跑不了。",
            _ => DescribeBand(verdict, candidates),
        };
    }

    /// <summary>不給按鈕的原因（給 tooltip 與記錄）。<see cref="RunButtonVerdict.Show"/> 回空字串。</summary>
    public static string Describe(RunButtonVerdict verdict) => verdict switch
    {
        RunButtonVerdict.OptionOff => "「用 AutoDuty 跑這格」沒有打開。",
        RunButtonVerdict.NotSingleDuty => "這一格不是單一副本（輪盤或對不到的項目），不給按鈕。",
        RunButtonVerdict.AlreadyDone => "這一格已經完成了，貼上印花就好，不用再跑。",
        RunButtonVerdict.NoDutySupport =>
            "這個副本沒有劇情輔助器。一般模式會帶你去任務搜尋器和路人排隊，所以不給按鈕。",
        RunButtonVerdict.AutoDutyUnavailable => "問不到 AutoDuty（沒安裝、沒載入，或版本太舊）。",
        RunButtonVerdict.PathUnknown => "問不到 AutoDuty 有沒有這個副本的路徑檔。",
        RunButtonVerdict.NoPath => "AutoDuty 沒有這個副本的路徑檔，跑不了。",
        RunButtonVerdict.AutoDutyRunning => "AutoDuty 正在跑（或暫停中），停下來之後才會出現按鈕。",
        _ => string.Empty,
    };
}
