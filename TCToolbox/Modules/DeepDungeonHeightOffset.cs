// 部分移植自 DeepDungeonHelper（GPL-3.0）的 YAxisAdjustController.cs、ZoneSendPacketCompat.cs、OmenToolsCompat.cs，
// 2027-01-01 修改；來源與授權見 THIRD-PARTY-NOTICES.md。
using System;
using System.Globalization;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Command;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using TCToolbox.Core;
using TcUiKit;

namespace TCToolbox.Modules;

/// <summary>深層迷宮：手動高度偏移。把送往伺服器的位置更新封包裡的高度加上固定偏移，本機角色座標不變。</summary>
/// <remarks>
/// 本檔契約（使用者 2027-01-01 裁定的範圍）：只做手動偏移；預設關、限深層迷宮、限單人、首領層不生效。
/// 不存檔的本次執行旗標＋風險勾選＋開始鈕；離開深宮／登出／停用／急停／封包座標對不上即解除。hook 只在本次執行中才啟用。
/// 🔴 特徵碼與封包位移來自 DeepDungeonHelper 的 API 13 相容層，<b>台服客戶端尚未實測</b>；任一個解不到或有歧義就整個不動作。
/// </remarks>
public sealed unsafe class DeepDungeonHeightOffset : TcModule
{
    public const string Command = "/tcddheight";

    /// <summary>ZoneClient.SendPacket 的函式開頭。</summary>
    private const string SendPacketSignature =
        "48 83 EC ?? 48 8B 89 ?? ?? ?? ?? 48 85 C9 74 ?? 44 89 44 24 ?? 4C 8D 44 24 ?? 44 89 4C 24 ?? 44 0F B6 4C 24 ?? ?? ?? ??";

    // mov dword ptr [rsp+??], 封包編號：編號是指令 +4 的 int32。前者先試國際服版，沒命中才試國服版。
    private const string FieldOpcodeSignature = "C7 44 24 ?? ?? ?? ?? ?? 44 8B CB 48 C7 44 24";
    private const string FieldOpcodeSignatureAlt = "C7 44 24 ?? ?? ?? ?? ?? F7 D9";
    private const string InstanceOpcodeSignature = "C7 44 24 ?? ?? ?? ?? ?? 48 8D 54 24 ?? 48 C7 44 24 ?? ?? ?? ?? ?? 0F 11 44 24";
    private const int OpcodeDisplacement = 4;

    /// <summary>只在這個遊戲版本作用；改版後封包格式可能不同，版本不符就不掃特徵碼、不建立 hook。</summary>
    private const string SupportedGameVersion = "2026.11.05.0000.0000";

    private const string DdhInternalName = "DeepDungeonHelper";
    private const long ConflictCheckIntervalMs = 1_000;

    public override string InternalName => "DeepDungeonHeightOffset";

    public override string DisplayName => "深層迷宮：手動高度偏移";

    public override string Description =>
        "移動時把回報給伺服器的角色高度加上固定偏移（±15 米）；自己畫面上的角色高度不變。" +
        "預設關；每次進深宮都要按「開始」，離開深宮、登出、重載或急停就自動解除。" +
        "只在深層迷宮、單人、非首領層生效。台服尚未實測，有帳號風險。";

    public override ModuleCategory Category => ModuleCategory.Combat;

    public override bool IsManualTrigger => true;

    public override bool HasConfigUI => true;

    private static DeepDungeonHeightOffsetConfig Config => Plugin.Instance.Config.DeepDungeonHeightOffset;

    // 回傳值與最後一個參數是原生的 1 位元組 bool；用 byte 免得被當成 4 位元組 BOOL 轉換。
    private delegate byte SendPacketDelegate(nint client, byte* packet, uint a3, uint a4, byte a5);

    private Hook<SendPacketDelegate>? hook;
    private ushort fieldOpcode;
    private ushort instanceOpcode;

    /// <summary>解析失敗的原因（空字串＝成功）。</summary>
    private string sigFailure = string.Empty;

    /// <summary>這一幀要套用的偏移與玩家位置；null＝不改。framework 執行緒整份換掉，detour 只讀。</summary>
    private sealed record ActiveOffset(float Offset, Vector3 PlayerPosition);

    private volatile ActiveOffset? active;

    // 由 detour 只存常數，記錄在 framework 執行緒寫。
    private volatile bool sawAdjusted;
    private volatile bool sawRejected;

    // 以下只在主執行緒讀寫。
    private bool armed;
    private bool riskAccepted; // 刻意不存檔：每次啟用模組都要重新勾選。
    private bool reportedAdjusted;
    private bool reportedRejected;
    private long nextConflictCheckMs;
    private string status = "未開始";

