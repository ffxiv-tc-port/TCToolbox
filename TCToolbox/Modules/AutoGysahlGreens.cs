using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using Lumina.Excel.Sheets;
using TCToolbox.Core;

namespace TCToolbox.Modules;

/// <summary>
/// 野外陸行鳥剩餘時間不足時自動餵食基沙爾野菜（Item 4868）。
/// 機制：Framework 輪詢 Buddy.CompanionInfo.TimeLeft，低於門檻時 UseAction(Item)，零 hook。
/// DR 原版閉源，依描述自寫。
/// </summary>
public sealed unsafe class AutoGysahlGreens : TcModule
{
    public override string InternalName => "AutoGysahlGreens";
    public override string DisplayName => "自動餵食陸行鳥";
    public override string Description
    {
        get
        {
            // 主視窗展開這一列時每幀都讀：道具名沒換就沿用上次組好的字串。
            var name = itemName;
            if (!ReferenceEquals(name, descriptionItemName))
            {
                description = $"野外召喚中的陸行鳥剩餘時間低於門檻（預設 5 分鐘）時，自動使用{name}延長時間。戰鬥、騎乘與上下坐騎途中、採集點採集中、副本、過場中不動作。";
                descriptionItemName = name;
            }

            return description!;
        }
    }

    private string? description;
    private string? descriptionItemName;

    public override ModuleCategory Category => ModuleCategory.Company;

    private const uint GysahlGreensItemId = 4868;

    private const uint FisherClassJobId = 18;

    /// <summary>任一成立就不餵。上下坐騎的過場裡 <c>Mounted</c> 可能已經落下，遊戲仍會拒絕使用道具。</summary>
    private static readonly ConditionFlag[] BlockingFlags =
    [
        ConditionFlag.InCombat,
        ConditionFlag.Mounted,
        ConditionFlag.Casting,
        ConditionFlag.BetweenAreas,
        ConditionFlag.BetweenAreas51,
        ConditionFlag.BoundByDuty,
        ConditionFlag.OccupiedInQuestEvent,
        ConditionFlag.OccupiedInCutSceneEvent,
        ConditionFlag.WatchingCutscene,
        ConditionFlag.MountOrOrnamentTransition,
        ConditionFlag.Mounting,
        ConditionFlag.Mounting71,
    ];

    /// <summary>
    /// 採礦／園藝開著採集點時遊戲拒絕使用道具。捕魚架勢也會亮這兩個旗標，
    /// 但捕魚時能不能餵沒有證據，所以捕魚人維持原本的行為、不擋。
    /// </summary>
    private static readonly ConditionFlag[] GatheringFlags =
        [ConditionFlag.Gathering, ConditionFlag.ExecutingGatheringAction];

    private static string itemName = "基沙爾野菜";

    // 週期狀態取樣：上一次取樣時陸行鳥在不在場；只在框架執行緒讀寫。
    private bool diagSampled;
    private bool lastDiagSummoned;
    private readonly LogTally diagTally = new(30 * 60_000);

    // 連續 UseAction 被拒次數；只在框架執行緒讀寫。
    private int useFailStreak;

    private AutoGysahlGreensConfig Config => Plugin.Instance.Config.GysahlGreens;

    public override bool HasConfigUI => true;

    protected override void OnEnable()
    {
        // 遊戲字串走 Lumina sheet（台服自帶繁中）
        var row = Svc.Data.GetExcelSheet<Item>().GetRowOrDefault(GysahlGreensItemId);
        if (row != null)
            itemName = row.Value.Name.ExtractText();

        useFailStreak = 0;
        diagTally.Reset();
        Svc.Framework.Update += OnUpdate;
        Svc.Log.Information($"[AutoGysahlGreens] 模組啟用：門檻 {Config.ThresholdMinutes} 分鐘");
    }

    protected override void OnDisable()
    {
        Svc.Framework.Update -= OnUpdate;
    }

