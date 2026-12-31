using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace TCToolbox.Core;

// 本檔假設與契約：
// - 威脅等級表的唯一來源：前線目標面板與 IPC 端點讀同一份，等級規則只在 FrontlineThreat 一處。
// - 表在背景執行緒整份換掉、建好後不改 ⇒ 任何執行緒都可讀，IPC 端點不經框架執行緒閘門。
// - 有人要過表（面板或 IPC）之後，每次進前線重讀一次，讓上一場寫好的紀錄算得進去。

/// <summary>前線威脅等級表＋對其他插件開放的唯讀端點（恆常註冊，與模組開關無關）。</summary>
/// <remarks>
/// 🔴 端點名稱與泛型型別是跨插件契約；要改型別一律開新名字（<c>.v2</c>）。
/// <see cref="LevelOfName"/>：(名字, 原始伺服器 RowId) → 0..3；表還沒讀好回 -1（並開始讀）。
/// <see cref="MatchesName"/>：算進來的場數；表還沒讀好回 -1（並開始讀）。
/// </remarks>
internal sealed class FrontlineThreatSource : IDisposable
{
    public const string LevelOfName = "TCToolbox.FrontlineThreat.LevelOf.v1";
    public const string MatchesName = "TCToolbox.FrontlineThreat.Matches.v1";

    /// <summary>兩次讀檔至少隔這麼久（面板與換區事件常在同一次進場各要一次）。</summary>
    private const long MinReloadGapMs = 3000;

    private readonly string dir;
    private readonly List<Action> unregister = [];
    private volatile FrontlineThreatTable? table;
    private volatile bool wanted;
    private volatile bool disposed;
    private int loading;
    private long lastStartedAt = long.MinValue / 2;

    public FrontlineThreatSource()
    {
        dir = Path.Combine(Svc.PluginInterface.GetPluginConfigDirectory(), FrontlineRecordJson.DirName);
        Svc.ClientState.TerritoryChanged += OnTerritoryChanged;
    }

    /// <summary>null＝還沒讀過。</summary>
    public FrontlineThreatTable? Table => table;

    public bool Loading => Volatile.Read(ref loading) == 1;

    public void RegisterIpc()
    {
        var levelOf = Svc.PluginInterface.GetIpcProvider<string, int, int>(LevelOfName);
        levelOf.RegisterFunc(IpcLevelOf);
        unregister.Add(levelOf.UnregisterFunc);

        var matches = Svc.PluginInterface.GetIpcProvider<int>(MatchesName);
        matches.RegisterFunc(IpcMatches);
        unregister.Add(matches.UnregisterFunc);
    }

    /// <summary>任何執行緒可呼叫；正在讀或剛讀過就略過。</summary>
    public void RequestReload(string reason)
    {
        wanted = true;
        if (disposed || Interlocked.Exchange(ref loading, 1) == 1)
            return;
        var now = Environment.TickCount64;
        if (now - Interlocked.Read(ref lastStartedAt) < MinReloadGapMs && table != null)
        {
            Volatile.Write(ref loading, 0);
            return;
        }

        Interlocked.Exchange(ref lastStartedAt, now);
        _ = Task.Run(() =>
        {
            try
            {
                var loaded = FrontlineRecordJson.LoadAll(dir, out var unreadable, out var example);
                var since = FrontlineDayFilter.Cutoff(FrontlineThreat.WindowDays, DateTimeOffset.Now);
                var built = FrontlineThreat.Build(loaded.Select(x => x.Record), unreadable, since);
                table = built;
                if (!disposed)
                    Svc.Log.Information($"[FrontlineThreat] 威脅外框（{reason}）：近 {FrontlineThreat.WindowDays} 天 {built.Matches} 場前線紀錄、{built.Players} 名其他玩家；"
                        + $"3 級 {built.CountAt(3)}・2 級 {built.CountAt(2)}・1 級 {built.CountAt(1)} 人；較舊或沒有日期而不算 {built.OutOfWindow} 場"
                        + (unreadable > 0 ? $"；讀不到 {unreadable} 份（例：{example}）" : string.Empty) + "。");
            }
            catch (Exception ex)
            {
                table = FrontlineThreatTable.Empty;
                if (!disposed)
                    Svc.Log.Warning(ex, "[FrontlineThreat] 威脅外框：讀前線紀錄失敗，本次不畫外框。");
            }
            finally
            {
                Volatile.Write(ref loading, 0);
            }
        });
    }

    private void OnTerritoryChanged(ushort territory)
    {
        if (wanted && FrontlineObjectiveTracker.MapOf(territory) != FrontlineMap.None)
            RequestReload("進前線");
    }

    private int IpcLevelOf(string name, int world)
    {
        try
        {
            var t = table;
            if (t == null)
            {
                RequestReload("IPC");
                return -1;
            }

            return string.IsNullOrEmpty(name) ? 0 : t.LevelOf(name, world);
        }
        catch
        {
            return -1;
        }
    }

    private int IpcMatches()
    {
        try
        {
            var t = table;
            if (t == null)
            {
                RequestReload("IPC");
                return -1;
            }

            return t.Matches;
        }
        catch
        {
            return -1;
        }
    }

    public void Dispose()
    {
        disposed = true;
        Svc.ClientState.TerritoryChanged -= OnTerritoryChanged;
        foreach (var action in unregister)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                Svc.Log.Error(ex, "[FrontlineThreat] 取消註冊 IPC 端點時發生例外");
            }
        }

        unregister.Clear();
    }
}
