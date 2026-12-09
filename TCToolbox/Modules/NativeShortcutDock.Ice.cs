using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Interface.Utility.Raii;
using FFXIVClientStructs.FFXIV.Client.Game.WKS;
using TCToolbox.Core;
using TcUiKit;

namespace TCToolbox.Modules;

/// <summary>宇宙探索畫面（WKSHud）下方：「ICE 開始／停止」與使用者自填的「執行腳本」。</summary>
/// <remarks>
/// 🔴 機甲行動零自動化：任一機甲訊號成立、或讀不到機甲事件狀態，整條不畫；還沒判斷過也不畫。
/// ICE 自己的 <c>Enable</c> 不看機甲狀態（只有緊急返回與衝刺兩處看），所以擋在這一側。
/// 只畫在 WKSHud 外側、不按 ICE 會按的 WKSMission／WKSHud。
/// </remarks>
public sealed unsafe partial class NativeShortcutDock
{
    private const string IceInternalName = "ICE";

    /// <summary>台服執行檔裡所有 WKSMecha 開頭的視窗名（離線掃字串表；不是每個都一定是 addon，查不到的會回 null）。</summary>
    private static readonly string[] MechaAddonNames =
    [
        "WKSMechaEntry", "WKSMechaEntryAccept", "WKSMechaEntryScreen", "WKSMechaOperation",
        "WKSMechaOperationEntryAccept", "WKSMechaOperationEntryScreen", "WKSMechaOperationEntryUI",
    ];

    private bool? iceLoaded;

    private bool? iceRunning;

    /// <summary>機甲訊號判下來要不要藏。起始＝藏（還沒判斷過＝不給按）。</summary>
    private bool iceHiddenForMecha = true;

    private bool iceHideAnnounced;

    private void ResetIce()
    {
        iceLoaded = null;
        iceRunning = null;
        iceHiddenForMecha = true;
        iceHideAnnounced = false;
    }

    private void DrawIceButtons()
    {
        string? blocker = iceLoaded switch
        {
            null => "正在確認 ICE 有沒有載入…",
            false => "ICE 沒有安裝或沒有載入",
            _ => iceRunning == null ? "問不到 ICE 現在有沒有在跑" : null,
        };

        var running = iceRunning == true;
        var label = iceRunning == null ? "ICE ?###iceToggle" : running ? "ICE 停止###iceToggle" : "ICE 開始###iceToggle";
        var color = running ? new Vector4(0.62f, 0.22f, 0.18f, 1f) : new Vector4(0.18f, 0.48f, 0.24f, 1f);

        bool pressed;
        using (ImRaii.PushColor(ImGuiCol.Button, color, iceRunning != null))
        {
            pressed = DockButton(label, blocker,
                running ? "叫 ICE 停下來（ICE 的 IPC Disable，只停 ICE 自己的移動）。" : "叫 ICE 開始跑宇宙探索任務（等同 ICE 視窗的開始鈕）。");
        }

        if (pressed)
            Press(DockWindow.CosmicHud, running ? "ICE 停止" : "ICE 開始", running ? DockAction.IceStop : DockAction.IceStart);

        var script = Config.IceScriptCommand;
        if (string.IsNullOrWhiteSpace(script)) return;

        ImGui.SameLine();
        CommandButton(DockWindow.CosmicHud, "執行腳本", script, NativeShortcutRules.ScriptVerbs, "送出你在設定裡填的指令。");
    }

    private void PollIce()
    {
        UpdateMechaVisibility();

        iceLoaded = PluginPresence.IsLoaded(IceInternalName);
        iceRunning = iceLoaded == true && NativeShortcutIpc.TryIceIsRunning(out var running) ? running : null;
    }

