using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Plugin.Services;
using Dalamud.Utility;
using TCToolbox.Core;
using CSFramework = FFXIVClientStructs.FFXIV.Client.System.Framework.Framework;
using TcUiKit;

namespace TCToolbox.Modules;

/// <summary>
/// 角色設定單向同步：把來源角色資料夾裡選定的設定檔（快速鍵、套裝、角色設定…）複製到其他角色的資料夾。
/// </summary>
/// <remarks>
/// 🔴 只複製檔案：不 hook、不寫遊戲記憶體、不呼叫遊戲函式。遊戲每次登入角色時才讀該角色的檔，所以只在「登入別的角色期間」寫。
/// 🔴 執行緒：檔案 I/O 全在 <see cref="Task.Run(Action)"/>、整段 try/catch；設定只在框架執行緒改，背景結果經 <see cref="applyQueue"/> 交回。
/// 🔴 寫檔的禁令（來源、登入中的角色、剛登出還沒換人的角色）在 <see cref="CharacterSyncEngine.ApplyTargetFile"/> 裡，這裡只負責給對 Forbidden。
/// </remarks>
public sealed class CharacterSettingsSync : TcModule
{
    public const string ModuleInternalName = "CharacterSettingsSync";

    private const string BackupDirDisplay = @"%LOCALAPPDATA%\TCToolbox\CharacterSyncBackups";

    /// <summary>角色載入後等多久才自動同步：讓這次登入寫的檔（快速鍵、套裝）先寫完。</summary>
    private const int AutoSyncDelayMs = 10_000;

    private const int RetryDelayMs = 120_000;
    private const int MaxAutoRetries = 3;

    public override string InternalName => ModuleInternalName;

    public override string DisplayName => "角色設定單向同步";

    public override string Description =>
        "把一個來源角色的設定（快速鍵、套裝列表、角色設定等，可逐項勾選）單向複製到其他角色。" +
        "登入任一個非目標角色後約 10 秒自動同步，目標角色下次登入時套用；目標角色自己改的這些項目，下次同步會被來源蓋掉。" +
        "每次覆蓋前先把目標的設定檔整份備份（" + BackupDirDisplay + "），可以隨時還原。";

    public override ModuleCategory Category => ModuleCategory.Misc;

    public override bool HasConfigUI => true;

    private CharacterSettingsSyncConfig Config => Plugin.Instance.Config.CharacterSettingsSync;

    private int KeepSnapshots => Math.Clamp(Config.KeepSnapshots, 3, 20);

    private static Vector4 WarnColor => TcUi.ToneColor(TcTone.Warning);
    private static Vector4 OkColor => TcUi.ToneColor(TcTone.Ok);

    // ↓ 跨執行緒。
    private int generation;
    private int busy;
    private CancellationTokenSource? moduleCts;
    private readonly ConcurrentQueue<(int Gen, Action Apply)> applyQueue = new();
    private volatile List<(ulong Cid, DateTime DirWriteUtc)>? characters;
    private volatile string? actionMessage;
    private volatile string? pendingChat;
    private volatile IReadOnlyList<CharacterSyncPlan>? confirmPlans;
    private volatile bool openConfirmPopup;

    // ↓ 只在框架執行緒讀寫。
    private string? userDir;
    private string? backupRoot;
    private string? setupError;
    private bool setupTried;
    private long nextTickMs;
    private ulong currentCid;
    private ulong lastLoggedOutCid;
    private bool loginEventSeen;
    private CancellationTokenSource? sessionCts;
    private long autoSyncAtMs;
    private int autoRetries;
    private bool missedCheckPending;
    private readonly HashSet<ulong> nameLookupTried = [];
    private ulong restorePopupCid;

    protected override void OnEnable()
    {
        Interlocked.Increment(ref generation);
        moduleCts = new CancellationTokenSource();
        ResetSession();
        lastLoggedOutCid = 0;
        setupTried = false;
        setupError = null;
        userDir = null;
        characters = null;
        actionMessage = null;
        pendingChat = null;
        confirmPlans = null;
        nameLookupTried.Clear();
        Svc.ClientState.Login += OnLogin;
        Svc.ClientState.Logout += OnLogout;
        Svc.Framework.Update += OnUpdate;
    }

    protected override void OnDisable()
    {
        Svc.Framework.Update -= OnUpdate;
        Svc.ClientState.Login -= OnLogin;
        Svc.ClientState.Logout -= OnLogout;
        Interlocked.Increment(ref generation);
        Interlocked.Exchange(ref moduleCts, null)?.Cancel();
        ResetSession();
        while (applyQueue.TryDequeue(out _))
        {
        }
    }

    private void ResetSession()
    {
        sessionCts?.Cancel();
        sessionCts = null;
        currentCid = 0;
        autoSyncAtMs = 0;
        autoRetries = 0;
        missedCheckPending = false;
    }

    private void OnLogin() => loginEventSeen = true;

    private void OnLogout(int type, int code)
    {
        if (currentCid != 0) lastLoggedOutCid = currentCid;
        // 登出後下一個角色隨時開始讀檔：進行中的同步在下一次改名前停下。
        ResetSession();
    }

    /// <summary>框架執行緒：讀一次遊戲設定資料夾位置（只抄字串，不留指標）。</summary>
    private unsafe void EnsureSetup()
    {
        if (setupTried) return;
        setupTried = true;
        try
        {
            var fw = CSFramework.Instance();
            var path = fw == null ? null : fw->UserPathString;
            // 位置讀錯時不會剛好有 FFXIV.cfg：用它確認真的是遊戲的設定資料夾。
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || !File.Exists(Path.Combine(path, "FFXIV.cfg")))
            {
                setupError = "認不出遊戲的設定資料夾（找不到 FFXIV.cfg）";
                return;
            }

            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(local))
            {
                setupError = "取不到 %LOCALAPPDATA%";
                return;
            }

