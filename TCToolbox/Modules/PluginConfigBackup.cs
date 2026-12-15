using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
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
/// 插件設定自動備份：載入時與每天一次把 pluginConfigs 壓成 zip，同時檢查設定檔有沒有受損，引導使用者還原。
/// 子選項另備份遊戲本體的使用者設定資料夾（<c>Framework-&gt;UserPath</c>）。
/// </summary>
/// <remarks>
/// 🔴 執行緒：所有檔案 I/O 都在 <see cref="Task.Run(Action)"/> 裡、整段 try/catch；框架執行緒只排工作、讀快照、畫 UI。
/// 🔴 不自動還原（＝改使用者設定）。還原只在所屬插件沒載入時准按：載入中的插件關閉時會把記憶體裡的設定整份寫回。
/// 🔴 遊戲設定資料夾只讀不寫：遊戲執行中就握著這些設定、關閉時寫回，從插件裡寫回去會被蓋掉；只提供解開到備份資料夾。
/// </remarks>
public sealed class PluginConfigBackup : TcModule
{
    /// <summary>存檔用識別名。<see cref="Configuration"/> 的一次性預設啟用要引用它，所以是常數。</summary>
    public const string ModuleInternalName = "PluginConfigBackup";

    /// <summary>給人看的備份位置（不展開成含帳號名的實際路徑，log 也用這個）。</summary>
    private const string BackupDirDisplay = @"%LOCALAPPDATA%\TCToolbox\PluginConfigBackups";

    private const string GameBackupDirDisplay = @"%LOCALAPPDATA%\TCToolbox\GameConfigBackups";

    private const string GameSourceDisplay = "<遊戲設定資料夾>";

    /// <summary>載入後等多久才掃：讓同時載入的插件先把各自的設定讀完、該重寫的重寫完。</summary>
    private const int LoadDelayMs = 20_000;

    private const int DailyHours = 24;
    private const int RetryAfterFailureMinutes = 60;

    public override string InternalName => ModuleInternalName;

    public override string DisplayName => "插件設定自動備份";

    public override string Description =>
        "每次載入與每天一次，把所有插件的設定檔壓成 zip，存在插件設定資料夾以外（" + BackupDirDisplay + "）。" +
        "同時檢查設定檔有沒有變成全 NUL、空檔、JSON 不完整，或比上次完好時小很多（可能被重置成預設值）；" +
        "發現就在這裡列出、聊天提示一次。還原要你自己按，而且只在該插件停用時能按。" +
        "戰鬥錄影、導航網格快取、記錄檔等大型可重建的資料不備份。" +
        "存著明文金鑰（API 金鑰、兩台串接的配對金鑰、密碼、權杖）的設定檔會把金鑰欄位拿掉後照常備份，設定頁會列出遮蔽了哪些。" +
        "也一併備份遊戲本體的設定（熱鍵列、巨集、按鍵、介面配置等，可在設定裡關掉），存在 " + GameBackupDirDisplay + "；" +
        "這部分不從插件裡寫回，要還原時解開到資料夾、關掉遊戲後自己複製回去。";

    private const string MaskedRestoreNote =
        "還原這份備份時這些鍵會是空的（回到插件的預設值）：網頁密碼會重產、配對要重配、API 金鑰要重填。";

    private const string SecretExclusionHelp =
        "為什麼遮蔽：備份是同一台電腦上的另一份副本，金鑰多存一份就多一個外洩的地方。" +
        "所以存進備份前把金鑰欄位拿掉，其他設定（例如 ChatTwo 的分頁）照常備份。\n" +
        "怎麼判：只看 .json。已知會存金鑰的鍵（TataruPraise 的 Gemini／語音 API 金鑰、ChatTwo 的串接金鑰與網頁密碼、" +
        "Marketbuddy 的代掃配對金鑰）有值就遮蔽；其他插件的鍵名以 ApiKey、Token、Secret、Password、PairingKey 等結尾、" +
        "值是 8 個字以上沒有空白的字串也遮蔽。\n" +
        MaskedRestoreNote + "\n" +
        "讀不懂內容、沒辦法只拿掉金鑰的檔（例如 JSON 裡有不加引號的 NaN）才整檔不收，那些檔壞了沒有備份可還原。";

    public override ModuleCategory Category => ModuleCategory.Misc;

    public override bool HasConfigUI => true;

    private PluginConfigBackupConfig Config => Plugin.Instance.Config.PluginConfigBackup;

    private int KeepRecent => Math.Clamp(Config.KeepRecent, 3, 30);

    private int KeepDays => Math.Clamp(Config.KeepDays, 1, 60);

    /// <summary>主視窗頂端要顯示的一行（<c>null</c>＝沒事）。任何執行緒寫、Draw 讀。</summary>
    public static string? BannerText => banner;

    private static volatile string? banner;

    private ConfigBackupEngine? engine;
    private string? setupError;
    private CancellationTokenSource? cts;

    /// <summary>每次啟用加一；背景工作帶著它，回來時對不上就丟掉結果。</summary>
    private int generation;

    /// <summary>1＝有背景工作在跑。同時只跑一件。</summary>
    private int busy;

    private volatile ConfigBackupScanResult? lastScan;
    private volatile ConfigBackupRotation? lastRotation;
    private volatile string? lastError;
    private volatile string? lastActionMessage;
    private long lastBackupUtcTicks;

    /// <summary>背景失敗只記一次 log（每次啟用重置）。</summary>
    private int failureLogged;

    /// <summary>背景寫、框架執行緒在登入狀態下印出後清掉。同一組問題檔一場只提示一次。</summary>
    private volatile string? pendingChat;
    private volatile string chatSignature = string.Empty;

    private volatile ConfigBackupEngine? gameEngine;
    private volatile string? gameSetupError;
    private volatile ConfigBackupScanResult? gameLastScan;
    private volatile ConfigBackupRotation? gameLastRotation;
    private volatile string? gameLastError;
    private volatile string? gameActionMessage;
    private long gameLastBackupUtcTicks;
    private int gameFailureLogged;
    private volatile string? pendingGameChat;
    private volatile string gameChatSignature = string.Empty;