    public override ModuleNotice? RowNotice
    {
        get
        {
            if (!IsEnabled) return null;
            if (sigFailure.Length > 0)
                return new ModuleNotice(ModuleNoticeLevel.Warning, "這個版本沒有作用", sigFailure);
            return armed
                ? new ModuleNotice(ModuleNoticeLevel.Warning, "本次執行中", status)
                : new ModuleNotice(ModuleNoticeLevel.Unknown, "未開始（每趟要按開始）", $"指令 {Command} start。");
        }
    }

    protected override void OnEnable()
    {
        armed = false;
        riskAccepted = false;
        active = null;
        status = "未開始";
        Resolve();
        Svc.Framework.Update += OnFrameworkUpdate;
        Svc.ClientState.TerritoryChanged += OnTerritoryChanged;
        Svc.ClientState.Logout += OnLogout;
        Svc.Commands.AddHandler(Command, new CommandInfo(OnCommand)
        {
            HelpMessage = $"深層迷宮手動高度偏移：{Command} start＝開始本次執行、{Command} stop＝停止、{Command} -7＝設定偏移（米）、不帶參數＝顯示狀態",
        });
    }

    protected override void OnDisable()
    {
        Svc.Framework.Update -= OnFrameworkUpdate;
        Svc.ClientState.TerritoryChanged -= OnTerritoryChanged;
        Svc.ClientState.Logout -= OnLogout;
        Svc.Commands.RemoveHandler(Command);
        Disarm("模組停用", announce: false);
        active = null;
        hook?.Dispose();
        hook = null;
    }

    public override string? StopForFleetEmergency()
    {
        if (!armed) return null;
        Disarm("全艦隊急停", announce: false);
        return $"{DisplayName}（已解除本次執行）";
    }

    /// <summary>解析特徵碼並建立（但不啟用）hook；任何一步不確定就整個不掛。</summary>
    private void Resolve()
    {
        sigFailure = string.Empty;
        try
        {
            var gameVersion = GameVersionFile.Read(InternalName);
            if (gameVersion != SupportedGameVersion)
            {
                Fail($"遊戲版本 {gameVersion ?? "讀不到"} 不是支援的 {SupportedGameVersion}");
                return;
            }

            var hits = Svc.SigScanner.ScanAllText(SendPacketSignature);
            if (hits.Length != 1)
            {
                Fail($"送封包函式的特徵碼命中 {hits.Length} 次（要剛好 1 次）");
                return;
            }

            fieldOpcode = ReadOpcode(FieldOpcodeSignature);
            if (fieldOpcode == 0) fieldOpcode = ReadOpcode(FieldOpcodeSignatureAlt);
            instanceOpcode = ReadOpcode(InstanceOpcodeSignature);
            if (fieldOpcode == 0 || instanceOpcode == 0 || fieldOpcode == instanceOpcode)
            {
                Fail($"位置更新封包編號解不出來（一般 {fieldOpcode}、副本 {instanceOpcode}）");
                return;
            }

            hook = Svc.Hooks.HookFromAddress<SendPacketDelegate>(hits[0], Detour);
            Svc.Log.Information(
                $"[{InternalName}] 特徵碼解析完成：送封包函式 0x{hits[0]:X}、封包編號 一般 {fieldOpcode}／副本 {instanceOpcode}；開始本次執行才會啟用 hook。");
        }
        catch (Exception ex)
        {
            hook?.Dispose();
            hook = null;
            Fail($"特徵碼解析失敗：{ex.Message}");
        }
    }

    private void Fail(string reason)
    {
        sigFailure = reason;
        Svc.Log.Information($"[{InternalName}] {reason}，本模組不動作（不會掛 hook）。");
    }

    private ushort ReadOpcode(string signature)
    {
        var values = Svc.SigScanner.ScanAllText(signature)
            .Select(address => Marshal.ReadInt32(address + OpcodeDisplacement))
            .Distinct()
            .ToArray();
        Svc.Log.Information($"[{InternalName}] 封包編號候選（{signature}）：{(values.Length == 0 ? "無" : string.Join("、", values))}");
        return PositionPacketAdjust.SingleOpcode(values);
    }

    /// <summary>送封包的 detour：每個送出的封包都會走，不記錄、不配置記憶體、不碰遊戲物件。</summary>
    private byte Detour(nint client, byte* packet, uint a3, uint a4, byte a5)
    {
        var current = active;
        if (current != null && packet != null)
        {
            var opcode = *(ushort*)packet;
            var instance = opcode == instanceOpcode;
            if (instance || opcode == fieldOpcode)
            {
                if (PositionPacketAdjust.TryAdjust(packet, instance, current.Offset, current.PlayerPosition))
                    sawAdjusted = true;
                else
                {
                    active = null; // 認錯封包的可能性：當場停手，下一幀由主執行緒解除本次執行。
                    sawRejected = true;
                }
            }
        }

        return hook!.OriginalDisposeSafe(client, packet, a3, a4, a5);
    }

