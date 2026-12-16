using System;
using System.Reflection;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Ipc.Exceptions;

namespace TCToolbox.Core;

/// <summary>呼叫別的插件的 IPC 失敗時怎麼分類、怎麼記錄。各 <c>*Ipc</c> 包裝的 <c>catch</c> 都走這裡。</summary>
internal static class IpcFailure
{
    private const int LogIntervalMs = 60_000;

    /// <summary>這一類例外全部代表「這條 IPC 現在不能用」，而不是我們自己算錯。</summary>
    /// <remarks>
    /// 用在 <c>catch (Exception ex) when (IpcFailure.Is(ex))</c>：裸 <c>catch (Exception)</c> 會把本插件自己的程式錯誤
    /// 一起吞掉。提供端擲出的東西一律被 CallGate 的 <c>DynamicInvoke</c> 包成 <see cref="TargetInvocationException"/>。
    /// </remarks>
    public static bool Is(Exception ex) => ex is IpcError or TargetInvocationException or InvalidCastException;

    /// <summary>呼叫無參數的 IPC 函式。任何例外都吞掉並交給 <see cref="Report"/>，<paramref name="value"/> 留在 <see langword="default"/>、回 <see langword="false"/>。</summary>
    public static bool TryInvoke<TRet>(Lazy<ICallGateSubscriber<TRet>> gate, string source, string endpoint, out TRet value)
    {
        value = default!;

        try
        {
            value = gate.Value.InvokeFunc();
            return true;
        }
        catch (Exception ex)
        {
            Report(source, endpoint, ex);
            return false;
        }
    }

    /// <summary>同 <see cref="TryInvoke{TRet}"/>，給一個參數的 IPC 函式。</summary>
    public static bool TryInvoke<T1, TRet>(Lazy<ICallGateSubscriber<T1, TRet>> gate, T1 arg, string source, string endpoint, out TRet value)
    {
        value = default!;

        try
        {
            value = gate.Value.InvokeFunc(arg);
            return true;
        }
        catch (Exception ex)
        {
            Report(source, endpoint, ex);
            return false;
        }
    }

    /// <summary>對方沒裝／還沒註冊（<see cref="IpcError"/>）是正常狀態，不記；其餘同 <see cref="LogUnexpected"/>。</summary>
    public static void Report(string source, string endpoint, Exception ex)
    {
        if (ex is not IpcError) LogUnexpected(source, endpoint, ex);
    }

    /// <summary>記一行 Information（使用者回報用），同一端點 60 秒內只記一次。</summary>
    public static void LogUnexpected(string source, string endpoint, Exception ex)
    {
        if (!Throttle.Pass($"TCToolbox.{source}.Error.{endpoint}", LogIntervalMs)) return;

        Svc.Log.Information(
            $"[{source}] 呼叫 {endpoint} 時發生非預期例外（{LogIntervalMs / 1000} 秒內只報一次）：{ex}");
    }
}