    /// <summary>背景解開完成後要開的資料夾；框架執行緒開。</summary>
    private volatile string? pendingOpenFolder;

    // ↓ 只在框架執行緒讀寫。
    private bool gameSetupTried;
    private bool gameKickPending;
    private long nextTickMs;
    private long loadScanAtMs;
    private bool loadScanPending;
    private DateTime nextDailyAttemptUtc;

    private Dictionary<string, (string Name, bool Loaded)> pluginSnapshot = new(StringComparer.OrdinalIgnoreCase);
    private long pluginSnapshotAtMs;

    protected override void OnEnable()
    {
        Interlocked.Increment(ref generation);
        lastScan = null;
        lastRotation = null;
        lastError = null;
        lastActionMessage = null;
        failureLogged = 0;
        Interlocked.Exchange(ref lastBackupUtcTicks, 0);
        banner = null;
        pendingChat = null;
        chatSignature = string.Empty;
        ResetGameState();

        engine = CreateEngine(out setupError);
        if (engine == null)
            Svc.Log.Warning($"[{ModuleInternalName}] 無法啟用備份：{setupError}");

        cts = new CancellationTokenSource();
        loadScanPending = true;
        loadScanAtMs = Environment.TickCount64 + LoadDelayMs;
        nextDailyAttemptUtc = DateTime.MinValue;
        Svc.Framework.Update += OnUpdate;
    }

    protected override void OnDisable()
    {
        Svc.Framework.Update -= OnUpdate;
        Interlocked.Increment(ref generation);
        Interlocked.Exchange(ref cts, null)?.Cancel();
        engine = null;
        banner = null;
        pendingChat = null;
        ResetGameState();
    }

    private void ResetGameState()
    {
        gameEngine = null;
        gameSetupError = null;
        gameSetupTried = false;
        gameKickPending = false;
        gameLastScan = null;
        gameLastRotation = null;
        gameLastError = null;
        gameActionMessage = null;
        Interlocked.Exchange(ref gameLastBackupUtcTicks, 0);
        gameFailureLogged = 0;
        pendingGameChat = null;
        gameChatSignature = string.Empty;
        pendingOpenFolder = null;
    }

    /// <summary>框架執行緒：第一次需要時讀遊戲的使用者設定資料夾位置（只抄字串，不留指標）。</summary>
    private unsafe void EnsureGameEngine()
    {
        if (gameSetupTried || !Config.BackupGameUserData) return;
        gameSetupTried = true;

        string? error;
        try
        {
            var fw = CSFramework.Instance();
            var userPath = fw == null ? null : fw->UserPathString;
            gameEngine = CreateGameEngine(userPath, out error);
        }
        catch (Exception ex)
        {
            error = $"讀不到遊戲設定資料夾的位置（{ex.GetType().Name}）";
        }

        gameSetupError = error;
        if (error != null) Svc.Log.Warning($"[{ModuleInternalName}] 無法備份遊戲設定：{error}");
    }

    private static ConfigBackupEngine? CreateGameEngine(string? userPath, out string? error)
    {
        error = null;
        // 位置讀錯（偏移不對、字串是垃圾）時不會剛好有 FFXIV.cfg：用它確認真的是遊戲的設定資料夾。
        if (string.IsNullOrWhiteSpace(userPath) || !Path.IsPathFullyQualified(userPath) || !Directory.Exists(userPath) ||
            !File.Exists(Path.Combine(userPath, "FFXIV.cfg")))
        {
            error = "認不出遊戲的設定資料夾（找不到 FFXIV.cfg）";
            return null;
        }

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(local))
        {
            error = "取不到 %LOCALAPPDATA%";
            return null;
        }

        var backupDir = Path.Combine(local, "TCToolbox", "GameConfigBackups");
        if (ConfigBackupEngine.IsInside(backupDir, userPath) || ConfigBackupEngine.IsInside(userPath, backupDir))
        {
            error = "備份位置和遊戲設定資料夾重疊";
            return null;
        }

