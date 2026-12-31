using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Command;
using Dalamud.Plugin.Services;
using TCToolbox.Core;
using TcUiKit;
using GameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace TCToolbox.Modules;

/// <summary>
/// 深層迷宮：移動輔助。目前只有一個子功能：BMR 想走卻卡住時，沿導航網格做一次小幅位移脫困。
/// </summary>
/// <remarks>
/// 本檔契約（使用者 12-31 裁定的範圍，不擴及一般導航瞬移）：
/// 照 BOCCHI 條件——預設關、不存檔的本次執行旗標＋開始鈕、離開深宮／登出／重載／急停即解除。
/// 時機：<see cref="DeepDungeonGate"/> 全過（非首領層、樓層在區間內、單人、脫戰、非詠唱忙碌、物件表沒有其他玩家）
/// ＋BMR 正在要求移動（只讀 IPC；BMR 不在＝不動作）＋6 秒水平位移不足 1.5 米。
/// 幅度：<see cref="DeepDungeonNudgeRules"/>；落點必須是 vnavmesh 網格點、與目前位置同一連通區、高度差 ≤0.5 米。
/// 用過仍卡住＝解除本次執行並在聊天欄提示一次，不重試。
/// </remarks>
public sealed unsafe class DeepDungeonMovementAssist : TcModule
{
    public const string Command = "/tcddassist";

    public override string InternalName => "DeepDungeonMovementAssist";

    public override string DisplayName => "深層迷宮：移動輔助（卡住脫困）";

    public override string Description =>
        "深層迷宮裡 BMR 自動移動卻卡住不動時，沿導航網格把角色挪開一小段（預設 1.5 米，上限 3 米）。" +
        "預設關；每次進深宮都要按「開始」，離開深宮、登出、重載或急停就自動解除。" +
        "只在單人、脫戰、非首領層、你設定的樓層區間內動作；每分鐘最多 1 次、每層最多 3 次，挪過仍卡住就停並提示。" +
        "需要 BossModReborn 與 vnavmesh。";

    public override ModuleCategory Category => ModuleCategory.Combat;

    public override bool IsManualTrigger => true;

    public override bool HasConfigUI => true;

    private const long SampleIntervalMs = 250;
    private const string BmrInternalName = "BossModReborn";

    private static DeepDungeonMovementAssistConfig Config => Plugin.Instance.Config.DeepDungeonMovementAssist;

    // 以下只在 framework 執行緒讀寫（設定頁同在主執行緒繪製）；不存任何物件包裝或指標。
    private bool armed;
    private long nextSampleMs;
    private Vector3? anchor;
    private long anchorMs;
    private bool awaitingVerify;
    private long lastNudgeMs = DeepDungeonNudgeRules.NeverNudged;
    private int nudgesThisFloor;
    private (byte Id, byte Floor) countedFloor;
    private bool floorNoticeLogged;
    private string status = "未開始";

    public override ModuleNotice? RowNotice
    {
        get
        {
            if (!IsEnabled) return null;
            if (!Config.StuckNudge)
                return new ModuleNotice(ModuleNoticeLevel.Unknown, "子功能都關著，不會動作", "在設定裡打開「卡住脫困微位移」。");
            if (Config.FloorRanges.Count == 0)
                return new ModuleNotice(ModuleNoticeLevel.Unknown, "樓層區間是空的，不會動作", "在設定裡加入樓層區間（可在深宮裡一鍵加入目前這層／整座）。");
            return armed
                ? new ModuleNotice(ModuleNoticeLevel.Warning, "本次執行中", status)
                : new ModuleNotice(ModuleNoticeLevel.Unknown, "未開始（每趟要按開始）", $"指令 {Command} start。");
        }
    }

    protected override void OnEnable()
    {
        armed = false;
        status = "未開始";
        Svc.Framework.Update += OnFrameworkUpdate;
        Svc.ClientState.TerritoryChanged += OnTerritoryChanged;
        Svc.ClientState.Logout += OnLogout;
        Svc.Commands.AddHandler(Command, new CommandInfo(OnCommand)
        {
            HelpMessage = $"深層迷宮移動輔助：{Command} start＝開始本次執行、{Command} stop＝停止、不帶參數＝顯示狀態",
        });
    }

    protected override void OnDisable()
    {
        Svc.Framework.Update -= OnFrameworkUpdate;
        Svc.ClientState.TerritoryChanged -= OnTerritoryChanged;
        Svc.ClientState.Logout -= OnLogout;
        Svc.Commands.RemoveHandler(Command);
        Disarm("模組停用", announce: false);
    }