    private void OnUpdate(IFramework framework)
    {
        if (!Throttle.Pass("AutoGysahlGreens-Poll", 2_000)) return;

        var player = Svc.Objects.LocalPlayer;
        if (player == null) return;

        var blockedBy = FindBlockingFlag(player.ClassJob.RowId == FisherClassJobId);
        var blocked = blockedBy != null;

        var uiState = UIState.Instance();

        // 診斷：TimeLeft 是這條鏈唯一的原生讀值，讀到 0 或垃圾值都會走靜默返回 ——
        // 印出來，「沒效果」時 log 才有東西可查。
        // 🔴 但這是**純輪詢**，跟有沒有事情發生無關。
        // ⇒ 週期性那筆降 Debug；Information 只留給「真的該餵了卻沒餵成」的現場（見下面那筆），
        //   那才是要使用者回報的診斷。餵食結果本身維持 Information／聊天訊息。
        var timeLeftNow = uiState != null ? uiState->Buddy.CompanionInfo.TimeLeft : 0f;
        var thresholdSeconds = Config.ThresholdMinutes * 60f;

        if (Throttle.Pass("AutoGysahlGreens-Diag", 120_000))
        {
            // 啟用後第一次取樣、uiState 讀不到、陸行鳥出場或離場時立刻寫；其餘取樣（含擋下原因變化）
            // 照「未召喚／召喚中・擋下原因」分類計數，每 30 分鐘一行彙總。
            var summoned = uiState != null && timeLeftNow > 0;
            var tl = uiState != null ? $"{timeLeftNow:F1}s" : "uiState=null";
            if (!diagSampled || uiState == null || summoned != lastDiagSummoned)
            {
                Svc.Log.Debug($"[AutoGysahlGreens] 狀態：TimeLeft={tl} 門檻={Config.ThresholdMinutes * 60}s 條件擋下={blocked}（{blockedBy?.ToString() ?? "無"}）");
            }
            else
            {
                var key = !summoned ? "未召喚" : blockedBy is { } flag ? $"召喚中・擋下 {flag}" : "召喚中・未擋";
                diagTally.Add(key, System.Environment.TickCount64, $"{key} TimeLeft={tl}");
            }

            diagSampled = true;
            lastDiagSummoned = summoned;
        }

        if (diagTally.TryFlush(System.Environment.TickCount64, out var diagLine))
            Svc.Log.Debug($"[AutoGysahlGreens] 狀態彙總（每 2 分鐘取樣、門檻 {thresholdSeconds:F0}s）：{diagLine}");

        // 已經進入該餵的區間、卻被條件擋下 —— 這就是「開了卻沒作用」的可回報現場，維持 Information。
        if (blocked && timeLeftNow > 0 && timeLeftNow <= thresholdSeconds &&
            Throttle.Pass("AutoGysahlGreens-Blocked", 60_000))
        {
            Svc.Log.Information(
                $"[AutoGysahlGreens] 已達門檻但被條件擋下（{blockedBy}），這次不餵：TimeLeft={timeLeftNow:F1}s 門檻={thresholdSeconds:F0}s");
        }

        // 🔴 全艦隊急停冷卻期間一律不餵。上面那份 blocked 清單是這個模組自己的判斷，
        //    刻意保留不動——它允許一票 Occupied 系旗標，整個換成 AutomationGate 的完整閘門
        //    會偷偷把行為改掉。這裡只額外問一件事：使用者剛剛是不是按了急停。
        if (AutomationGate.TryGetEmergencyStopReason(out var stopReason))
        {
            // 只有「本來就該餵了」的那一刻才值得寫進記錄：純冷卻期間每 2 秒印一行等於洗版。
            if (timeLeftNow > 0 && timeLeftNow <= thresholdSeconds &&
                Throttle.Pass("AutoGysahlGreens-FleetStop", 60_000))
            {
                Svc.Log.Information(
                    $"[AutoGysahlGreens] {stopReason}，這次不餵：TimeLeft={timeLeftNow:F1}s 門檻={thresholdSeconds:F0}s");
            }

            return;
        }

        // 狀態一變（被擋、剩餘時間離開餵食區間）就清掉失敗計數，下一輪從 10 秒重新退避。
        if (blocked || uiState == null)
        {
            useFailStreak = 0;
            return;
        }

        var timeLeft = uiState->Buddy.CompanionInfo.TimeLeft;
        if (timeLeft <= 0 || timeLeft > Config.ThresholdMinutes * 60f)
        {
            useFailStreak = 0;
            return;
        }

        var inventory = InventoryManager.Instance();
        if (inventory == null) return;

        if (inventory->GetInventoryItemCount(GysahlGreensItemId) <= 0)
        {
            if (Throttle.Pass("AutoGysahlGreens-NoItem", 300_000))
                Svc.Chat.Print($"[TC Toolbox] 陸行鳥剩餘時間不足，但背包裡沒有{itemName}，無法自動餵食。");
            return;
        }

        // 使用嘗試本身另設節流，避免使用失敗時每 2 秒重複嘗試造成刷屏
        if (!Throttle.Pass("AutoGysahlGreens-Use", 10_000)) return;

        if (ActionManager.Instance()->UseAction(ActionType.Item, GysahlGreensItemId, extraParam: 65535))
        {
            useFailStreak = 0;
            Svc.Log.Information($"[AutoGysahlGreens] 已自動餵食{itemName}：UseAction 已受理（剩餘 {timeLeft:F0} 秒）。");
            if (Config.NotifyOnFeed)
                Svc.Chat.Print($"[TC Toolbox] 陸行鳥剩餘時間不足，已自動餵食{itemName}。");
        }
        else
        {
            useFailStreak++;
            var backoffMs = UseBackoffMs(useFailStreak);
            Throttle.Block("AutoGysahlGreens-Use", backoffMs);

            // 同一原因持續拒絕時只在第 1 次、剛退到上限時、之後每 30 次寫一行。
            if (useFailStreak == 1 || useFailStreak == UseBackoffCapStreak || useFailStreak % 30 == 0)
            {
                Svc.Log.Information(
                    $"[AutoGysahlGreens] UseAction 回傳 false：遊戲拒絕使用道具（剩餘 {timeLeft:F0} 秒），" +
                    $"已連續失敗 {useFailStreak} 次，{backoffMs / 1000} 秒後再試。");
            }
        }
    }