    private void OnTerritoryChanged(ushort territory)
    {
        active = null;
        if (armed && DeepDungeonGate.IntendedUseOf(territory) != DeepDungeonGate.DeepDungeonIntendedUse)
            Disarm("離開深層迷宮", announce: true);
    }

    private void OnLogout(int type, int code) => Disarm("登出", announce: false);

    private bool TryArm(out string reason)
    {
        reason = string.Empty;
        if (armed) return true;
        if (!riskAccepted) { reason = "請先到模組設定勾選「我了解風險」（每次啟用都要重勾）"; return false; }
        if (hook == null) { reason = sigFailure.Length > 0 ? sigFailure : "hook 沒有建立"; return false; }
        if (PositionPacketAdjust.EffectiveOffset(Config.OffsetMeters) == 0f) { reason = "偏移是 0，請先設定"; return false; }
        if (HasConflict()) { reason = "DeepDungeonHelper 已載入（或查不到），兩邊會重複偏移，請先停用它"; return false; }
        if (!Svc.ClientState.IsLoggedIn ||
            DeepDungeonGate.IntendedUseOf(Svc.ClientState.TerritoryType) != DeepDungeonGate.DeepDungeonIntendedUse)
        {
            reason = "不在深層迷宮裡";
            return false;
        }

        try
        {
            hook.Enable();
        }
        catch (Exception ex)
        {
            Svc.Log.Error(ex, $"[{InternalName}] 啟用 hook 失敗");
            reason = "啟用 hook 失敗";
            return false;
        }

        sawAdjusted = sawRejected = reportedAdjusted = reportedRejected = false;
        nextConflictCheckMs = 0;
        armed = true;
        status = "等待中";
        Svc.Log.Information($"[{InternalName}] 開始本次執行（偏移 {Config.OffsetMeters:+0.0;-0.0} 米）。");
        return true;
    }

    private void Disarm(string reason, bool announce)
    {
        if (!armed) return;
        armed = false;
        active = null; // 先歸零再停 hook：還在飛的呼叫拿到的是「不改」
        status = $"已停止（{reason}）";
        try
        {
            hook?.Disable();
        }
        catch (Exception ex)
        {
            Svc.Log.Error(ex, $"[{InternalName}] 停用 hook 失敗（偏移已歸零，不會再改封包）");
        }

        Svc.Log.Information($"[{InternalName}] 解除本次執行：{reason}。");
        if (announce) Svc.Chat.Print($"[TC Toolbox] 深層迷宮手動高度偏移已停止：{reason}。下一趟要再按開始。");
    }

    /// <summary>DeepDungeonHelper 也會改同一個封包；查不到（null）當成有衝突。</summary>
    private static bool HasConflict() => PluginPresence.IsLoaded(DdhInternalName) != false;

    private void OnFrameworkUpdate(IFramework framework)
    {
        if (!armed) return;

        var now = Environment.TickCount64;
        if (now >= nextConflictCheckMs)
        {
            nextConflictCheckMs = now + ConflictCheckIntervalMs;
            if (HasConflict())
            {
                Disarm("DeepDungeonHelper 已載入（或查不到）", announce: true);
                return;
            }
        }

        ReportOnce();
        if (sawRejected)
        {
            Disarm("封包座標與角色位置對不上", announce: true);
            return;
        }

        var gate = DeepDungeonGate.Evaluate(DeepDungeonGate.Capture(scanOtherPlayers: false), Options());
        var offset = PositionPacketAdjust.EffectiveOffset(Config.OffsetMeters);
        var local = Svc.Objects.LocalPlayer;
        if (gate != DeepDungeonGateResult.Pass || offset == 0f || local == null)
        {
            active = null;
            status = gate != DeepDungeonGateResult.Pass ? $"暫停：{DeepDungeonGate.Describe(gate)}" : "暫停：偏移是 0";
            return;
        }

        active = new ActiveOffset(offset, local.Position);
        status = $"生效中（{offset:+0.0;-0.0} 米）";
    }

    private void ReportOnce()
    {
        if (sawAdjusted && !reportedAdjusted)
        {
            reportedAdjusted = true;
            Svc.Log.Information($"[{InternalName}] 已改寫到位置更新封包。");
        }

        if (sawRejected && !reportedRejected)
        {
            reportedRejected = true;
            Svc.Log.Information($"[{InternalName}] 有位置更新封包的座標與角色位置對不上，已原樣送出（封包位移可能不符這一版）。");
        }
    }

    private static DeepDungeonGateOptions Options() => new(
        ExcludeBossFloors: true,
        SoloOnly: true,
        RequireIdle: false,
        RequireOutOfCombat: false,
        RequireNoOtherPlayers: false,
        FloorRanges: null,
        EmptyRangesMeansAll: true);