    public override string? StopForFleetEmergency()
    {
        if (!armed) return null;
        Disarm("全艦隊急停", announce: false);
        return $"{DisplayName}（已解除本次執行）";
    }

    private void OnTerritoryChanged(ushort territory)
    {
        if (DeepDungeonGate.IntendedUseOf(territory) == DeepDungeonGate.DeepDungeonIntendedUse) return;

        nudgesThisFloor = 0;
        countedFloor = default;
        if (armed) Disarm("離開深層迷宮", announce: true);
    }

    private void OnLogout(int type, int code)
    {
        if (armed) Disarm("登出", announce: false);
    }

    private bool TryArm(out string reason)
    {
        if (!Config.StuckNudge) { reason = "子功能「卡住脫困微位移」沒打開"; return false; }
        if (Config.FloorRanges.Count == 0) { reason = "樓層區間是空的"; return false; }
        if (!Svc.ClientState.IsLoggedIn ||
            DeepDungeonGate.IntendedUseOf(Svc.ClientState.TerritoryType) != DeepDungeonGate.DeepDungeonIntendedUse)
        {
            reason = "不在深層迷宮裡";
            return false;
        }

        armed = true;
        ResetTracker();
        awaitingVerify = false;
        status = "等待中";
        reason = string.Empty;
        Svc.Log.Information($"[{InternalName}] 開始本次執行（單次 {DeepDungeonNudgeRules.EffectiveDistance(Config.NudgeDistance):0.0} 米、樓層區間 {Config.FloorRanges.Count} 筆）。");
        return true;
    }

    private void Disarm(string reason, bool announce)
    {
        if (!armed) return;
        armed = false;
        awaitingVerify = false;
        ResetTracker();
        status = $"已停止（{reason}）";
        Svc.Log.Information($"[{InternalName}] 解除本次執行：{reason}。");
        if (announce) Svc.Chat.Print($"[TC Toolbox] 深層迷宮移動輔助已停止：{reason}。下一趟要再按開始。");
    }

    private void ResetTracker()
    {
        anchor = null;
        anchorMs = 0;
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        if (!armed) return;
        var now = Environment.TickCount64;
        if (now < nextSampleMs) return;
        nextSampleMs = now + SampleIntervalMs;

        if (!Config.StuckNudge)
        {
            Disarm("子功能已關閉", announce: false);
            return;
        }

        var input = DeepDungeonGate.Capture(scanOtherPlayers: true);
        TrackFloor(input);
        var gate = DeepDungeonGate.Evaluate(input, Options());
        if (gate != DeepDungeonGateResult.Pass)
        {
            status = $"暫停：{DeepDungeonGate.Describe(gate)}";
            ResetTracker();
            return;
        }

        if (!ExternalNav.TryReadBossModMoveIntent(out var aiNavigating, out var userMove, out var naviTarget))
        {
            status = "暫停：讀不到 BossModReborn";
            ResetTracker();
            return;
        }

        if (!aiNavigating && !userMove)
        {
            status = "等待中（BMR 沒有要求移動）";
            ResetTracker();
            return;
        }

        var local = Svc.Objects.LocalPlayer;
        if (local == null) return;
        var pos = local.Position;
        var facing = local.Rotation;

        if (anchor is not { } a || HorizontalDistance(a, pos) > DeepDungeonNudgeRules.StuckMoveThreshold)
        {
            if (anchor is not null && awaitingVerify)
            {
                awaitingVerify = false;
                Svc.Log.Information($"[{InternalName}] 脫困後已恢復移動（{DescribeFloor(input)}）。");
            }

            anchor = pos;
            anchorMs = now;
            status = "監看中";
            return;
        }

        if (now - anchorMs < DeepDungeonNudgeRules.StuckWindowMs) return;

        if (awaitingVerify)
        {
            Svc.Chat.Print("[TC Toolbox] 深層迷宮移動輔助：挪過一次仍然卡住，不再重試。請手動移動角色。");
            Disarm($"挪過仍卡住（{DescribeFloor(input)}，位置 {pos:F1}）", announce: false);
            return;
        }

        if (!DeepDungeonNudgeRules.CanNudge(now, lastNudgeMs, nudgesThisFloor))
        {
            status = nudgesThisFloor >= DeepDungeonNudgeRules.MaxPerFloor ? "卡住，但本層已用滿 3 次" : "卡住，冷卻中";
            if (!floorNoticeLogged && nudgesThisFloor >= DeepDungeonNudgeRules.MaxPerFloor)
            {
                floorNoticeLogged = true;
                Svc.Log.Information($"[{InternalName}] 卡住但本層已用滿 {DeepDungeonNudgeRules.MaxPerFloor} 次，不動作（{DescribeFloor(input)}）。");
            }

            return;
        }

        // 即時讀 IsLoaded：IPC 打得通但插件剛被停用的那一刻也不動作。
        if (PluginPresence.IsLoaded(BmrInternalName) != true)
        {
            status = "暫停：BossModReborn 未載入";
            ResetTracker();
            return;
        }

        var distance = DeepDungeonNudgeRules.EffectiveDistance(Config.NudgeDistance);
        if (!TryPickTarget(pos, naviTarget, facing, distance, out var target))
        {
            status = "卡住，但附近找不到可用的網格落點";
            Svc.Log.Information($"[{InternalName}] 卡住但找不到可用落點（{DescribeFloor(input)}，位置 {pos:F1}），不動作。");
            anchorMs = now; // 下一次再試要再等滿一段卡住視窗，不每 250 毫秒問一次
            return;
        }

        if (!TryApplyPosition(target))
        {
            status = "暫停：遊戲的設定位置函式不可用";
            Disarm("遊戲的設定位置函式不可用", announce: true);
            return;
        }

        lastNudgeMs = now;
        nudgesThisFloor++;
        awaitingVerify = true;
        anchor = target;
        anchorMs = now;
        status = $"已挪動 {HorizontalDistance(pos, target):0.0} 米（本層第 {nudgesThisFloor} 次）";
        Svc.Log.Information(
            $"[{InternalName}] 卡住脫困：{pos:F2} → {target:F2}（水平 {HorizontalDistance(pos, target):0.00} 米、高度差 {target.Y - pos.Y:+0.00;-0.00} 米）；" +
            $"原因：BMR {(aiNavigating ? "AI 導航中" : "移動輸入中")}、{DeepDungeonNudgeRules.StuckWindowMs / 1000} 秒位移不足 {DeepDungeonNudgeRules.StuckMoveThreshold} 米；" +
            $"{DescribeFloor(input)}、本層第 {nudgesThisFloor} 次。");
    }

