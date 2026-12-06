using System;
using System.Collections.Generic;

namespace TCToolbox.Core;

/// <summary>
/// Universalis 樞紐對其他插件開放的端點（前綴 <c>TCToolbox.Universalis.</c>，恆常註冊、與模組開關無關）。
/// </summary>
/// <remarks>
/// 🔴🔴 名稱與泛型型別是跨插件契約，訂閱端要逐字一致；要改型別一律開新名字（<c>.v2</c>），不改既有名字的型別。
/// 只用 BCL 型別、不用鏡像型別。處理函式在 <see cref="UniversalisHub"/>（整段 try/catch、永不擲、不寫逐次 log）。
/// 舊端點 <c>TCToolbox.Market.*</c> 在 <see cref="MarketPriceService"/>，名稱與型別不變。
/// </remarks>
internal sealed class UniversalisHubIpc : IDisposable
{
    public const string Prefix = "TCToolbox.Universalis.";
    public const string ApiVersionName = Prefix + "ApiVersion";
    public const string PeekName = Prefix + "Agg.Peek.v1";
    public const string PublishName = Prefix + "Agg.Publish.v1";
    public const string HealthName = Prefix + "Health.v1";
    public const string HealthReportName = Prefix + "Health.Report.v1";

    private readonly List<Action> unregister = [];

    public UniversalisHubIpc(UniversalisHub hub)
    {
        var version = Svc.PluginInterface.GetIpcProvider<int>(ApiVersionName);
        version.RegisterFunc(hub.IpcApiVersion);
        unregister.Add(version.UnregisterFunc);

        var peek = Svc.PluginInterface.GetIpcProvider<uint, uint[], long, string, string>(PeekName);
        peek.RegisterFunc(hub.IpcPeek);
        unregister.Add(peek.UnregisterFunc);

        var publish = Svc.PluginInterface.GetIpcProvider<uint, uint[], int, string, long, string, bool>(PublishName);
        publish.RegisterFunc(hub.IpcPublish);
        unregister.Add(publish.UnregisterFunc);

        var health = Svc.PluginInterface.GetIpcProvider<long>(HealthName);
        health.RegisterFunc(hub.IpcHealth);
        unregister.Add(health.UnregisterFunc);

        var report = Svc.PluginInterface.GetIpcProvider<int, int, string, bool>(HealthReportName);
        report.RegisterFunc(hub.IpcHealthReport);
        unregister.Add(report.UnregisterFunc);
    }

    public void Dispose()
    {
        foreach (var action in unregister)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                Svc.Log.Error(ex, "[UniversalisHub] 取消註冊 IPC 端點時發生例外");
            }
        }

        unregister.Clear();
    }
}