    private static void SetOffset(float value)
    {
        Config.OffsetMeters = PositionPacketAdjust.EffectiveOffset(MathF.Round(value * 10f) / 10f);
        Plugin.Instance.Config.Save();
    }

    private void OnCommand(string command, string arguments)
    {
        const string prefix = "[TC Toolbox] 深層迷宮手動高度偏移：";
        var arg = arguments.Trim().ToLowerInvariant();
        switch (arg)
        {
            case "start":
                Svc.Chat.Print(TryArm(out var reason)
                    ? $"{prefix}本次執行已開始（{Config.OffsetMeters:+0.0;-0.0} 米）。移動後才會送出新高度。"
                    : $"{prefix}沒有開始——{reason}。");
                return;
            case "stop":
                Disarm("手動停止", announce: false);
                Svc.Chat.Print($"{prefix}已停止。再移動一下，伺服器上的高度才會回到原位。");
                return;
            case "":
                Svc.Chat.Print($"{prefix}{(armed ? "本次執行中" : "未開始")}——{status}；設定 {Config.OffsetMeters:+0.0;-0.0;0.0} 米。");
                return;
        }

        if (float.TryParse(arg, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && float.IsFinite(value))
        {
            SetOffset(value);
            Svc.Chat.Print($"{prefix}偏移設為 {Config.OffsetMeters:+0.0;-0.0;0.0} 米（上限 ±{PositionPacketAdjust.MaxOffset:0}）。");
            return;
        }

        Svc.Chat.Print($"{prefix}看不懂「{arg}」。用法：{Command} start／stop／數字。");
    }

    public override void DrawConfig()
    {
        ImGui.TextColored(TcUi.ToneColor(TcTone.Error), "⚠ 會向伺服器回報與畫面不同的高度，可能被拉回、斷線或處分，後果自負。");
        ImGui.TextDisabled("台服尚未實測。只在深層迷宮、單人、非首領層生效；其他情況自動暫停。");
        if (sigFailure.Length > 0)
            ImGui.TextColored(TcUi.ToneColor(TcTone.Warning), $"沒有作用：{sigFailure}。");

        var offset = PositionPacketAdjust.EffectiveOffset(Config.OffsetMeters);
        ImGui.SetNextItemWidth(UiScale.Px(240f));
        if (ImGui.SliderFloat("高度偏移##ddHeightOffset", ref offset,
                -PositionPacketAdjust.MaxOffset, PositionPacketAdjust.MaxOffset, "%.1f 米"))
            Config.OffsetMeters = PositionPacketAdjust.EffectiveOffset(MathF.Round(offset * 10f) / 10f);
        if (ImGui.IsItemDeactivatedAfterEdit()) Plugin.Instance.Config.Save();
        if (ImGui.IsItemHovered())
            TcUi.Tooltip("負值＝往下、正值＝往上。改了之後要再移動一下才會送出新高度。");

        if (ImGui.Button("歸零##ddHeightZero")) SetOffset(0f);
        ImGui.SameLine();
        if (ImGui.Button("-7##ddHeightDown")) SetOffset(-7f);
        ImGui.SameLine();
        if (ImGui.Button("-3.0##ddHeightDown3")) SetOffset(-3f);
        if (ImGui.IsItemHovered()) TcUi.Tooltip("效果和 -7 差不多，偏移較小、較保守。");
        ImGui.SameLine();
        if (ImGui.Button("-2.6##ddHeightDown26")) SetOffset(-2.6f);
        if (ImGui.IsItemHovered()) TcUi.Tooltip("只影響仇恨（不容易被怪發現），仍然會被攻擊。");
        ImGui.SameLine();
        if (ImGui.Button("+11##ddHeightUp")) SetOffset(11f);

        ImGui.Separator();
        if (armed)
        {
            if (ImGui.Button("停止##ddHeightStop")) Disarm("手動停止", announce: false);
            ImGui.SameLine();
            ImGui.TextColored(TcUi.ToneColor(TcTone.Ok), $"本次執行中：{status}");
            ImGui.TextDisabled(sawAdjusted ? "本次已改寫到位置更新封包。" : "本次還沒有改寫到任何位置更新封包（移動後才會有）。");
        }
        else
        {
            ImGui.Checkbox("我了解風險：可能被拉回、斷線或處分帳號##ddHeightRisk", ref riskAccepted);
            if (ImGui.Button("開始##ddHeightStart") && !TryArm(out var reason))
                Svc.Chat.Print($"[TC Toolbox] 深層迷宮手動高度偏移：沒有開始——{reason}。");
            ImGui.SameLine();
            ImGui.TextDisabled($"未開始：{status}");
        }

        ImGui.TextDisabled($"指令：{Command} start／stop／數字。停止後再移動一下，伺服器上的高度才會回到原位。");
    }
}