    private void UpdateMechaVisibility()
    {
        var hide = NativeShortcutRules.ShouldHideForMecha(ReadMechaSignals(), out var reason);
        if (hide == iceHiddenForMecha && iceHideAnnounced) return;

        iceHiddenForMecha = hide;
        iceHideAnnounced = true;

        // 要使用者回報的診斷：「ICE 那條為什麼不見了／什麼時候回來」只能從這一行回推。
        Svc.Log.Information(hide
            ? $"[{InternalName}] 宇宙探索 ICE 快捷列不顯示：{reason}"
            : $"[{InternalName}] 宇宙探索 ICE 快捷列顯示（沒有偵測到機甲行動）");
    }

    /// <summary>讀這一輪的機甲訊號。只在框架執行緒呼叫；原生結構只讀模組的旗標純量，不解事件指標。</summary>
    private static MechaSignals ReadMechaSignals()
    {
        var addonVisible = false;
        foreach (var name in MechaAddonNames)
        {
            var addon = UiHelper.GetAddon(name);
            if (addon != null && addon->IsVisible)
            {
                addonVisible = true;
                break;
            }
        }

        return new MechaSignals(
            Svc.Condition[ConditionFlag.Unknown96],
            Svc.Condition[ConditionFlag.PilotingMech],
            addonVisible,
            ReadMechaModuleJoined());
    }

    /// <returns>已加入或駕駛過場中＝true；<see langword="null"/>＝讀不到（呼叫端當成「要藏」）。</returns>
    private static bool? ReadMechaModuleJoined()
    {
        try
        {
            var wks = WKSManager.Instance();
            if (wks == null || wks->MechaEventModule == null) return null;

            const WKSEventModuleFlag joined = WKSEventModuleFlag.IsJoined | WKSEventModuleFlag.PilotCutscenePlaying;
            return (wks->MechaEventModule->Flags & joined) != 0;
        }
        catch (InvalidOperationException)
        {
            // CS 解不出 WKSManager 的位址時擲這個（不是 AVE）；當成讀不到。
            return null;
        }
    }

    private void ExecuteIce(PendingPress press)
    {
        var start = press.Action == DockAction.IceStart;
        var action = start ? "ICE.Enable" : "ICE.Disable";

        if (PluginPresence.IsLoaded(IceInternalName) != true)
        {
            Fail(press, action, "ICE 沒有安裝或沒有載入");
            return;
        }

        if (start && NativeShortcutRules.ShouldHideForMecha(ReadMechaSignals(), out var reason))
        {
            Fail(press, action, $"機甲行動期間不提供（{reason}）");
            return;
        }

        var ok = start ? NativeShortcutIpc.TryIceEnable(out var error) : NativeShortcutIpc.TryIceDisable(out error);
        if (!ok)
        {
            Fail(press, action, error);
            return;
        }

        Log(press, action, "已送出");
    }

    private static void DrawIceScriptConfig()
    {
        using var indent = ImRaii.PushIndent();

        var script = Config.IceScriptCommand;
        ImGui.SetNextItemWidth(UiScale.Px(260f));
        if (ImGui.InputTextWithHint("執行腳本的指令##iceScript", "例：/snd run 腳本名（留空＝不顯示）", ref script, 256))
            Config.IceScriptCommand = script;
        if (ImGui.IsItemDeactivatedAfterEdit()) Plugin.Instance.Config.Save();

        if (string.IsNullOrWhiteSpace(Config.IceScriptCommand)) return;

        var check = NativeShortcutRules.CheckCommand(Config.IceScriptCommand, NativeShortcutRules.ScriptVerbs, null, out _);
        if (check == ShortcutCommandCheck.Ok) return;

        NativeShortcutRules.Split(Config.IceScriptCommand.Trim(), out var verb, out _);
        ImGui.TextColored(TcUi.ToneColor(TcTone.Warning),
            $"這行指令不會被送出：{NativeShortcutRules.Describe(check, verb)}（只接受 {string.Join("、", NativeShortcutRules.ScriptVerbs)} 開頭）");
    }
}
