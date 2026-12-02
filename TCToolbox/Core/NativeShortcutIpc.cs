using System;
using System.Reflection;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Ipc.Exceptions;

namespace TCToolbox.Core;

/// <summary>
/// 原生視窗快捷列與資訊列開關用到的 IPC（ICE／Artisan／AutoHook／GatherBuddy Reborn）。
/// </summary>
/// <remarks>
/// 📌 端點名與型別照提供端原樣宣告（出處寫在每一支旁邊）；沒有回傳值的端點最後一個型別是 <c>object</c>。
/// 🔴 只在框架執行緒呼叫。Try 開頭的回 <see langword="false"/>＝問不到（沒裝、沒載入、版本太舊或對方擲例外），
/// 呼叫端要畫成「不知道」，不能當成「關著」。
/// </remarks>
internal static class NativeShortcutIpc
{
    private const int ErrorLogIntervalMs = 60_000;

    // ICE/IPC/IceCosmicExplorationIPC.cs：EzIPC.Init(this) 不帶前綴 ⇒ 前綴＝內部名 "ICE"
    private static readonly Lazy<ICallGateSubscriber<bool>> IceIsRunningGate =
        new(() => Svc.PluginInterface.GetIpcSubscriber<bool>("ICE.IsRunning"));

    private static readonly Lazy<ICallGateSubscriber<object>> IceEnableGate =
        new(() => Svc.PluginInterface.GetIpcSubscriber<object>("ICE.Enable"));

    private static readonly Lazy<ICallGateSubscriber<object>> IceDisableGate =
        new(() => Svc.PluginInterface.GetIpcSubscriber<object>("ICE.Disable"));

    // Artisan/IPC/IPC.cs GetIpcProvider<bool>("Artisan.IsListRunning")
    private static readonly Lazy<ICallGateSubscriber<bool>> ArtisanIsListRunningGate =
        new(() => Svc.PluginInterface.GetIpcSubscriber<bool>("Artisan.IsListRunning"));

    // AutoHook/IPC/AutoHookIPC.cs EzIPC.Init(this, "AutoHook")：GetPluginState＝使用者的開關、GetEffectivePluginState＝疊上租約後
    private static readonly Lazy<ICallGateSubscriber<bool>> AutoHookStateGate =
        new(() => Svc.PluginInterface.GetIpcSubscriber<bool>("AutoHook.GetPluginState"));

    private static readonly Lazy<ICallGateSubscriber<bool>> AutoHookEffectiveStateGate =
        new(() => Svc.PluginInterface.GetIpcSubscriber<bool>("AutoHook.GetEffectivePluginState"));

    // GatherBuddyReborn/GatherBuddy/Plugin/GatherBuddyIpc.cs EzIPC.Init(this, GatherBuddy.InternalName)；
    // 🔴 前綴取提供端常數 "GatherBuddyReborn"（大寫 B），不是 feed 的 InternalName 拼法。
    private const string GbrPrefix = "GatherBuddyReborn";

    private static readonly Lazy<ICallGateSubscriber<bool>> GbrIsEnabledGate =
        new(() => Svc.PluginInterface.GetIpcSubscriber<bool>(GbrPrefix + ".IsAutoGatherEnabled"));

    private static readonly Lazy<ICallGateSubscriber<string>> GbrStatusTextGate =
        new(() => Svc.PluginInterface.GetIpcSubscriber<string>(GbrPrefix + ".GetAutoGatherStatusText"));

    private static readonly Lazy<ICallGateSubscriber<bool, object>> GbrSetEnabledGate =
        new(() => Svc.PluginInterface.GetIpcSubscriber<bool, object>(GbrPrefix + ".SetAutoGatherEnabled"));

    public static bool TryIceIsRunning(out bool running) =>
        TryCall("ICE.IsRunning", static () => IceIsRunningGate.Value.InvokeFunc(), out running);

    public static bool TryIceEnable(out string error) =>
        TryAction("ICE.Enable", static () => IceEnableGate.Value.InvokeAction(), out error);

    public static bool TryIceDisable(out string error) =>
        TryAction("ICE.Disable", static () => IceDisableGate.Value.InvokeAction(), out error);

    public static bool TryArtisanIsListRunning(out bool running) =>
        TryCall("Artisan.IsListRunning", static () => ArtisanIsListRunningGate.Value.InvokeFunc(), out running);

    public static bool TryAutoHookState(out bool enabled) =>
        TryCall("AutoHook.GetPluginState", static () => AutoHookStateGate.Value.InvokeFunc(), out enabled);

    public static bool TryAutoHookEffectiveState(out bool enabled) =>
        TryCall("AutoHook.GetEffectivePluginState", static () => AutoHookEffectiveStateGate.Value.InvokeFunc(), out enabled);

    public static bool TryGbrIsAutoGatherEnabled(out bool enabled) =>
        TryCall("GatherBuddyReborn.IsAutoGatherEnabled", static () => GbrIsEnabledGate.Value.InvokeFunc(), out enabled);

    public static bool TryGbrStatusText(out string text) =>
        TryCall("GatherBuddyReborn.GetAutoGatherStatusText", static () => GbrStatusTextGate.Value.InvokeFunc() ?? string.Empty, out text);

    public static bool TryGbrSetAutoGatherEnabled(bool enabled, out string error) =>
        TryAction("GatherBuddyReborn.SetAutoGatherEnabled", () => GbrSetEnabledGate.Value.InvokeAction(enabled), out error);

    private static bool TryCall<T>(string endpoint, Func<T> call, out T value)
    {
        try
        {
            value = call();
            return true;
        }
        catch (IpcError)
        {
            // 沒裝／還沒載入／版本太舊是正常狀態，不寫記錄。
            value = default!;
            return false;
        }
        catch (TargetInvocationException ex)
        {
            // 🔴 提供端實作擲的例外被 CallGate 包成這一種，catch (IpcError) 攔不到。
            LogUnexpected(endpoint, ex.InnerException ?? ex);
            value = default!;
            return false;
        }
        catch (Exception ex)
        {
            LogUnexpected(endpoint, ex);
            value = default!;
            return false;
        }
    }

    private static bool TryAction(string endpoint, Action call, out string error)
    {
        try
        {
            call();
            error = string.Empty;
            return true;
        }
        catch (IpcError ex)
        {
            error = $"端點 {endpoint} 打不通（{ex.GetType().Name}）";
            return false;
        }
        catch (TargetInvocationException ex)
        {
            var inner = ex.InnerException ?? ex;
            error = $"{endpoint} 擲出 {inner.GetType().Name}：{inner.Message}";
            return false;
        }
        catch (Exception ex)
        {
            LogUnexpected(endpoint, ex);
            error = ex.Message;
            return false;
        }
    }

    private static void LogUnexpected(string endpoint, Exception ex)
    {
        if (!Throttle.Pass($"TCToolbox.NativeShortcutIpc.Error.{endpoint}", ErrorLogIntervalMs)) return;

        Svc.Log.Information(
            $"[NativeShortcutIpc] 呼叫 {endpoint} 時發生非預期例外（{ErrorLogIntervalMs / 1000} 秒內只報一次）：{ex}");
    }
}