    /// <summary>連續失敗退避：10、20、40、80、120 秒（封頂）。</summary>
    private static int UseBackoffMs(int streak)
        => System.Math.Min(10_000 << System.Math.Min(streak - 1, 4), 120_000);

    private const int UseBackoffCapStreak = 5;

    /// <summary>第一個擋下餵食的狀態；null＝可以餵。</summary>
    private static ConditionFlag? FindBlockingFlag(bool isFisher)
    {
        foreach (var flag in BlockingFlags)
            if (Svc.Condition[flag]) return flag;

        if (!isFisher)
            foreach (var flag in GatheringFlags)
                if (Svc.Condition[flag]) return flag;

        return null;
    }

    public override void DrawConfig()
    {
        ImGui.SetNextItemWidth(UiScale.Px(160f));
        var threshold = Config.ThresholdMinutes;
        if (ImGui.SliderInt("剩餘時間門檻（分鐘）", ref threshold, 1, 25))
        {
            Config.ThresholdMinutes = threshold;
            Plugin.Instance.Config.Save();
        }

        var notify = Config.NotifyOnFeed;
        if (ImGui.Checkbox("餵食後顯示聊天訊息", ref notify))
        {
            Config.NotifyOnFeed = notify;
            Plugin.Instance.Config.Save();
        }
    }
}