    private static DeepDungeonGateOptions Options() => new(
        ExcludeBossFloors: true,
        SoloOnly: true,
        RequireIdle: true,
        RequireOutOfCombat: true,
        RequireNoOtherPlayers: true,
        FloorRanges: Config.FloorRanges,
        EmptyRangesMeansAll: false);

    private void TrackFloor(in DeepDungeonGateInput input)
    {
        if (!input.DirectorPresent || input.DeepDungeonId == 0 || input.Floor == 0) return;
        var key = (input.DeepDungeonId, input.Floor);
        if (key == countedFloor) return;

        countedFloor = key;
        nudgesThisFloor = 0;
        floorNoticeLogged = false;
        awaitingVerify = false;
        ResetTracker();
    }

    /// <summary>
    /// 依序試「朝 BMR 導航目標（沒有就朝面向）」、左右各偏 45 度：網格最近點、幅度、高度差、同一連通區全過才用。
    /// </summary>
    private static bool TryPickTarget(Vector3 pos, Vector3? naviTarget, float facing, float distance, out Vector3 target)
    {
        var dir = new Vector2(MathF.Sin(facing), MathF.Cos(facing));
        if (naviTarget is { } t)
        {
            var toTarget = new Vector2(t.X - pos.X, t.Z - pos.Z);
            if (toTarget.LengthSquared() > 0.01f) dir = Vector2.Normalize(toTarget);
        }

        foreach (var degrees in (ReadOnlySpan<float>)[0f, 45f, -45f])
        {
            var rad = degrees * MathF.PI / 180f;
            var (s, c) = MathF.SinCos(rad);
            var d = new Vector2(dir.X * c - dir.Y * s, dir.X * s + dir.Y * c);
            var probe = new Vector3(pos.X + d.X * distance, pos.Y, pos.Z + d.Y * distance);

            if (!ExternalNav.TryFindNearestMeshPoint(probe, 0.5f, DeepDungeonNudgeRules.MaxHeightDelta, out var p)) continue;
            if (!DeepDungeonNudgeRules.AcceptTarget(pos.X, pos.Y, pos.Z, p.X, p.Y, p.Z, distance)) continue;
            if (ExternalNav.QueryMeshConnected(pos, p, 1f, 1f) != 1) continue;

            target = p;
            return true;
        }

        target = default;
        return false;
    }

    /// <summary>當幀重取本地玩家再寫座標；函式指標或玩家取不到回 false。</summary>
    private static bool TryApplyPosition(Vector3 target)
    {
        if (GameObject.MemberFunctionPointers.SetPosition == null) return false;

        var local = Svc.Objects.LocalPlayer;
        if (local == null) return false;

        var go = (GameObject*)local.Address;
        if (go == null) return false;

        go->SetPosition(target.X, target.Y, target.Z);
        return true;
    }