        return new ConfigBackupEngine(userPath, backupDir, ConfigBackupProfile.GameUserData);
    }

    private static ConfigBackupEngine? CreateEngine(out string? error)
    {
        error = null;
        var source = Svc.PluginInterface.ConfigDirectory.Parent?.FullName;
        if (string.IsNullOrEmpty(source) || !Directory.Exists(source))
        {
            error = "找不到插件設定資料夾";
            return null;
        }

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(local))
        {
            error = "取不到 %LOCALAPPDATA%";
            return null;
        }

        var backupDir = Path.Combine(local, "TCToolbox", "PluginConfigBackups");
        if (ConfigBackupEngine.IsInside(backupDir, source) || ConfigBackupEngine.IsInside(source, backupDir))
        {
            error = "備份位置和插件設定資料夾重疊";
            return null;
        }

        return new ConfigBackupEngine(source, backupDir);
    }

    private void OnUpdate(IFramework framework)
    {
        var now = Environment.TickCount64;
        if (now < nextTickMs) return;
        nextTickMs = now + 1_000;

        if (pendingChat is { } chat && Svc.ClientState.IsLoggedIn)
        {
            pendingChat = null;
            Svc.Chat.Print(chat);
        }

        if (pendingGameChat is { } gameChat && Svc.ClientState.IsLoggedIn)
        {
            pendingGameChat = null;
            Svc.Chat.Print(gameChat);
        }

        if (Interlocked.Exchange(ref pendingOpenFolder, null) is { } folder) OpenFolder(folder);

        if (engine == null) return;

        EnsureGameEngine();
        if (gameKickPending && gameEngine != null && !loadScanPending)
        {
            if (StartWork(Work.GameBackup, "manual")) gameKickPending = false;
            return;
        }

        if (loadScanPending)
        {
            if (now < loadScanAtMs) return;
            if (!StartWork(Work.Backup, "load")) return;
            loadScanPending = false;
            nextDailyAttemptUtc = DateTime.UtcNow.AddMinutes(RetryAfterFailureMinutes);
            return;
        }

        var nowUtc = DateTime.UtcNow;
        if (nowUtc < nextDailyAttemptUtc) return;

        // last == 0＝載入那次失敗了：照失敗重試的間隔再試，不等一整天。
        var last = Interlocked.Read(ref lastBackupUtcTicks);
        if (last != 0 && nowUtc - new DateTime(last, DateTimeKind.Utc) < TimeSpan.FromHours(DailyHours)) return;

        nextDailyAttemptUtc = nowUtc.AddMinutes(RetryAfterFailureMinutes);
        StartWork(Work.Backup, "daily");
    }

    private enum Work
    {
        Backup,
        ScanOnly,
        Restore,

        /// <summary>只備份遊戲設定（剛打開子選項時）。</summary>
        GameBackup,

        /// <summary>把一份遊戲設定備份解開到備份資料夾。</summary>
        GameExtract,
    }

    /// <summary>框架執行緒：排一件背景工作。已有工作在跑就回 false（呼叫端下一秒再試）。</summary>
    private bool StartWork(Work kind, string trigger, ConfigBackupIssue? restoreTarget = null, string? extractZip = null)
    {
        var eng = engine;
        var tokenSource = cts;
        if (eng == null || tokenSource == null) return false;
        var gameEng = Config.BackupGameUserData ? gameEngine : null;
        if (kind is Work.GameBackup or Work.GameExtract && gameEng == null) return false;
        if (Interlocked.CompareExchange(ref busy, 1, 0) != 0) return false;
        if (kind == Work.Backup && gameEng != null) gameKickPending = false;

        // 設定只在框架執行緒碰：這裡抄一份快照帶進背景。
        // 逐筆用索引子抄：大小寫不同的重複鍵用建構子抄會擲例外，而這裡在 Framework.Update 上。
        var acks = new Dictionary<string, ConfigBackupAck>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, ack) in Config.Acknowledged) acks[path] = ack;
        var keepRecent = KeepRecent;
        var keepDays = KeepDays;
        var gen = Volatile.Read(ref generation);
        var token = tokenSource.Token;

        _ = Task.Run(() =>
        {
            try
            {
                if (kind == Work.GameExtract) RunGameExtract(gameEng!, extractZip, gen);
                else if (kind == Work.GameBackup) RunGameWork(gameEng!, true, trigger, keepRecent, keepDays, gen, token);
                else
                {
                    RunWork(eng, kind, trigger, restoreTarget, acks, keepRecent, keepDays, gen, token);
                    if (gameEng != null && kind != Work.Restore)
                        RunGameWork(gameEng, kind == Work.Backup, trigger, keepRecent, keepDays, gen, token);
                }
            }
            finally
            {
                Interlocked.Exchange(ref busy, 0);
            }
        });
        return true;
    }

    /// <summary>背景執行緒。🔴 整段 try/catch：執行緒池上漏出的例外會讓遊戲結束。只用 <c>Svc.Log</c>（執行緒安全）。</summary>
    private void RunWork(
        ConfigBackupEngine eng, Work kind, string trigger, ConfigBackupIssue? restoreTarget,
        Dictionary<string, ConfigBackupAck> acks, int keepRecent, int keepDays, int gen, CancellationToken token)
    {
        try
        {
            if (kind == Work.Restore && restoreTarget != null)
            {
                var saved = eng.RestoreFile(restoreTarget.GoodZipName!, restoreTarget.Path, DateTime.UtcNow);
                var msg = $"已從 {FormatLocal(restoreTarget.GoodBackupUtc)} 的備份還原 {restoreTarget.Path}"
                          + (saved.Length > 0 ? "（原本的檔已另存到備份資料夾的 restore-saved）" : string.Empty)
                          + (restoreTarget.GoodMaskedKeys is { Count: > 0 } mk
                              ? $"。這份是遮蔽版，{string.Join("、", mk)} 是空的，要重新設定"
                              : string.Empty);
                Svc.Log.Information($"[{ModuleInternalName}] {msg}");
                if (gen == Volatile.Read(ref generation)) lastActionMessage = msg;
            }

            var allocBefore = GC.GetAllocatedBytesForCurrentThread();
            var result = eng.Scan(kind == Work.Backup, trigger, acks, DateTime.UtcNow, token);
            var scanAlloc = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
            var rotation = result.WroteBackup ? eng.Rotate(keepRecent, keepDays, DateTime.UtcNow) : lastRotation;

            if (gen != Volatile.Read(ref generation)) return;

            lastScan = result;
            lastRotation = rotation;
            lastError = null;
            if (result.WroteBackup)
                Interlocked.Exchange(ref lastBackupUtcTicks, result.Manifest.CreatedUtcTicks);
            else if (Interlocked.Read(ref lastBackupUtcTicks) == 0)
                Interlocked.Exchange(ref lastBackupUtcTicks, NewestBackupTicks(eng));

            LogResult(result, rotation, scanAlloc);
            PublishIssues(result.Issues);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            var text = $"{ex.GetType().Name}：{Sanitize(eng, ex.Message)}";
            if (gen == Volatile.Read(ref generation))
            {
                lastError = kind == Work.Restore ? $"還原失敗：{text}" : $"備份失敗：{text}";
                if (kind == Work.Restore) lastActionMessage = lastError;
            }

            if (Interlocked.Exchange(ref failureLogged, 1) == 0)
                Svc.Log.Warning($"[{ModuleInternalName}] {(kind == Work.Restore ? "還原" : "備份")}失敗（之後同類失敗不再記）：{text}");
        }
    }

    /// <summary>背景執行緒：遊戲設定的備份／檢查。失敗只記一次 log、不另外重試（下一次每日或手動備份會再跑）。</summary>
    private void RunGameWork(
        ConfigBackupEngine eng, bool writeZip, string trigger, int keepRecent, int keepDays, int gen, CancellationToken token)
    {
        try
        {
            var allocBefore = GC.GetAllocatedBytesForCurrentThread();
            var result = eng.Scan(writeZip, trigger, NoAcks, DateTime.UtcNow, token);
            var scanAlloc = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
            var rotation = result.WroteBackup ? eng.Rotate(keepRecent, keepDays, DateTime.UtcNow) : gameLastRotation;

            if (gen != Volatile.Read(ref generation)) return;

            gameLastScan = result;
            gameLastRotation = rotation;
            gameLastError = null;
            if (result.WroteBackup)
                Interlocked.Exchange(ref gameLastBackupUtcTicks, result.Manifest.CreatedUtcTicks);
            else if (Interlocked.Read(ref gameLastBackupUtcTicks) == 0)
                Interlocked.Exchange(ref gameLastBackupUtcTicks, NewestBackupTicks(eng));

            LogResult(result, rotation, "遊戲設定", GameBackupDirDisplay, scanAlloc);
            PublishGameIssues(result.Issues);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            var text = $"{ex.GetType().Name}：{Sanitize(eng, ex.Message)}";
            if (gen == Volatile.Read(ref generation)) gameLastError = $"遊戲設定備份失敗：{text}";
            if (Interlocked.Exchange(ref gameFailureLogged, 1) == 0)
                Svc.Log.Warning($"[{ModuleInternalName}] 遊戲設定備份失敗（之後同類失敗不再記）：{text}");
        }
    }

    private void RunGameExtract(ConfigBackupEngine eng, string? zipName, int gen)
    {
        try
        {
            zipName ??= eng.LoadManifests().FirstOrDefault(m => m.IsClean)?.ZipName;
            if (zipName == null)
            {
                if (gen == Volatile.Read(ref generation)) gameActionMessage = "找不到沒有問題的遊戲設定備份。";
                return;
            }

            var dest = eng.ExtractBackup(zipName, DateTime.UtcNow);
            var shown = Sanitize(eng, dest);
            Svc.Log.Information($"[{ModuleInternalName}] 已把遊戲設定備份 {zipName} 解開到 {shown}");
            if (gen != Volatile.Read(ref generation)) return;
            gameActionMessage = $"已解開到 {shown}。請關掉遊戲後，把需要的檔複製回遊戲設定資料夾；" +
                                "複製前先把原本的檔另存一份。";
            pendingOpenFolder = dest;
        }
        catch (Exception ex)
        {
            var text = $"解開失敗：{ex.GetType().Name}：{Sanitize(eng, ex.Message)}";
            Svc.Log.Warning($"[{ModuleInternalName}] 遊戲設定備份{text}");
            if (gen == Volatile.Read(ref generation)) gameActionMessage = text;
        }
    }

    private static readonly IReadOnlyDictionary<string, ConfigBackupAck> NoAcks = new Dictionary<string, ConfigBackupAck>();

    private static long NewestBackupTicks(ConfigBackupEngine eng)
    {
        var newest = eng.LoadManifests().FirstOrDefault();
        return newest?.CreatedUtcTicks ?? 0;
    }

    private static bool IsGame(ConfigBackupEngine eng) => ReferenceEquals(eng.Profile, ConfigBackupProfile.GameUserData);

    /// <summary>例外訊息可能帶完整路徑（含帳號名），寫進 log／畫面前換成代稱。</summary>
    private static string Sanitize(ConfigBackupEngine eng, string message)
    {
        var s = message.Replace(eng.BackupDir, IsGame(eng) ? GameBackupDirDisplay : BackupDirDisplay, StringComparison.OrdinalIgnoreCase)
            .Replace(eng.SourceDir, IsGame(eng) ? GameSourceDisplay : "<pluginConfigs>", StringComparison.OrdinalIgnoreCase);
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrEmpty(profile) ? s : s.Replace(profile, "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
    }

    private static void LogResult(ConfigBackupScanResult result, ConfigBackupRotation? rotation, long scanAllocBytes) =>
        LogResult(result, rotation, string.Empty, BackupDirDisplay, scanAllocBytes);

    /// <param name="scanAllocBytes">掃描（含寫 zip）在背景執行緒上同步跑完的配置量，前後相減取得。</param>
    private static void LogResult(ConfigBackupScanResult result, ConfigBackupRotation? rotation, string label, string location, long scanAllocBytes)
    {
        var m = result.Manifest;
        var raw = m.Files.Sum(f => f.Size);
        var excluded = m.Excluded.Sum(e => e.Bytes);
        var head = result.WroteBackup
            ? $"{label}備份完成（{TriggerText(m.Trigger)}）：{m.Files.Count} 個檔 {FormatBytes(raw)} → zip {FormatBytes(m.ZipSize)}"
            : $"{label}重新檢查：{m.Files.Count} 個檔 {FormatBytes(raw)}";
        Svc.Log.Information(
            $"[{ModuleInternalName}] {head}；排除 {FormatBytes(excluded)}；略過 {m.Skipped.Count} 個；問題檔 {result.Issues.Count} 個"
            + (rotation != null ? $"；保留 {rotation.Kept} 份共 {FormatBytes(rotation.TotalBytes)}、本次刪 {rotation.Deleted} 份" : string.Empty)
            + $"；位置 {location}"
            + $"；本次配置 {scanAllocBytes / 1048576.0:F1} MB");

        foreach (var f in m.MaskedFiles)
            Svc.Log.Information($"[{ModuleInternalName}] {label}遮蔽 {f.Path} 的金鑰後收進備份（鍵 {string.Join("、", f.MaskedKeys!)}）");

        foreach (var s in m.SecretExcluded)
            Svc.Log.Information($"[{ModuleInternalName}] {label}排除 {s.Path}（{FormatBytes(s.Size)}）：含明文金鑰且無法只拿掉金鑰（鍵 {s.Key}）");

        foreach (var s in m.Skipped.Take(20))
            Svc.Log.Information($"[{ModuleInternalName}] {label}略過 {s.Path}（{FormatBytes(s.Size)}）：{s.Reason}");
        if (m.Skipped.Count > 20)
            Svc.Log.Information($"[{ModuleInternalName}] {label}另有 {m.Skipped.Count - 20} 個略過的檔沒列出");

        foreach (var i in result.Issues)
            Svc.Log.Information(
                $"[{ModuleInternalName}] {label}問題檔 {i.Path}：{StatusText(i)}；最近完好備份 {FormatLocal(i.GoodBackupUtc)}");
    }

    /// <summary>背景執行緒：同一組遊戲設定問題檔一場只排一次聊天提示。</summary>
    private void PublishGameIssues(IReadOnlyList<ConfigBackupIssue> issues)
    {
        if (issues.Count == 0) return;

        var signature = string.Join("|", issues.Select(i => $"{i.Path}:{(int)i.Status}").OrderBy(x => x, StringComparer.Ordinal));
        if (signature == gameChatSignature) return;
        gameChatSignature = signature;

        pendingGameChat = $"[TC Toolbox] 偵測到 {issues.Count} 個遊戲設定檔變成空檔或全 NUL（例如 {issues[0].Path}），"
                          + "這次沒有收進備份，之前的備份還在。"
                          + $"輸入 {Plugin.Command} 到「介面 · 雜項」→「插件設定自動備份」查看與解開備份。";
    }

    /// <summary>背景執行緒：更新頂端提示、需要時排一次聊天提示。</summary>
    private void PublishIssues(IReadOnlyList<ConfigBackupIssue> issues)
    {
        if (issues.Count == 0)
        {
            banner = null;
            return;
        }

        var owners = issues.Select(i => i.Owner).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var names = string.Join("、", owners.Take(5)) + (owners.Count > 5 ? $" 等 {owners.Count} 個插件" : string.Empty);
        banner = $"插件設定可能受損：{names}（{issues.Count} 個檔）。到「介面 · 雜項」→「插件設定自動備份」查看與還原。";

        var signature = string.Join("|", issues.Select(i => $"{i.Path}:{(int)i.Status}").OrderBy(x => x, StringComparer.Ordinal));
        // 背景工作同時只有一件（busy），這裡不會並行。
        if (signature == chatSignature) return;
        chatSignature = signature;

        pendingChat = $"[TC Toolbox] 偵測到 {issues.Count} 個插件設定檔可能受損（{names}）。"
                      + $"輸入 {Plugin.Command} 到「介面 · 雜項」→「插件設定自動備份」查看與還原。";
    }

    public override ModuleNotice? RowNotice
    {
        get
        {
            if (!IsEnabled) return null;
            if (setupError != null)
                return new ModuleNotice(ModuleNoticeLevel.Warning, "無法備份", setupError);

            var scan = lastScan;
            if (scan is { Issues.Count: > 0 })
                return new ModuleNotice(ModuleNoticeLevel.Warning, issuesText.Get(scan.Issues.Count, static n => $"{n} 個設定檔可能受損"),
                    "展開設定查看是哪些檔、最近一份完好備份是什麼時候。");
            if (lastError is { } err)
                return new ModuleNotice(ModuleNoticeLevel.Warning, "上次備份失敗", err);
            if (Config.BackupGameUserData)
            {
                if (gameLastScan is { Issues.Count: > 0 } gameScan)
                    return new ModuleNotice(ModuleNoticeLevel.Warning, gameIssuesText.Get(gameScan.Issues.Count, static n => $"{n} 個遊戲設定檔可能受損"),
                        "展開設定查看是哪些檔，可把最近一份完好的備份解開到資料夾。");
                if (gameSetupError is { } gameSetup)
                    return new ModuleNotice(ModuleNoticeLevel.Warning, "無法備份遊戲設定", gameSetup);
                if (gameLastError is { } gameErr)
                    return new ModuleNotice(ModuleNoticeLevel.Warning, "上次遊戲設定備份失敗", gameErr);
            }

            if (scan == null)
                return new ModuleNotice(ModuleNoticeLevel.Unknown, "尚未檢查", "載入後約 20 秒做第一次備份與檢查。");
            return null;
        }
    }

    private readonly TextCache<int> issuesText = new();
    private readonly TextCache<int> gameIssuesText = new();

    private static Vector4 WarnColor => TcUi.ToneColor(TcTone.Warning);
    private static Vector4 OkColor => TcUi.ToneColor(TcTone.Ok);

    public override void DrawConfig()
    {
        var eng = engine;
        if (eng == null)
        {
            ImGui.TextColored(WarnColor, $"無法備份：{setupError}");
            return;
        }

        DrawStatus(eng);
        ImGui.Separator();
        DrawIssues();
        ImGui.Separator();
        DrawRetention();
        DrawExclusions();
        ImGui.Separator();
        DrawGameSection();
    }

    private void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Util.OpenLink(path);
        }
        catch (Exception ex)
        {
            gameActionMessage = $"開啟資料夾失敗：{ex.GetType().Name}";
        }
    }

    private void DrawGameSection()
    {
        var on = Config.BackupGameUserData;
        if (ImGui.Checkbox("同時備份遊戲本體的設定##cfgbakGame", ref on))
        {
            Config.BackupGameUserData = on;
            Plugin.Instance.Config.Save();
            if (on) gameKickPending = true;
        }

        if (ImGui.IsItemHovered())
            TcUi.Tooltip("熱鍵列、巨集、按鍵、介面配置、角色設定等（遊戲設定資料夾根目錄與每個 FFXIV_CHR 資料夾裡的 .cfg、.dat）。\n" +
                             "只讀、不鎖檔；讀的同時遊戲正在寫的檔這次不收。截圖與聊天記錄不備份。\n" +
                             "保留份數與上面的插件設定共用。");
        if (!on) return;

        var eng = gameEngine;
        if (eng == null)
        {
            if (gameSetupError is { } err) ImGui.TextColored(WarnColor, $"無法備份遊戲設定：{err}");
            else ImGui.TextDisabled("準備中…");
            return;
        }

        ImGui.TextUnformatted($"遊戲設定備份位置：{GameBackupDirDisplay}");
        ImGui.SameLine();
        if (ImGui.SmallButton("開啟資料夾##cfgbakGameOpen")) OpenFolder(eng.BackupDir);
        ImGui.SameLine();
        if (ImGui.SmallButton("開啟遊戲設定資料夾##cfgbakGameSrc")) OpenFolder(eng.SourceDir);

        var running = Volatile.Read(ref busy) == 1;
        var scan = gameLastScan;
        var last = Interlocked.Read(ref gameLastBackupUtcTicks);
        if (running) ImGui.TextDisabled("備份／檢查中…");
        else if (last == 0) ImGui.TextDisabled("遊戲設定尚未備份（和插件設定一起備份）。");
        else
        {
            var text = $"上次備份：{FormatLocal(new DateTime(last, DateTimeKind.Utc))}";
            if (scan is { WroteBackup: true } s)
                text += $" · {s.Manifest.Files.Count} 個檔 {FormatBytes(s.Manifest.Files.Sum(f => f.Size))} → zip {FormatBytes(s.Manifest.ZipSize)}";
            ImGui.TextUnformatted(text);
        }

        if (gameLastRotation is { } rotation)
            ImGui.TextDisabled($"目前保留 {rotation.Kept} 份，共 {FormatBytes(rotation.TotalBytes)}。");
        if (gameLastError is { } gameErr) ImGui.TextColored(WarnColor, gameErr);

        if (scan is { Manifest.Skipped.Count: > 0 })
        {
            ImGui.TextDisabled($"這次略過 {scan.Manifest.Skipped.Count} 個檔");
            if (ImGui.IsItemHovered())
                TcUi.Tooltip(string.Join("\n", scan.Manifest.Skipped.Take(20).Select(x => $"{x.Path}：{x.Reason}")));
        }

        HelpText.Fold(
            "遊戲設定不會從這裡寫回：遊戲執行中就握著這些設定，關閉時會整份寫回，寫進去也會被蓋掉。"
            + "要還原時按「解開」，把備份解到備份資料夾裡的新資料夾；關掉遊戲後，"
            + "先把遊戲設定資料夾裡原本的檔另存一份，再把需要的檔複製回去。");

        using (ImRaii.Disabled(running || last == 0))
        {
            if (ImGui.Button("解開最新一份完好的備份##cfgbakGameExtract"))
                StartGameExtract(null);
        }

        if (scan is { Issues.Count: > 0 })
        {
            ImGui.TextColored(WarnColor, $"{scan.Issues.Count} 個遊戲設定檔可能受損（這次沒有收進備份）：");
            for (var idx = 0; idx < scan.Issues.Count; idx++)
            {
                var issue = scan.Issues[idx];
                using var id = ImRaii.PushId($"game{idx}");
                ImGui.BulletText($"{issue.Path}：{StatusText(issue)}；最近完好備份 {FormatLocal(issue.GoodBackupUtc)}");
                if (issue.GoodZipName is not { } zip) continue;
                ImGui.SameLine();
                using (ImRaii.Disabled(running))
                {
                    if (ImGui.SmallButton("解開那份備份")) StartGameExtract(zip);
                }
            }
        }

        if (gameActionMessage is { } msg) ImGui.TextWrapped(msg);

        if (!ImGui.TreeNodeEx("遊戲設定沒有備份的東西##cfgbakGameExcluded")) return;
        try
        {
            var manifest = scan?.Manifest;
            foreach (var rule in ConfigBackupEngine.GameExclusions)
            {
                var total = manifest?.Excluded.FirstOrDefault(e => e.Pattern == rule.Pattern);
                var size = total == null ? "?" : total.Files == 0 ? "本次沒有" : $"{total.Files} 個檔 {FormatBytes(total.Bytes)}";
                ImGui.BulletText($"{rule.Pattern}：{rule.Reason}（{size}）");
            }
        }
        finally
        {
            ImGui.TreePop();
        }
    }

    /// <param name="zipName"><c>null</c>＝最新一份沒有問題的備份（在背景找，不在繪製時讀檔）。</param>
    private void StartGameExtract(string? zipName)
    {
        if (!StartWork(Work.GameExtract, "extract", extractZip: zipName))
            gameActionMessage = "有備份／檢查正在進行，請稍候再按一次。";
    }

    private void DrawStatus(ConfigBackupEngine eng)
    {
        ImGui.TextUnformatted($"備份位置：{BackupDirDisplay}");
        if (ImGui.IsItemHovered()) TcUi.Tooltip(eng.BackupDir);
        ImGui.SameLine();
        if (ImGui.SmallButton("開啟資料夾##cfgbakOpen"))
        {
            try
            {
                Directory.CreateDirectory(eng.BackupDir);
                Util.OpenLink(eng.BackupDir);
            }
            catch (Exception ex)
            {
                lastActionMessage = $"開啟資料夾失敗：{Sanitize(eng, ex.Message)}";
            }
        }

        var running = Volatile.Read(ref busy) == 1;
        var scan = lastScan;
        var rotation = lastRotation;
        var last = Interlocked.Read(ref lastBackupUtcTicks);

        if (running) ImGui.TextDisabled("備份／檢查中…");
        else if (last == 0) ImGui.TextDisabled(loadScanPending ? "尚未備份（載入後約 20 秒開始）。" : "尚未備份。");
        else
        {
            var text = $"上次備份：{FormatLocal(new DateTime(last, DateTimeKind.Utc))}";
            if (scan is { WroteBackup: true } s)
            {
                text += $"（{TriggerText(s.Manifest.Trigger)}）· {s.Manifest.Files.Count} 個檔 "
                        + $"{FormatBytes(s.Manifest.Files.Sum(f => f.Size))} → zip {FormatBytes(s.Manifest.ZipSize)}";
            }

            ImGui.TextUnformatted(text);
        }

        if (scan != null)
        {
            var masked = scan.Manifest.MaskedFiles.ToList();
            if (masked.Count > 0)
            {
                ImGui.TextUnformatted($"這次{(scan.WroteBackup ? "備份" : "檢查")}遮蔽了 {masked.Count} 個檔的金鑰（滑過看是哪些）");
                if (ImGui.IsItemHovered())
                    TcUi.Tooltip(string.Join("\n", masked.Select(x => $"{x.Path}：鍵「{string.Join("、", x.MaskedKeys!)}」"))
                                     + "\n\n" + SecretExclusionHelp);
            }

            var secrets = scan.Manifest.SecretExcluded;
            if (secrets.Count > 0)
            {
                ImGui.TextColored(WarnColor, $"這次有 {secrets.Count} 個含明文金鑰的設定檔無法只拿掉金鑰，整檔沒收（滑過看是哪些）");
                if (ImGui.IsItemHovered())
                    TcUi.Tooltip(string.Join("\n", secrets.Select(x => $"{x.Path}：鍵「{x.Key}」")) + "\n\n" + SecretExclusionHelp);
            }
        }

        if (rotation != null)
        {
            ImGui.TextDisabled($"目前保留 {rotation.Kept} 份，共 {FormatBytes(rotation.TotalBytes)}。");
            if (ImGui.IsItemHovered())
                TcUi.Tooltip(rotation.PinnedZip != null
                    ? $"最新一份沒有問題的備份（{rotation.PinnedZip}）永遠不會被輪替刪掉。"
                    : "還沒有任何一份「沒有問題」的備份；目前的備份都照一般規則輪替。");
        }

        if (lastError is { } err) ImGui.TextColored(WarnColor, err);

        using (ImRaii.Disabled(running))
        {
            if (ImGui.Button("立刻備份##cfgbakNow")) StartWork(Work.Backup, "manual");
            ImGui.SameLine();
            if (ImGui.Button("重新檢查##cfgbakRescan")) StartWork(Work.ScanOnly, "scan");
        }

        if (lastActionMessage is { } msg) ImGui.TextWrapped(msg);
    }

    private void DrawIssues()
    {
        var scan = lastScan;
        if (scan == null)
        {
            ImGui.TextDisabled("尚未檢查。");
            return;
        }

        if (scan.Issues.Count == 0)
        {
            ImGui.TextColored(OkColor, $"已檢查 {scan.Manifest.Files.Count} 個檔，沒有發現受損或被重置的設定。");
            if (ImGui.IsItemHovered())
                TcUi.Tooltip($"檢查時間：{FormatLocal(scan.FinishedUtc)}");
            return;
        }

        ImGui.TextColored(WarnColor, $"{scan.Issues.Count} 個設定檔可能受損：");
        HelpText.Fold("還原只在該插件停用時能按：插件關閉時會把記憶體裡的設定整份寫回檔案，" +
                           "載入中還原會在它關閉那一刻被靜默蓋掉。請先到插件管理員停用它，還原後再啟用。" +
                           "還原前會把現在的檔另存到備份資料夾的 restore-saved。",
                      sameLine: true);

        RefreshPluginSnapshot();
        var running = Volatile.Read(ref busy) == 1;

        if (!ImGui.BeginTable("##cfgbakIssues", 4,
                ImGuiTableFlags.RowBg | ImGuiTableFlags.Borders | ImGuiTableFlags.SizingStretchProp))
            return;

        try
        {
            ImGui.TableSetupColumn("插件 / 檔案", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("狀況", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("最近完好備份", ImGuiTableColumnFlags.WidthFixed, UiScale.Px(110f));
            ImGui.TableSetupColumn("動作", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableHeadersRow();

            for (var idx = 0; idx < scan.Issues.Count; idx++)
            {
                var issue = scan.Issues[idx];
                using var id = ImRaii.PushId(idx);
                ImGui.TableNextRow();

                ImGui.TableNextColumn();
                (string Name, bool Loaded)? plugin =
                    pluginSnapshot.TryGetValue(issue.Owner, out var p) ? p : null;
                ImGui.TextUnformatted(plugin?.Name ?? issue.Owner);
                ImGui.TextDisabled(issue.Path);

                ImGui.TableNextColumn();
                ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X);
                ImGui.TextUnformatted(StatusText(issue));
                ImGui.PopTextWrapPos();

                ImGui.TableNextColumn();
                if (issue.GoodBackupUtc is { } goodUtc)
                {
                    ImGui.TextUnformatted(FormatLocal(goodUtc));
                    if (issue.GoodMaskedKeys is { Count: > 0 } mk)
                    {
                        ImGui.TextColored(WarnColor, "遮蔽版（金鑰是空的）");
                        if (ImGui.IsItemHovered())
                            TcUi.Tooltip($"這份備份存進去前拿掉了：{string.Join("、", mk)}。\n{MaskedRestoreNote}\n其他設定是完整的。");
                    }
                }
                else ImGui.TextDisabled("沒有");

                ImGui.TableNextColumn();
                var blocker = ConfigBackupEngine.RestoreBlocker(issue.GoodZipName != null, plugin);

                using (ImRaii.Disabled(blocker != null || running))
                {
                    if (ImGui.SmallButton("還原")) Restore(issue);
                }

                ImGui.SameLine();
                using (ImRaii.Disabled(running))
                {
                    if (ImGui.SmallButton("這是我自己改的")) Acknowledge(issue);
                }

                if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                    TcUi.Tooltip("不再對這個檔的現狀提醒，直到它再被修改。之後的備份也會把它當成完好。");

                if (blocker != null)
                {
                    ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X);
                    ImGui.TextColored(WarnColor, blocker);
                    ImGui.PopTextWrapPos();
                }
            }
        }
        finally
        {
            ImGui.EndTable();
        }
    }

    /// <summary>框架執行緒：按下還原。🔴 當下重新列舉一次「有沒有載入」，不信畫面上的快取。</summary>
    private void Restore(ConfigBackupIssue issue)
    {
        if (ConfigBackupEngine.RestoreBlocker(issue.GoodZipName != null, QueryPlugin(issue.Owner)) is { } blocker)
        {
            lastActionMessage = $"沒有還原：{blocker}";
            return;
        }

        if (!StartWork(Work.Restore, "scan", issue))
            lastActionMessage = "有備份／檢查正在進行，請稍候再按一次。";
    }

    private void Acknowledge(ConfigBackupIssue issue)
    {
        Config.Acknowledged[issue.Path] = new ConfigBackupAck { Size = issue.Size, WriteUtcTicks = issue.WriteUtcTicks };
        Plugin.Instance.Config.Save();
        Svc.Log.Information($"[{ModuleInternalName}] 使用者確認 {issue.Path} 的現狀是自己改的（{StatusText(issue)}）");
        StartWork(Work.ScanOnly, "scan");
    }

    /// <returns><see langword="null"/>＝沒有同名的已安裝插件，或列舉失敗（兩者都不准還原）。</returns>
    private static (string Name, bool Loaded)? QueryPlugin(string internalName)
    {
        try
        {
            foreach (var p in Svc.PluginInterface.InstalledPlugins)
            {
                if (string.Equals(p.InternalName, internalName, StringComparison.OrdinalIgnoreCase))
                    return (p.Name, p.IsLoaded);
            }
        }
        catch (Exception ex)
        {
            if (Throttle.Pass($"{ModuleInternalName}-Plugins", 60_000))
                Svc.Log.Information($"[{ModuleInternalName}] 列舉已安裝插件失敗：{ex.Message}");
        }

        return null;
    }

    /// <summary>畫面用的插件清單，一秒最多重抓一次（Draw 路徑上不每幀列舉）。</summary>
    private void RefreshPluginSnapshot()
    {
        var now = Environment.TickCount64;
        if (now - pluginSnapshotAtMs < 1_000) return;
        pluginSnapshotAtMs = now;

        var map = new Dictionary<string, (string, bool)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var p in Svc.PluginInterface.InstalledPlugins)
                map[p.InternalName] = (p.Name, p.IsLoaded);
        }
        catch (Exception ex)
        {
            if (Throttle.Pass($"{ModuleInternalName}-Plugins", 60_000))
                Svc.Log.Information($"[{ModuleInternalName}] 列舉已安裝插件失敗：{ex.Message}");
        }

        pluginSnapshot = map;
    }

    private void DrawRetention()
    {
        var recent = KeepRecent;
        if (ImGui.SliderInt("至少保留最新幾份##cfgbakKeepRecent", ref recent, 3, 30))
        {
            Config.KeepRecent = recent;
            Plugin.Instance.Config.Save();
        }

        var days = KeepDays;
        if (ImGui.SliderInt("最近幾天每天留一份##cfgbakKeepDays", ref days, 1, 60))
        {
            Config.KeepDays = days;
            Plugin.Instance.Config.Save();
        }

        if (ImGui.IsItemHovered())
            TcUi.Tooltip("輪替在每次備份後進行。另外，最新一份沒有問題的備份永遠不刪。");
    }

    private void DrawExclusions()
    {
        if (!ImGui.TreeNodeEx("沒有備份的東西##cfgbakExcluded")) return;

        try
        {
            ImGui.TextDisabled($"單檔超過 {FormatBytes(ConfigBackupEngine.DefaultMaxFileBytes)} 不收；"
                               + $"一份備份最多收 {FormatBytes(ConfigBackupEngine.DefaultMaxTotalBytes)}（原始大小）。");

            var manifest = lastScan?.Manifest;
            foreach (var rule in ConfigBackupEngine.Exclusions)
            {
                var total = manifest?.Excluded.FirstOrDefault(e => e.Pattern == rule.Pattern);
                var size = total == null ? "?" : total.Files == 0 ? "本次沒有" : $"{total.Files} 個檔 {FormatBytes(total.Bytes)}";
                ImGui.BulletText($"{rule.Pattern}：{rule.Reason}（{size}）");
                if (rule.Pattern == ConfigBackupEngine.SecretPattern && ImGui.IsItemHovered())
                    TcUi.Tooltip(SecretExclusionHelp);
            }

            if (manifest != null && manifest.MaskedFiles.Any())
            {
                ImGui.Spacing();
                ImGui.TextUnformatted("上次拿掉金鑰欄位後照常備份的檔（還原後這些鍵是空的）：");
                foreach (var f in manifest.MaskedFiles)
                    ImGui.BulletText($"{f.Path}：鍵「{string.Join("、", f.MaskedKeys!)}」");
            }

            if (manifest is { SecretExcluded.Count: > 0 })
            {
                ImGui.Spacing();
                ImGui.TextUnformatted($"上次因含明文金鑰又無法只拿掉金鑰而整檔排除 {manifest.SecretExcluded.Count} 個檔：");
                foreach (var s in manifest.SecretExcluded)
                    ImGui.BulletText($"{s.Path}（{FormatBytes(s.Size)}）：鍵「{s.Key}」");
            }

            if (manifest == null || manifest.Skipped.Count == 0) return;

            ImGui.Spacing();
            ImGui.TextUnformatted($"上次略過 {manifest.Skipped.Count} 個檔：");
            foreach (var s in manifest.Skipped.Take(50))
                ImGui.BulletText($"{s.Path}（{FormatBytes(s.Size)}）：{s.Reason}");
            if (manifest.Skipped.Count > 50)
                ImGui.TextDisabled($"…另有 {manifest.Skipped.Count - 50} 個，完整清單在備份資料夾的清單檔裡。");
        }
        finally
        {
            ImGui.TreePop();
        }
    }

    private static string StatusText(ConfigBackupIssue i) => i.Status switch
    {
        ConfigFileStatus.Nul => "開頭全是 NUL（寫到一半被中斷，常見於非正常關機）",
        ConfigFileStatus.Empty => "變成空檔",
        ConfigFileStatus.BadJson => "JSON 不完整（被截斷或夾雜 NUL）",
        ConfigFileStatus.Shrunk =>
            $"比最近一次完好時小很多（{FormatBytes(i.ReferenceSize)} → {FormatBytes(i.Size)}），可能被重置成預設值",
        _ => i.Status.ToString(),
    };

    private static string TriggerText(string trigger) => trigger switch
    {
        "load" => "載入時",
        "daily" => "每日",
        "manual" => "手動",
        _ => trigger,
    };

    private static string FormatLocal(DateTime? utc) =>
        utc is { } t ? t.ToLocalTime().ToString("MM-dd HH:mm") : "沒有";

    private static string FormatBytes(long bytes) => bytes switch
    {
        >= 1024L * 1024 * 1024 => $"{bytes / (1024d * 1024 * 1024):0.0} GB",
        >= 1024L * 1024 => $"{bytes / (1024d * 1024):0.0} MB",
        >= 1024 => $"{bytes / 1024d:0.0} KB",
        _ => $"{bytes} B",
    };
}
