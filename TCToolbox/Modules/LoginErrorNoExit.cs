using System;
using System.Threading;
using Dalamud.Bindings.ImGui;
using Dalamud.Hooking;
using Dalamud.Interface.ImGuiNotification;
using FFXIVClientStructs.FFXIV.Component.GUI;
using TCToolbox.Core;
using TcUiKit;
using AtkValueType = FFXIVClientStructs.FFXIV.Component.GUI.ValueType;

namespace TCToolbox.Modules;

/// <summary>
/// 登入失敗不關遊戲：標題畫面登入階段連不上大廳時，按下錯誤視窗的確定改成回標題，不結束遊戲。
/// 機制：hook 錯誤視窗按下確定時遊戲呼叫的處理函式；錯誤值等於登入逾時時，改把自己堆疊上的
/// 「遊戲中斷線」值交給原函式。不寫遊戲記憶體、不送封包；判斷在 <see cref="LobbyErrorDecision"/>。
/// </summary>
/// <remarks>
/// 本檔假設：處理函式只在進入時讀一次錯誤值（之後不再碰該指標）＝換參數與原值行為相同；類別 ≥4 才結束遊戲。
/// 改版日離線驗證：<c>~/.claude/tools/sigscan/lobby_error_exit_check.py</c>（<c>status=ok</c> 才維持開放）。
/// 🔴 detour 跑在 AutoRetainer 按按鈕的同一條呼叫鏈上：例外越過 detour 攔不到，前後處理各自整段 try/catch，原函式恰好呼叫一次。
/// </remarks>
public sealed unsafe class LoginErrorNoExit : TcModule
{
    public override string InternalName => "LoginErrorNoExit";
    public override string DisplayName => "登入失敗不關遊戲";

    public override string Description =>
        "在標題畫面按「開始」卻連不上大廳時，遊戲原本會在你按下錯誤視窗的確定後自己結束；" +
        "開啟後改成回到標題畫面，讓 AutoRetainer 等插件可以重試登入。" +
        "認證失敗、維護中、遊戲中斷線等其他錯誤照遊戲原本處理。" +
        $"連續 {LobbyErrorDecision.MaxConsecutiveRewrites} 次失敗後退回原本的處理（結束遊戲）並跳通知提示你。";

    public override ModuleCategory Category => ModuleCategory.Misc;

    public override bool HasConfigUI => true;

    /// <summary>AgentLobby 錯誤視窗事件物件（agent+0x28）的 vtable 第 0 格。</summary>
    private const string HandlerSignature =
        "40 53 48 83 EC 30 48 8B D9 49 8B C8 E8 ?? ?? ?? ?? 8B D0 0F B7 C8 C1 EA 10 81 F9 F4 33 00 00";

    /// <summary>AgentLobby 建構子裡設定該事件物件 vtable 的地方；+0x10 那條 lea 指向 vtable。</summary>
    private const string AgentLobbyCtorSignature =
        "48 8D 05 ?? ?? ?? ?? C6 41 08 00 48 89 01 33 ED 48 8D 05 ?? ?? ?? ?? 48 89 51 10 48 89 41 28";

    private const int CtorVtableLeaOffset = 0x10;

    /// <summary>原函式只設 al，回傳值宣告成 byte（宣告成 bool 會讀到 rax 其餘位元組）。</summary>
    private delegate byte HandlerDelegate(nint evt, int result, AtkValue* value);

    private Hook<HandlerDelegate>? hook;

    /// <summary>本功能停用的原因（空字串＝沒停用）；只在 OnEnable 寫，列提示讀。</summary>
    private string disabledReason = string.Empty;

    /// <summary>上次登入成功之後的改寫次數；detour 與 Login 事件都會碰，一律 Interlocked。</summary>
    private int consecutiveRewrites;

    // 設定頁狀態行的快取：次數變了才重組字串。
    private int statusCount = -1;
    private string statusText = string.Empty;

    protected override void OnEnable()
    {
        disabledReason = string.Empty;
        Interlocked.Exchange(ref consecutiveRewrites, 0);

        var address = ResolveHandler(out var failure);
        if (address == nint.Zero)
        {
            disabledReason = failure;
            Svc.Log.Information(
                $"[{InternalName}] {failure}，本功能停用、不掛 hook（不影響其他模組）。這通常代表台服主程式改版、特徵碼需要更新。");
            return;
        }

        Svc.ClientState.Login += OnLogin;
        hook = Svc.Hooks.HookFromAddress<HandlerDelegate>(address, Detour);
        hook.Enable();
        Svc.Log.Information($"[{InternalName}] 已掛載，大廳錯誤處理函式位址 0x{address:X}。");
    }

    protected override void OnDisable()
    {
        Svc.ClientState.Login -= OnLogin;
        hook?.Dispose();
        hook = null;
    }

    /// <summary>特徵碼命中，且與 AgentLobby vtable 第 0 格交叉比對一致才回位址；否則回 0 並給原因。</summary>
    private static nint ResolveHandler(out string failure)
    {
        var scanner = Svc.SigScanner;
        if (!scanner.TryScanText(HandlerSignature, out var address) || address == nint.Zero)
        {
            failure = "找不到大廳錯誤處理函式的特徵碼";
            return nint.Zero;
        }

        if (!scanner.TryGetStaticAddressFromSig(AgentLobbyCtorSignature, out var vtable, CtorVtableLeaOffset)
            || vtable == nint.Zero)
        {
            failure = "找不到大廳錯誤視窗的 vtable（交叉比對用）";
            return nint.Zero;
        }

        // 只解參考落在主程式 .rdata 裡的位址：vtable 是唯讀映像資料，不是執行期配置的記憶體。
        var rdataStart = scanner.Module.BaseAddress + (nint)scanner.RDataSectionOffset;
        var rdataEnd = rdataStart + scanner.RDataSectionSize;
        if (vtable < rdataStart || vtable > rdataEnd - sizeof(nint))
        {
            failure = $"大廳錯誤視窗的 vtable 位址 0x{vtable:X} 不在主程式唯讀資料區";
            return nint.Zero;
        }

        var slot0 = *(nint*)vtable;
        if (slot0 != address)
        {
            failure = $"特徵碼命中 0x{address:X} 與 vtable 第 0 格 0x{slot0:X} 不一致";
            return nint.Zero;
        }

        failure = string.Empty;
        return address;
    }