    private static float HorizontalDistance(Vector3 a, Vector3 b)
    {
        var dx = a.X - b.X;
        var dz = a.Z - b.Z;
        return MathF.Sqrt(dx * dx + dz * dz);
    }

    private static string DescribeFloor(in DeepDungeonGateInput input) =>
        $"{DeepDungeonGate.DeepDungeonName(input.DeepDungeonId)} 第 {input.Floor} 層";

    private void OnCommand(string command, string arguments)
    {
        var arg = arguments.Trim().ToLowerInvariant();
        switch (arg)
        {
            case "start":
                Svc.Chat.Print(TryArm(out var reason)
                    ? "[TC Toolbox] 深層迷宮移動輔助：本次執行已開始（離開深宮、登出或急停會自動解除）。"
                    : $"[TC Toolbox] 深層迷宮移動輔助：沒有開始——{reason}。");
                return;
            case "stop":
                if (armed) Disarm("手動停止", announce: false);
                Svc.Chat.Print("[TC Toolbox] 深層迷宮移動輔助：已停止。");
                return;
            default:
                Svc.Chat.Print($"[TC Toolbox] 深層迷宮移動輔助：{(armed ? "本次執行中" : "未開始")}——{status}。" +
                               $"用 {Command} start／stop 開始或停止。");
                return;
        }
    }

    public override void DrawConfig()
    {
        ImGui.TextColored(TcUi.ToneColor(TcTone.Error), "⚠ 直接改寫角色座標，伺服器是否接受無法離線證明（最壞被拉回或斷線），後果自負。");

        var nudge = Config.StuckNudge;
        if (ImGui.Checkbox("卡住脫困微位移##ddAssistNudge", ref nudge))
        {
            Config.StuckNudge = nudge;
            Plugin.Instance.Config.Save();
        }

        if (ImGui.IsItemHovered())
            TcUi.Tooltip($"BMR 要求移動、{DeepDungeonNudgeRules.StuckWindowMs / 1000} 秒內位移不足 {DeepDungeonNudgeRules.StuckMoveThreshold} 米時，" +
                         "沿導航網格把角色挪開一小段（高度差 ≤0.5 米、同一連通區）。\n" +
                         $"每 {DeepDungeonNudgeRules.CooldownMs / 1000} 秒最多 1 次、每層最多 {DeepDungeonNudgeRules.MaxPerFloor} 次；挪過仍卡住就停並提示。\n" +
                         "首領層、組隊、戰鬥中、詠唱或忙碌、附近有其他玩家時一律不動作。");

        var distance = DeepDungeonNudgeRules.EffectiveDistance(Config.NudgeDistance);
        ImGui.SetNextItemWidth(UiScale.Px(200f));
        if (ImGui.SliderFloat("單次距離##ddAssistDistance", ref distance,
                DeepDungeonNudgeRules.MinDistance, DeepDungeonNudgeRules.HardMaxDistance, "%.1f 米"))
        {
            Config.NudgeDistance = DeepDungeonNudgeRules.EffectiveDistance(MathF.Round(distance * 10f) / 10f);
            Plugin.Instance.Config.Save();
        }

        if (ImGui.IsItemHovered())
            TcUi.Tooltip($"預設 {DeepDungeonNudgeRules.DefaultDistance:0.0} 米，上限 {DeepDungeonNudgeRules.HardMaxDistance:0.0} 米。");

        ImGui.Separator();
        if (DeepDungeonFloorRangeUi.Draw("ddAssist", Config.FloorRanges, emptyMeansAll: false))
            Plugin.Instance.Config.Save();

        ImGui.Separator();
        if (armed)
        {
            if (ImGui.Button("停止##ddAssistStop")) Disarm("手動停止", announce: false);
            ImGui.SameLine();
            ImGui.TextColored(TcUi.ToneColor(TcTone.Ok), $"本次執行中：{status}");
        }
        else
        {
            if (ImGui.Button("開始##ddAssistStart") && !TryArm(out var reason))
                Svc.Chat.Print($"[TC Toolbox] 深層迷宮移動輔助：沒有開始——{reason}。");
            ImGui.SameLine();
            ImGui.TextDisabled($"未開始：{status}");
        }

        ImGui.TextDisabled($"本層已用 {nudgesThisFloor}／{DeepDungeonNudgeRules.MaxPerFloor} 次。指令：{Command} start／stop");
    }
}