            var root = Path.Combine(local, "TCToolbox", "CharacterSyncBackups");
            if (ConfigBackupEngine.IsInside(root, path) || ConfigBackupEngine.IsInside(path, root))
            {
                setupError = "備份位置和遊戲設定資料夾重疊";
                return;
            }

            userDir = Path.GetFullPath(path);
            backupRoot = root;
            StartCharacterScan();
        }
        catch (Exception ex)
        {
            setupError = $"讀不到遊戲設定資料夾的位置（{ex.GetType().Name}）";
        }
        finally
        {
            if (setupError != null) Svc.Log.Warning($"[{ModuleInternalName}] 無法啟用：{setupError}");
        }
    }

    private void OnUpdate(IFramework framework)
    {
        var gen = Volatile.Read(ref generation);
        while (applyQueue.TryDequeue(out var a))
        {
            if (a.Gen != gen) continue;
            try
            {
                a.Apply();
            }
            catch (Exception ex)
            {
                Svc.Log.Warning($"[{ModuleInternalName}] 套用背景結果失敗：{ex.GetType().Name}：{ex.Message}");
            }
        }

        var now = Environment.TickCount64;
        if (now < nextTickMs) return;
        nextTickMs = now + 1_000;

        EnsureSetup();
        if (userDir == null) return;

        if (!Svc.ClientState.IsLoggedIn) return;
        if (pendingChat is { } chat)
        {
            pendingChat = null;
            Svc.Chat.Print(chat);
        }

        if (currentCid == 0)
        {
            if (!Svc.PlayerState.IsLoaded || Svc.PlayerState.ContentId == 0) return;
            OnCharacterReady(Svc.PlayerState.ContentId, now);
        }

        if (missedCheckPending && StartJob(JobKind.MissedCheck, "login", currentCid)) missedCheckPending = false;

        if (autoSyncAtMs != 0 && now >= autoSyncAtMs && Config.AutoSync && HasRunnableTargets())
        {
            var match = CurrentFolderMatches();
            if (match == false)
            {
                autoSyncAtMs = 0;
                actionMessage = FolderMismatchText;
                Svc.Log.Warning($"[{ModuleInternalName}] {FolderMismatchText}");
            }
            else if (match == true && StartJob(JobKind.Sync, "auto"))
            {
                autoSyncAtMs = 0;
            }
        }
    }

    private const string FolderMismatchText = "登入中角色的 ID 對不上任何角色資料夾，認不出哪個資料夾正在使用，這一場不同步、不還原。";

    /// <summary>登入中角色的資料夾有沒有在清單裡；<c>null</c>＝清單還沒列好。</summary>
    /// <remarks>對不上時 Forbidden 擋不到真正登入中的那個資料夾，所以整場不寫。</remarks>
    private bool? CurrentFolderMatches() =>
        currentCid == 0 ? true : characters is { } list ? list.Any(c => c.Cid == currentCid) : null;

    private void OnCharacterReady(ulong cid, long now)
    {
        currentCid = cid;
        sessionCts = new CancellationTokenSource();
        autoSyncAtMs = now + AutoSyncDelayMs;
        autoRetries = 0;
        StartCharacterScan();

        var name = Svc.PlayerState.CharacterName;
        var world = Svc.PlayerState.HomeWorld.ValueNullable?.Name.ExtractText();
        if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(world))
        {
            var label = $"{name}＠{world}";
            if (!Config.KnownNames.TryGetValue(cid, out var old) || old != label)
            {
                Config.KnownNames[cid] = label;
                Plugin.Instance.Config.Save();
            }
        }

        // 插件中途載入（不是真的登入）不提示：那一場早就讀完設定了。
        missedCheckPending = loginEventSeen && FindTarget(cid) is { Confirmed: true, Items.Count: > 0 } && Config.SourceCid != 0;
        loginEventSeen = false;
    }

    // 下面這幾個查詢在設定畫面每幀、每個角色列都會跑：走 List 的底層 span（與 LINQ 對 List 的走法相同），不配置委派與閉包。
    private CharacterSyncTargetConfig? FindTarget(ulong cid)
    {
        foreach (var t in CollectionsMarshal.AsSpan(Config.Targets))
        {
            if (t.Cid == cid) return t;
        }

        return null;
    }

    private bool HasRunnableTargets()
    {
        var source = Config.SourceCid;
        if (source == 0) return false;
        foreach (var t in CollectionsMarshal.AsSpan(Config.Targets))
        {
            if (t.Confirmed && t.Items.Count > 0 && t.Cid != source) return true;
        }

        return false;
    }

    private int CountUnconfirmedTargets()
    {
        var source = Config.SourceCid;
        var count = 0;
        foreach (var t in CollectionsMarshal.AsSpan(Config.Targets))
        {
            if (!t.Confirmed && t.Items.Count > 0 && t.Cid != source) count++;
        }

        return count;
    }

    /// <summary>目標勾著、上次結果是「下次再試／沒同步」的項目數。</summary>
    private static int CountFailedItems(CharacterSyncTargetConfig target)
    {
        var count = 0;
        foreach (var (item, state) in target.LastItems)
        {
            if (target.Items.Contains(item) && state.Kind is CharacterSyncOutcomeKind.Retry or CharacterSyncOutcomeKind.Blocked) count++;
        }

        return count;
    }

    private readonly Dictionary<ulong, string> unnamedLabels = [];

    private string Label(ulong cid)
    {
        if (Config.KnownNames.TryGetValue(cid, out var n) && !string.IsNullOrEmpty(n)) return n;
        if (!unnamedLabels.TryGetValue(cid, out var label))
            unnamedLabels[cid] = label = $"未記錄名稱（…{cid & 0xFFFF:X4}）";
        return label;
    }

    private enum JobKind
    {
        Sync,
        Plan,
        Restore,
        MissedCheck,
    }

    private sealed record TargetSnapshot(ulong Cid, List<CharacterSyncItem> Items, bool Confirmed, Dictionary<CharacterSyncItem, string> Delivered,
        Dictionary<CharacterSyncItem, CharacterSyncItemState> LastItems);

    /// <summary>框架執行緒：排一件背景工作；已有工作在跑就回 false。</summary>
    private bool StartJob(JobKind kind, string trigger, ulong cid = 0, CharacterSyncRestoreKind restoreKind = default)
    {
        if (userDir == null || backupRoot == null || moduleCts == null) return false;
        if (kind != JobKind.Restore && Config.SourceCid == 0) return false;
        if (kind is JobKind.Sync or JobKind.Restore && CurrentFolderMatches() != true) return false;
        if (Interlocked.CompareExchange(ref busy, 1, 0) != 0) return false;

        // 登入中：只禁目前的角色；沒登入：剛登出的那個資料還在遊戲記憶體裡，換人登入前不寫。
        var forbidden = new HashSet<ulong> { 0 };
        if (currentCid != 0) forbidden.Add(currentCid);
        else if (lastLoggedOutCid != 0) forbidden.Add(lastLoggedOutCid);

        var linked = sessionCts != null ? CancellationTokenSource.CreateLinkedTokenSource(moduleCts.Token, sessionCts.Token) : null;
        var token = linked?.Token ?? moduleCts.Token;
        var ctx = new CharacterSyncContext
        {
            UserDir = userDir, SourceCid = Config.SourceCid, Forbidden = forbidden, BackupRoot = backupRoot,
            KeepSnapshots = KeepSnapshots, Token = token,
        };
        var targets = Config.Targets
            .Where(t => t.Cid != 0)
            .Select(t => new TargetSnapshot(t.Cid, [..t.Items.Where(CharacterSyncEngine.IsKnownItem).Distinct()], t.Confirmed,
                new Dictionary<CharacterSyncItem, string>(t.DeliveredSha), new Dictionary<CharacterSyncItem, CharacterSyncItemState>(t.LastItems)))
            .ToList();
        var labels = new Dictionary<ulong, string>();
        foreach (var t in targets) labels[t.Cid] = Label(t.Cid);
        labels[cid] = Label(cid);
        labels[Config.SourceCid] = Label(Config.SourceCid);
        var gen = Volatile.Read(ref generation);

        _ = Task.Run(() =>
        {
            try
            {
                switch (kind)
                {
                    case JobKind.Sync:
                        RunSync(ctx, targets, labels, trigger, gen);
                        break;
                    case JobKind.Plan:
                        RunPlan(ctx, targets, gen);
                        break;
                    case JobKind.Restore:
                        RunRestore(ctx, cid, restoreKind, labels, gen);
                        break;
                    case JobKind.MissedCheck:
                        RunMissedCheck(ctx, targets.FirstOrDefault(t => t.Cid == cid), labels, gen);
                        break;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                Svc.Log.Information($"[{ModuleInternalName}] 工作中止（登出或停用），下次再試");
            }
            catch (Exception ex)
            {
                Svc.Log.Warning($"[{ModuleInternalName}] 背景工作失敗：{ex.GetType().Name}：{Sanitize(ex.Message)}");
                if (gen == Volatile.Read(ref generation)) actionMessage = $"失敗：{ex.GetType().Name}：{Sanitize(ex.Message)}";
            }
            finally
            {
                linked?.Dispose();
                Interlocked.Exchange(ref busy, 0);
                ScanCharacters(ctx.UserDir, gen);
            }
        });
        return true;
    }

    private void StartCharacterScan()
    {
        var dir = userDir;
        var gen = Volatile.Read(ref generation);
        if (dir != null) _ = Task.Run(() => ScanCharacters(dir, gen));
    }

    /// <summary>背景執行緒：列出角色資料夾。只列目錄、不開檔。</summary>
    private void ScanCharacters(string dir, int gen)
    {
        try
        {
            var list = CharacterSyncEngine.ListCharacters(dir);
            if (gen == Volatile.Read(ref generation)) characters = list;
        }
        catch (Exception ex)
        {
            Svc.Log.Information($"[{ModuleInternalName}] 列出角色資料夾失敗：{ex.GetType().Name}：{Sanitize(ex.Message)}");
        }
    }

    /// <summary>背景執行緒：同步所有已確認的目標。</summary>
    private void RunSync(CharacterSyncContext ctx, List<TargetSnapshot> targets, Dictionary<ulong, string> labels, string trigger, int gen)
    {
        var runnable = targets.Where(t => t.Confirmed && t.Items.Count > 0 && t.Cid != ctx.SourceCid && !ctx.Forbidden.Contains(t.Cid)).ToList();
        if (runnable.Count == 0) return;

        var sources = CharacterSyncEngine.ReadSources(ctx, runnable.SelectMany(t => t.Items));
        foreach (var s in sources.Values.Where(s => s.Data == null))
            Svc.Log.Information($"[{ModuleInternalName}] 來源 {labels[ctx.SourceCid]} 的{CharacterSyncEngine.Info(s.Item).Label}：{s.Failure}");

        var results = new List<CharacterSyncTargetResult>();
        foreach (var t in runnable)
        {
            if (ctx.Token.IsCancellationRequested) break;
            var r = CharacterSyncEngine.SyncTarget(ctx, t.Cid, t.Items, sources);
            results.Add(r);
            Svc.Log.Information($"[{ModuleInternalName}] {TriggerText(trigger)}同步 {labels[ctx.SourceCid]} → {labels[t.Cid]}：{Summarize(r)}");
        }

        if (ctx.Token.IsCancellationRequested && results.Count < runnable.Count)
            Svc.Log.Information($"[{ModuleInternalName}] 登出或停用，剩下 {runnable.Count - results.Count} 個目標這次沒同步，下次再試");

        var nowTicks = DateTime.UtcNow.Ticks;
        applyQueue.Enqueue((gen, () => ApplyResults(results, nowTicks, trigger)));
    }

    /// <summary>框架執行緒：把同步結果寫進設定。</summary>
    private void ApplyResults(List<CharacterSyncTargetResult> results, long nowTicks, string trigger)
    {
        var anyRetry = false;
        foreach (var r in results)
        {
            anyRetry |= r.HasRetry;
            if (FindTarget(r.Cid) is not { } t) continue;
            t.LastRunUtcTicks = nowTicks;
            t.LastProblem = r.TargetProblem == null ? null : Sanitize(r.TargetProblem);
            foreach (var o in r.Items)
            {
                t.LastItems[o.Item] = new CharacterSyncItemState { Kind = o.Kind, Detail = Sanitize(o.Detail) };
                if (o.DeliveredSha != null) t.DeliveredSha[o.Item] = o.DeliveredSha;
            }

            if (r.Items.Any(o => o.Kind == CharacterSyncOutcomeKind.Synced)) t.LastWrittenUtcTicks = nowTicks;
        }

        Plugin.Instance.Config.Save();
        var synced = results.Count(r => r.TargetProblem == null && r.Items.All(i => i.Kind is CharacterSyncOutcomeKind.Synced or CharacterSyncOutcomeKind.Same));
        actionMessage = $"{TriggerText(trigger)}同步完成：{results.Count} 個目標，{synced} 個完整同步" +
                        (results.Count > synced ? $"，{results.Count - synced} 個有項目沒同步（看列上的狀態）" : string.Empty) + "。";

        if (anyRetry && currentCid != 0 && autoRetries < MaxAutoRetries)
        {
            autoRetries++;
            autoSyncAtMs = Environment.TickCount64 + RetryDelayMs;
        }
    }

    /// <summary>背景執行緒：試算還沒確認的目標會被蓋掉哪些檔。</summary>
    private void RunPlan(CharacterSyncContext ctx, List<TargetSnapshot> targets, int gen)
    {
        var pending = targets.Where(t => !t.Confirmed && t.Items.Count > 0 && t.Cid != ctx.SourceCid).ToList();
        var sources = CharacterSyncEngine.ReadSources(ctx, pending.SelectMany(t => t.Items));
        var plans = pending.Select(t => CharacterSyncEngine.PlanTarget(ctx, t.Cid, t.Items, sources)).ToList();
        if (gen != Volatile.Read(ref generation)) return;
        confirmPlans = plans;
        openConfirmPopup = true;
    }

    private void RunRestore(CharacterSyncContext ctx, ulong cid, CharacterSyncRestoreKind kind, Dictionary<ulong, string> labels, int gen)
    {
        var r = CharacterSyncEngine.RestoreTarget(ctx, cid, kind);
        var what = kind == CharacterSyncRestoreKind.BeforeFirstSync ? "加入同步前" : "最近一次同步前";
        var msg = r.TargetProblem == null && r.Items.All(i => i.Kind is CharacterSyncOutcomeKind.Synced or CharacterSyncOutcomeKind.Same)
            ? $"已把 {labels[cid]} 還原到{what}的設定（{Summarize(r)}）。這個角色的同步已暫停，要恢復請重新確認。"
            : $"{labels[cid]} 沒有還原完整：{Summarize(r)}";
        Svc.Log.Information($"[{ModuleInternalName}] 還原 {labels[cid]}（{what}）：{Summarize(r)}");
        var restored = r.Items.Where(i => i.Kind == CharacterSyncOutcomeKind.Synced).Select(i => i.Item).ToList();
        applyQueue.Enqueue((gen, () =>
        {
            actionMessage = msg;
            if (FindTarget(cid) is not { } t || restored.Count == 0) return;
            // 還原後不暫停的話，下一次同步又會把剛還原的內容蓋掉。
            t.Confirmed = false;
            foreach (var item in restored) t.DeliveredSha.Remove(item);
            Plugin.Instance.Config.Save();
        }));
    }

    /// <summary>背景執行緒：目標角色剛登入，檢查這次是不是用了舊設定。</summary>
    private void RunMissedCheck(CharacterSyncContext ctx, TargetSnapshot? target, Dictionary<ulong, string> labels, int gen)
    {
        if (target == null || target.Items.Count == 0) return;
        var sources = CharacterSyncEngine.ReadSources(ctx, target.Items);
        var missed = CharacterSyncEngine.MissedItems(target.Items, target.Delivered, sources);
        var lastFailed = target.LastItems
            .Where(kv => target.Items.Contains(kv.Key) && kv.Value.Kind is CharacterSyncOutcomeKind.Retry or CharacterSyncOutcomeKind.Blocked)
            .Where(kv => missed.All(m => m.Item != kv.Key))
            .Select(kv => (kv.Key, $"上次沒同步成：{kv.Value.Detail}"))
            .ToList();
        var all = missed.Concat(lastFailed).ToList();
        if (all.Count == 0)
        {
            Svc.Log.Information($"[{ModuleInternalName}] {labels[target.Cid]} 登入：同步的項目都是最新的");
            return;
        }

        var parts = all.GroupBy(x => x.Item2).Select(g =>
            $"{string.Join("、", g.Select(x => CharacterSyncEngine.Info(x.Item1).Label))}（{g.Key}）");
        var text = string.Join("；", parts);
        Svc.Log.Information($"[{ModuleInternalName}] {labels[target.Cid]} 登入時用的是舊設定：{text}");
        if (gen != Volatile.Read(ref generation)) return;
        pendingChat = $"[TC Toolbox] 角色設定單向同步：這個角色這次登入用的還是舊的 {text}。" +
                      "同步只在登入其他角色時進行；下次登入其他角色會再試，之後登入這個角色就會套用。";
    }

    private static string Summarize(CharacterSyncTargetResult r)
    {
        var parts = new List<string>();
        if (r.TargetProblem != null) parts.Add(r.TargetProblem);
        foreach (var g in r.Items.GroupBy(i => (i.Kind, i.Kind is CharacterSyncOutcomeKind.Synced or CharacterSyncOutcomeKind.Same ? string.Empty : i.Detail)))
        {
            var names = string.Join("、", g.Select(i => CharacterSyncEngine.Info(i.Item).Label));
            parts.Add(g.Key.Kind switch
            {
                CharacterSyncOutcomeKind.Synced => $"{names} 已寫入",
                CharacterSyncOutcomeKind.Same => $"{names} 本來就一樣",
                CharacterSyncOutcomeKind.Retry => $"{names} 這次沒同步（{g.Key.Item2}，下次再試）",
                CharacterSyncOutcomeKind.Blocked => $"{names} 沒同步（{g.Key.Item2}）",
                _ => $"{names} 不知道結果",
            });
        }

        return Sanitize(parts.Count == 0 ? "沒有要同步的項目" : string.Join("；", parts));
    }

    private static string TriggerText(string trigger) => trigger switch
    {
        "auto" => "自動",
        "manual" => "手動",
        _ => string.Empty,
    };

    /// <summary>例外訊息可能帶含帳號名的完整路徑，寫進 log／畫面前換成代稱。</summary>
    private static string Sanitize(string message)
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrEmpty(profile) ? message : message.Replace(profile, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
    }

    public override ModuleNotice? RowNotice
    {
        get
        {
            if (!IsEnabled) return null;
            if (setupError != null) return new ModuleNotice(ModuleNoticeLevel.Warning, "無法同步", setupError);
            var source = Config.SourceCid;
            if (source == 0) return new ModuleNotice(ModuleNoticeLevel.Unknown, "還沒選來源角色", "展開設定選來源角色與目標角色。");

            // 主視窗每幀都讀：一趟迴圈數完，不建清單、不配置委派。
            var targets = 0;
            var unconfirmed = 0;
            var failed = 0;
            var neverRun = false;
            foreach (var t in CollectionsMarshal.AsSpan(Config.Targets))
            {
                if (t.Cid == source || t.Items.Count == 0) continue;
                targets++;
                if (!t.Confirmed) unconfirmed++;
                if (t.LastProblem != null || CountFailedItems(t) > 0) failed++;
                if (t.LastRunUtcTicks == 0) neverRun = true;
            }

            if (targets == 0) return new ModuleNotice(ModuleNoticeLevel.Unknown, "還沒選目標角色", "展開設定勾選要同步的角色與項目。");
            if (unconfirmed > 0)
                return new ModuleNotice(ModuleNoticeLevel.Unknown, CountText(ref unconfirmedText, unconfirmed, static n => $"{n} 個目標等你確認"),
                    "第一次覆蓋前要你看過會蓋掉哪些檔並按確認；沒確認的角色不會被寫入。");
            if (failed > 0)
                return new ModuleNotice(ModuleNoticeLevel.Warning, CountText(ref failedText, failed, static n => $"{n} 個目標上次沒同步完整"), "展開設定看各角色列上的狀態。");
            if (neverRun)
                return new ModuleNotice(ModuleNoticeLevel.Unknown, "有目標還沒同步過", "登入任一個非目標角色後約 10 秒會自動同步。");
            return null;
        }
    }

    private (int Count, string Text) unconfirmedText;
    private (int Count, string Text) failedText;

    /// <summary>帶數字的列上提示：數字沒變就沿用上次組好的字串。</summary>
    private static string CountText(ref (int Count, string Text) cache, int count, Func<int, string> build)
    {
        if (cache.Text == null || cache.Count != count) cache = (count, build(count));
        return cache.Text;
    }

    public override void DrawConfig()
    {
        if (setupError != null)
        {
            ImGui.TextColored(WarnColor, $"無法同步：{setupError}");
            return;
        }

        if (userDir == null)
        {
            ImGui.TextDisabled("準備中…");
            return;
        }

        HelpText.Fold(
            "單向：只會把來源角色的設定複製到目標角色，目標角色自己改的這些項目，下次同步會被來源蓋掉。\n" +
            "什麼時候同步：遊戲每次登入角色時才讀那個角色的設定檔，所以在你登入任一個「不是目標」的角色後約 10 秒自動同步，" +
            "目標角色下次登入時套用。正在登入中的角色不會被寫入；同步不會改到來源角色。\n" +
            "來源角色登入中改的設定，遊戲要在登出（或換區、過場）時才寫進檔案，所以會在之後的同步才帶過去。\n" +
            "安全：每次覆蓋前把目標角色的設定檔整份備份，第一次加入時另外留一份「加入同步前」的備份；檔案被遊戲開著就跳過、下次再試，" +
            "同一個角色有一個檔寫不進去，這次已寫的會換回原樣。\n" +
            "遊戲內建的「複製角色設定」（角色選擇畫面的設定備份選單）可以一次整份複製到一個角色，但不能挑項目、只列最近登入的 8 個角色。");

        DrawSourceAndOptions();
        ImGui.Separator();
        DrawTargetsTable();
        DrawExcluded();

        if (actionMessage is { } msg)
        {
            ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X);
            ImGui.TextUnformatted(msg);
            ImGui.PopTextWrapPos();
        }

        DrawConfirmPopup();
    }

    private void DrawSourceAndOptions()
    {
        var chars = characters;
        var running = Volatile.Read(ref busy) == 1;

        ImGui.TextUnformatted("來源角色：");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(UiScale.Px(260f));
        var preview = Config.SourceCid == 0 ? "（還沒選）" : Label(Config.SourceCid);
        if (ImGui.BeginCombo("##charsyncSource", preview))
        {
            try
            {
                foreach (var (cid, _) in chars ?? [])
                {
                    if (ImGui.Selectable($"{Label(cid)}##src{cid}", cid == Config.SourceCid) && cid != Config.SourceCid)
                    {
                        Config.SourceCid = cid;
                        Config.Targets.RemoveAll(t => t.Cid == cid);
                        Plugin.Instance.Config.Save();
                        Svc.Log.Information($"[{ModuleInternalName}] 來源角色改成 {Label(cid)}");
                    }
                }
            }
            finally
            {
                ImGui.EndCombo();
            }
        }

        if (chars == null) ImGui.TextDisabled("正在列出角色…");

        var auto = Config.AutoSync;
        if (ImGui.Checkbox("登入其他角色後自動同步##charsyncAuto", ref auto))
        {
            Config.AutoSync = auto;
            Plugin.Instance.Config.Save();
        }

        if (ImGui.IsItemHovered())
            TcUi.Tooltip("關掉就只在按「立即同步」時同步。");

        var keep = KeepSnapshots;
        ImGui.SetNextItemWidth(UiScale.Px(160f));
        if (ImGui.SliderInt("每個角色保留幾份同步前備份##charsyncKeep", ref keep, 3, 20))
        {
            Config.KeepSnapshots = keep;
            Plugin.Instance.Config.Save();
        }

        var loggedIn = Svc.ClientState.IsLoggedIn && currentCid != 0;
        var unconfirmed = CountUnconfirmedTargets();
        using (ImRaii.Disabled(running || !loggedIn || !HasRunnableTargets()))
        {
            if (ImGui.Button("立即同步##charsyncNow") && !StartJob(JobKind.Sync, "manual"))
                actionMessage = CurrentFolderMatches() == false ? FolderMismatchText : "有工作正在進行，請稍候再按一次。";
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            TcUi.Tooltip(!loggedIn ? "登入任一個角色後才能按（登入中的那個角色不會被寫入）。" : "同步所有已確認的目標（登入中的角色除外）。");

        ImGui.SameLine();
        using (ImRaii.Disabled(running || unconfirmed == 0 || Config.SourceCid == 0))
        {
            if (ImGui.Button($"確認新目標（{unconfirmed}）…##charsyncConfirm") && !StartJob(JobKind.Plan, "plan"))
                actionMessage = "有工作正在進行，請稍候再按一次。";
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            TcUi.Tooltip("先列出每個新目標會被蓋掉哪些檔，你按確認之後才會開始寫入。");

        ImGui.SameLine();
        if (ImGui.Button("重新列出角色##charsyncRescan")) StartCharacterScan();
        ImGui.SameLine();
        if (ImGui.Button("開啟備份資料夾##charsyncOpen") && backupRoot != null)
        {
            try
            {
                Directory.CreateDirectory(backupRoot);
                Util.OpenLink(backupRoot);
            }
            catch (Exception ex)
            {
                actionMessage = $"開啟資料夾失敗：{ex.GetType().Name}";
            }
        }

        if (running) ImGui.TextDisabled("同步／備份中…");
    }

    private void DrawTargetsTable()
    {
        var chars = characters;
        if (chars == null) return;
        var source = Config.SourceCid;
        var loggedIn = Svc.ClientState.IsLoggedIn && currentCid != 0;
        var running = Volatile.Read(ref busy) == 1;

        var items = CharacterSyncEngine.Items;
        var columns = 2 + items.Length + 2;
        var height = (chars.Count + 2) * ImGui.GetFrameHeightWithSpacing();
        if (!ImGui.BeginTable("##charsyncTargets", columns,
                ImGuiTableFlags.RowBg | ImGuiTableFlags.Borders | ImGuiTableFlags.SizingFixedFit | ImGuiTableFlags.ScrollX,
                new Vector2(0, height)))
            return;

        try
        {
            ImGui.TableSetupColumn("角色");
            ImGui.TableSetupColumn("同步");
            foreach (var info in items) ImGui.TableSetupColumn(info.ShortLabel);
            ImGui.TableSetupColumn("狀態");
            ImGui.TableSetupColumn("動作");

            ImGui.TableNextRow(ImGuiTableRowFlags.Headers);
            ImGui.TableNextColumn();
            ImGui.TableHeader("角色");
            ImGui.TableNextColumn();
            ImGui.TableHeader("同步");
            if (ImGui.IsItemHovered()) TcUi.Tooltip("勾選＝把這個角色加進同步目標。");
            foreach (var info in items)
            {
                ImGui.TableNextColumn();
                ImGui.TableHeader(info.ShortLabel);
                if (ImGui.IsItemHovered()) HelpText.Tooltip($"{info.Label}（{info.FileName}）\n{info.Tooltip}");
            }

            ImGui.TableNextColumn();
            ImGui.TableHeader("狀態");
            ImGui.TableNextColumn();
            ImGui.TableHeader("動作");

            foreach (var (cid, _) in chars)
            {
                ImGui.PushID($"cs{cid}");
                try
                {
                    DrawTargetRow(cid, source, loggedIn, running, items);
                }
                finally
                {
                    ImGui.PopID();
                }
            }
        }
        finally
        {
            ImGui.EndTable();
        }
    }

    private void DrawTargetRow(ulong cid, ulong source, bool loggedIn, bool running, CharacterSyncItemInfo[] items)
    {
        ImGui.TableNextRow();
        var target = FindTarget(cid);
        var isSource = cid == source;
        var isCurrent = loggedIn && cid == currentCid;

        ImGui.TableNextColumn();
        var known = Config.KnownNames.ContainsKey(cid);
        if (known) ImGui.TextUnformatted(Label(cid));
        else ImGui.TextDisabled(Label(cid));
        if (ImGui.IsItemHovered())
            TcUi.Tooltip(known ? CharacterSyncEngine.CharacterDirName(cid) : $"{CharacterSyncEngine.CharacterDirName(cid)}\n登入過一次就會記住名稱。");
        if (!known) TryLookupName(cid);

        ImGui.TableNextColumn();
        if (isSource)
        {
            ImGui.TextColored(OkColor, "來源");
        }
        else
        {
            var on = target != null;
            if (ImGui.Checkbox("##on", ref on)) ToggleTarget(cid, on);
        }

        foreach (var info in items)
        {
            ImGui.TableNextColumn();
            if (isSource || target == null) continue;
            var has = target.Items.Contains(info.Item);
            if (ImGui.Checkbox($"##{(int)info.Item}", ref has))
            {
                if (has) target.Items.Add(info.Item);
                else target.Items.Remove(info.Item);
                Plugin.Instance.Config.Save();
            }

            if (ImGui.IsItemHovered()) HelpText.Tooltip(ItemTooltip(info, target));
        }

        ImGui.TableNextColumn();
        DrawStatus(target, isSource, isCurrent);

        ImGui.TableNextColumn();
        if (isSource) return;
        var blocked = running || isCurrent || (!loggedIn && cid == lastLoggedOutCid);
        if (blocked) ImGui.BeginDisabled();
        try
        {
            if (ImGui.SmallButton("還原…"))
            {
                restorePopupCid = cid;
                ImGui.OpenPopup("##charsyncRestore");
            }
        }
        finally
        {
            if (blocked) ImGui.EndDisabled();
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            TcUi.Tooltip(isCurrent ? "登入中的角色不能還原（遊戲登出時會把記憶體裡的設定寫回去）。"
                : !loggedIn && cid == lastLoggedOutCid ? "剛登出的角色要等登入別的角色之後才能還原。"
                : "用備份把這個角色的可同步設定檔換回去。");

        if (restorePopupCid == cid) DrawRestorePopup(cid);
    }

    private void DrawRestorePopup(ulong cid)
    {
        if (!ImGui.BeginPopup("##charsyncRestore")) return;
        try
        {
            ImGui.TextUnformatted($"還原 {Label(cid)}");
            ImGui.TextDisabled("只換回可同步的那幾個檔；還原前會先備份現在的檔。還原後這個角色的同步會暫停，要恢復請重新確認。");
            if (ImGui.Selectable("還原到最近一次同步前")) StartRestore(cid, CharacterSyncRestoreKind.BeforeLastSync);
            if (ImGui.Selectable("還原到加入同步前")) StartRestore(cid, CharacterSyncRestoreKind.BeforeFirstSync);
        }
        finally
        {
            ImGui.EndPopup();
        }
    }

    private void StartRestore(ulong cid, CharacterSyncRestoreKind kind)
    {
        if (cid == currentCid || (currentCid == 0 && cid == lastLoggedOutCid))
        {
            actionMessage = "這個角色現在不能還原。";
            return;
        }

        if (!StartJob(JobKind.Restore, "restore", cid, kind))
            actionMessage = CurrentFolderMatches() == false ? FolderMismatchText : "有工作正在進行，請稍候再按一次。";
    }

    private void TryLookupName(ulong cid)
    {
        // AutoRetainer 的角色資料是整份 JSON 來回：每個角色這次啟用只問一次，一幀最多問一個。
        if (nameLookupTried.Contains(cid) || !Throttle.Pass($"{ModuleInternalName}-name", 200)) return;
        nameLookupTried.Add(cid);
        if (AutoRetainerIpc.TryGetCharacterName(cid, out var name, out var world))
        {
            Config.KnownNames[cid] = $"{name}＠{world}";
            Plugin.Instance.Config.Save();
        }
    }

    private void ToggleTarget(ulong cid, bool on)
    {
        if (on)
        {
            Config.Targets.Add(new CharacterSyncTargetConfig
            {
                Cid = cid,
                Items = CharacterSyncEngine.Items.Where(i => i.DefaultOn).Select(i => i.Item).ToList(),
            });
            Svc.Log.Information($"[{ModuleInternalName}] 加入目標 {Label(cid)}（等確認）");
        }
        else
        {
            Config.Targets.RemoveAll(t => t.Cid == cid);
            Svc.Log.Information($"[{ModuleInternalName}] 移除目標 {Label(cid)}");
        }

        Plugin.Instance.Config.Save();
    }

    private static string ItemTooltip(CharacterSyncItemInfo info, CharacterSyncTargetConfig target)
    {
        var text = $"{info.Label}（{info.FileName}）\n{info.Tooltip}";
        if (target.LastItems.TryGetValue(info.Item, out var s)) text += $"\n\n上次：{KindText(s.Kind)}（{s.Detail}）";
        return text;
    }

    private static string KindText(CharacterSyncOutcomeKind kind) => kind switch
    {
        CharacterSyncOutcomeKind.Synced => "已寫入",
        CharacterSyncOutcomeKind.Same => "本來就一樣",
        CharacterSyncOutcomeKind.Retry => "沒同步，下次再試",
        CharacterSyncOutcomeKind.Blocked => "沒同步",
        _ => "?",
    };

    private void DrawStatus(CharacterSyncTargetConfig? target, bool isSource, bool isCurrent)
    {
        if (isSource)
        {
            ImGui.TextDisabled("只讀、不會被寫入");
            return;
        }

        if (target == null) return;
        if (isCurrent) ImGui.TextDisabled("登入中（這次不寫入）");
        else if (target.Items.Count == 0) ImGui.TextDisabled("沒有勾任何項目");
        else if (!target.Confirmed) ImGui.TextDisabled(target.LastRunUtcTicks == 0 ? "等你確認" : "已暫停（等你確認）");
        else if (target.LastRunUtcTicks == 0) ImGui.TextDisabled("還沒同步過");
        else
        {
            var bad = CountFailedItems(target);
            var when = RunTimeText(target.LastRunUtcTicks);
            var unknown = 0;
            foreach (var i in CollectionsMarshal.AsSpan(target.Items))
            {
                if (!target.LastItems.ContainsKey(i)) unknown++;
            }

            if (target.LastProblem != null) ImGui.TextColored(WarnColor, $"{when} 沒同步");
            else if (bad > 0) ImGui.TextColored(WarnColor, $"{when} · {bad} 項沒同步");
            else if (unknown > 0) ImGui.TextDisabled($"{when} · {unknown} 項 ?");
            else ImGui.TextUnformatted($"{when} 已同步");
        }

        if (!ImGui.IsItemHovered()) return;
        var lines = new List<string>();
        if (target.LastProblem != null) lines.Add($"上次整個角色沒同步：{target.LastProblem}");
        foreach (var item in target.Items)
        {
            var label = CharacterSyncEngine.IsKnownItem(item) ? CharacterSyncEngine.Info(item).Label : item.ToString();
            lines.Add(target.LastItems.TryGetValue(item, out var s) ? $"{label}：{KindText(s.Kind)}（{s.Detail}）" : $"{label}：? 還沒跑過");
        }

        if (target.LastWrittenUtcTicks != 0)
            lines.Add($"最近一次有寫入：{new DateTime(target.LastWrittenUtcTicks, DateTimeKind.Utc).ToLocalTime():MM-dd HH:mm}");
        HelpText.Tooltip(string.Join("\n", lines));
    }

    private readonly Dictionary<long, string> runTimeTexts = [];

    /// <summary>「上次同步」的本地時間字（MM-dd HH:mm）；同一個時間戳只組一次。</summary>
    private string RunTimeText(long utcTicks)
    {
        if (runTimeTexts.TryGetValue(utcTicks, out var text)) return text;
        if (runTimeTexts.Count >= 256) runTimeTexts.Clear();
        text = new DateTime(utcTicks, DateTimeKind.Utc).ToLocalTime().ToString("MM-dd HH:mm");
        runTimeTexts[utcTicks] = text;
        return text;
    }

    private void DrawExcluded()
    {
        if (!ImGui.TreeNodeEx("不同步的檔##charsyncExcluded")) return;
        try
        {
            foreach (var f in CharacterSyncEngine.ExcludedFiles) ImGui.BulletText($"{f.FileName}：{f.Reason}");
            ImGui.BulletText("根目錄的共用巨集（MACROSYS.dat）與系統設定（FFXIV.cfg）本來就是全角色共用。");
            ImGui.BulletText("名稱後面帶「- 複製」之類的資料夾不是遊戲建的，不列出、不碰。");
        }
        finally
        {
            ImGui.TreePop();
        }
    }

    private void DrawConfirmPopup()
    {
        if (openConfirmPopup)
        {
            openConfirmPopup = false;
            ImGui.OpenPopup("確認覆蓋##charsyncConfirmModal");
        }

        ImGui.SetNextWindowSize(new Vector2(UiScale.Px(520f), 0), ImGuiCond.Appearing);
        if (!ImGui.BeginPopupModal("確認覆蓋##charsyncConfirmModal")) return;
        try
        {
            var plans = confirmPlans ?? [];
            ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X);
            ImGui.TextUnformatted($"來源：{Label(Config.SourceCid)}。下面這些角色的檔會被來源的內容整份取代（取代前會先備份）：");
            foreach (var p in plans)
            {
                if (p.TargetProblem != null)
                    ImGui.TextColored(WarnColor, $"{Label(p.Cid)}：現在不能寫（{p.TargetProblem}），確認後之後會再同步");
                else if (p.WillOverwrite.Count == 0)
                    ImGui.TextUnformatted($"{Label(p.Cid)}：勾的項目都和來源一樣，不會蓋掉任何檔");
                else
                    ImGui.TextUnformatted($"{Label(p.Cid)}：{string.Join("、", p.WillOverwrite.Select(i => $"{CharacterSyncEngine.Info(i).Label}（{CharacterSyncEngine.Info(i).FileName}）"))}");
                foreach (var n in p.NotPossible)
                    ImGui.TextColored(WarnColor, $"    {CharacterSyncEngine.Info(n.Item).Label}：{n.Detail}");
            }

            ImGui.TextDisabled("單向：這些角色之後自己改的同一批項目，下次同步會再被來源蓋掉。");
            ImGui.PopTextWrapPos();

            if (ImGui.Button("確認，開始同步"))
            {
                foreach (var p in plans)
                {
                    if (FindTarget(p.Cid) is { } t) t.Confirmed = true;
                }

                Plugin.Instance.Config.Save();
                Svc.Log.Information($"[{ModuleInternalName}] 使用者確認了 {plans.Count} 個目標：{string.Join("、", plans.Select(p => Label(p.Cid)))}");
                if (currentCid != 0 && !StartJob(JobKind.Sync, "manual")) autoSyncAtMs = Environment.TickCount64 + 2_000;
                confirmPlans = null;
                ImGui.CloseCurrentPopup();
            }

            ImGui.SameLine();
            if (ImGui.Button("取消"))
            {
                confirmPlans = null;
                ImGui.CloseCurrentPopup();
            }
        }
        finally
        {
            ImGui.EndPopup();
        }
    }
}