    private void OnLogin()
    {
        var before = Interlocked.Exchange(ref consecutiveRewrites, 0);
        if (before > 0)
            Svc.Log.Information($"[{InternalName}] 登入成功，連續改寫次數歸零（先前改寫 {before} 次）。");
    }

    private static bool IsPlausiblePointer(AtkValue* value)
    {
        var p = (ulong)value;
        return p >= 0x10000 && p <= 0x00007FFFFFFFFFFF && (p & 7) == 0;
    }

    private byte Detour(nint evt, int result, AtkValue* value)
    {
        var h = hook;
        if (h == null) return 0;

        var action = LobbyErrorAction.Ignore;
        uint raw = 0;
        try
        {
            if (!Svc.ClientState.IsLoggedIn && IsPlausiblePointer(value) && value->Type == AtkValueType.UInt)
            {
                raw = value->UInt;
                action = LobbyErrorDecision.Decide(raw, Volatile.Read(ref consecutiveRewrites));
            }
        }
        catch
        {
            action = LobbyErrorAction.Ignore;
        }

        // 不用 new AtkValue()：CS 的無參數建構子會呼叫遊戲函式；也不 Dispose（UInt 沒有要釋放的東西）。
        AtkValue substitute = default;
        substitute.Type = AtkValueType.UInt;
        substitute.UInt = LobbyErrorDecision.InGameDisconnectValue;

        var ret = action == LobbyErrorAction.Rewrite
                      ? h.OriginalDisposeSafe(evt, result, &substitute)
                      : h.OriginalDisposeSafe(evt, result, value);

        // 呼叫原函式之後不再讀 value。
        try
        {
            Report(action, raw);
        }
        catch
        {
            // 記錄或通知失敗不影響遊戲行為。
        }

        return ret;
    }

    private void Report(LobbyErrorAction action, uint raw)
    {
        if (action == LobbyErrorAction.Ignore) return;

        var head = $"[{InternalName}] 大廳錯誤 0x{raw:X8}（類別 {LobbyErrorDecision.Category(raw)}、Error 列 {LobbyErrorDecision.Row(raw)}）";
        var cap = LobbyErrorDecision.MaxConsecutiveRewrites;
        switch (action)
        {
            case LobbyErrorAction.Rewrite:
                var n = Interlocked.Increment(ref consecutiveRewrites);
                Svc.Log.Information(
                    $"{head}：已改寫成遊戲中斷線（0x{LobbyErrorDecision.InGameDisconnectValue:X8}），回標題不結束遊戲；連續第 {n}/{cap} 次。");
                break;

            case LobbyErrorAction.PassThroughCapReached:
                Svc.Log.Information(
                    $"{head}：未改寫，連續 {Volatile.Read(ref consecutiveRewrites)} 次後仍未登入成功，退回遊戲原本處理（遊戲會結束）。");
                Svc.Notifications.AddNotification(new Notification
                {
                    Title = $"TC Toolbox：{DisplayName}",
                    Content = $"已連續 {cap} 次登入失敗，這次改回遊戲原本的處理：按下確定後遊戲會結束。",
                    Type = NotificationType.Warning,
                    RespectUiHidden = false,
                });
                break;

            case LobbyErrorAction.PassThrough:
                Svc.Log.Information(
                    $"{head}：未改寫（不在改寫範圍，照遊戲原本處理，遊戲會結束）；目前連續改寫 {Volatile.Read(ref consecutiveRewrites)}/{cap} 次。");
                break;
        }
    }

    public override void DrawConfig()
    {
        if (disabledReason.Length > 0)
        {
            TcUi.Status(TcTone.Warning, "功能停用（原因見列上提示）");
        }
        else
        {
            var n = Volatile.Read(ref consecutiveRewrites);
            if (n != statusCount)
            {
                statusCount = n;
                statusText = $"上次登入成功之後已改寫 {n}/{LobbyErrorDecision.MaxConsecutiveRewrites} 次";
            }

            TcUi.Status(TcTone.Unknown, statusText);
        }

        HelpText.Fold(
            "只處理標題畫面登入階段的網路逾時（Error 列 13001），把它當成遊戲中斷線交給遊戲處理。\n" +
            "只換掉交給遊戲的錯誤值，不寫遊戲記憶體、不送封包；每次處理都會在記錄檔留一行。\n" +
            "台服改版後特徵碼對不上時，本功能自動停用，遊戲照原本處理。");
    }

    /// <summary>特徵碼或交叉比對對不上而停用時，在模組列上就要看得見。</summary>
    /// <remarks>Draw 路徑上讀，不得擲例外——只讀兩個欄位。</remarks>
    public override ModuleNotice? RowNotice =>
        IsEnabled && disabledReason.Length > 0
            ? new ModuleNotice(ModuleNoticeLevel.Warning, "功能停用",
                               failureTooltip.Get(disabledReason, static f => $"{f}。台服改版後對不上時會是這個狀態；本模組不會改動任何東西，登入失敗照遊戲原本處理。"))
            : null;

    private readonly TextCache<string> failureTooltip = new();
}
