using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;

namespace TCToolbox.Core;

// 本檔假設與契約：
// - 純檔案邏輯，不碰任何 Dalamud 服務，任何執行緒都能呼叫（離線探針直接連結本檔測）。
// - 相對路徑一律以 '/' 分隔，大小寫照檔案系統原樣保存；比對規則一律忽略大小寫。
// - 備份＝一個 zip＋同名 .json 清單；清單最後寫，所以「沒有清單的 zip」＝沒寫完。
// - 對來源目錄只讀；唯一會寫來源目錄的是 RestoreFile（呼叫端負責先確認所屬插件沒載入），
//   而且只有 Profile.AllowRestoreIntoSource 的來源准用（遊戲設定資料夾不准）。

/// <summary>單一檔案在一次掃描中的判定。</summary>
public enum ConfigFileStatus
{
    /// <summary>沒有問題（或不是設定類檔案，不檢查）。零值刻意是這個：清單缺欄位時當成沒問題，不製造假警報。</summary>
    Ok = 0,

    /// <summary>開頭全是 NUL（非正常關機的典型樣子）。</summary>
    Nul = 1,

    /// <summary>長度 0。</summary>
    Empty = 2,

    /// <summary>JSON 結構不完整（截斷、括號不成對、夾 NUL）。</summary>
    BadJson = 3,

    /// <summary>比最近一次完好時小很多，可能被重置成預設值。</summary>
    Shrunk = 4,

    /// <summary>有上面任一問題，但使用者說過「這是我自己改的」且檔案沒再變過。</summary>
    Acknowledged = 5,
}

/// <summary>一條排除規則（設定頁照這份清單列出排除了什麼）。</summary>
public sealed record ConfigBackupExclusion(string Pattern, string Reason);

/// <summary>清單裡的一個檔案。</summary>
public sealed class ConfigBackupFileEntry
{
    public string Path { get; set; } = string.Empty;
    public long Size { get; set; }
    public long WriteUtcTicks { get; set; }
    public ConfigFileStatus Status { get; set; }

    /// <summary>判 <see cref="ConfigFileStatus.Shrunk"/> 時拿來比的大小（0＝沒有參考）。</summary>
    public long ReferenceSize { get; set; }

    /// <summary>存進備份的內容的 SHA-256（小寫十六進位）；<c>null</c>＝這類備份不算雜湊，或內容沒存進去。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Sha256 { get; set; }

    /// <summary>存進備份前拿掉的金鑰鍵名（只記鍵名，絕不記值）；<c>null</c>＝原樣收進去。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? MaskedKeys { get; set; }

    /// <summary>存進 zip 的長度（拿掉金鑰後和 <see cref="Size"/> 不同）；<c>null</c>＝和 <see cref="Size"/> 相同。</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? StoredSize { get; set; }

    [JsonIgnore]
    public bool IsMasked => MaskedKeys is { Count: > 0 };
}

/// <summary>判一個檔的內容（相對路徑、讀到的內容、最近一次完好時的大小）。</summary>
public delegate ConfigFileStatus ConfigBackupClassifier(string relPath, ReadOnlySpan<byte> data, long referenceSize);

/// <summary>一種備份來源的規則：收哪些檔、怎麼判壞、讀檔與寫入的嚴格程度。</summary>
public sealed class ConfigBackupProfile
{
    public required string ZipPrefix { get; init; }
    public required IReadOnlyList<ConfigBackupExclusion> Exclusions { get; init; }
    public required Func<string, bool, string?> ExclusionFor { get; init; }
    public required Func<string, string> OwnerOf { get; init; }
    public required ConfigBackupClassifier Classify { get; init; }

    /// <summary>有問題的內容（全 NUL、空檔…）不存進備份，只在清單記下狀態。</summary>
    public bool RejectProblemContent { get; init; }

    /// <summary>讀檔前後大小或修改時間不同＝讀到寫一半的檔，這次不收。</summary>
    public bool RequireStableRead { get; init; }

    /// <summary>記 SHA-256，並在搬入前把暫存 zip 整份讀回比對。</summary>
    public bool VerifyArchive { get; init; }

    /// <summary><see cref="ConfigBackupEngine.RestoreFile"/> 准不准寫回來源資料夾。</summary>
    public bool AllowRestoreIntoSource { get; init; }

    /// <summary>
    /// 讀到的內容含明文金鑰（見 <see cref="ConfigBackupEngine.FindPlaintextSecret"/>）：拿掉那些鍵後收進備份，
    /// 拿不掉（解析失敗）就整檔不收（見 <see cref="ConfigBackupEngine.MaskSecrets"/>）。
    /// </summary>
    public bool ExcludeSecrets { get; init; }

    /// <summary>插件設定（pluginConfigs）。含明文金鑰的檔拿掉金鑰後收。</summary>
    public static readonly ConfigBackupProfile PluginConfigs = new()
    {
        ZipPrefix = ConfigBackupEngine.ZipPrefix,
        Exclusions = ConfigBackupEngine.Exclusions,
        ExclusionFor = ConfigBackupEngine.ExclusionFor,
        OwnerOf = ConfigBackupEngine.OwnerOf,
        Classify = ConfigBackupEngine.Classify,
        AllowRestoreIntoSource = true,
        ExcludeSecrets = true,
    };

    /// <summary>
    /// 遊戲本體的使用者設定資料夾（<c>Framework-&gt;UserPath</c>）：只收根目錄與 <c>FFXIV_CHR*</c> 第一層的 .cfg／.dat。
    /// </summary>
    /// <remarks>🔴 遊戲執行中會改寫這些檔、關閉時也會寫回，所以永遠不寫回來源；還原只解開到備份資料夾讓使用者關遊戲後自己複製。</remarks>
    public static readonly ConfigBackupProfile GameUserData = new()
    {
        ZipPrefix = ConfigBackupEngine.GameZipPrefix,
        Exclusions = ConfigBackupEngine.GameExclusions,
        ExclusionFor = ConfigBackupEngine.GameExclusionFor,
        OwnerOf = ConfigBackupEngine.GameOwnerOf,
        Classify = ConfigBackupEngine.ClassifyGame,
        RejectProblemContent = true,
        RequireStableRead = true,
        VerifyArchive = true,
        AllowRestoreIntoSource = false,
    };
}

/// <summary>沒放進備份的檔案與原因。</summary>
public sealed class ConfigBackupSkip
{
    public string Path { get; set; } = string.Empty;
    public long Size { get; set; }
    public string Reason { get; set; } = string.Empty;
}

/// <summary>因為含明文金鑰而沒放進備份的檔（只記鍵名，絕不記值）。</summary>
public sealed class ConfigBackupSecretSkip
{
    public string Path { get; set; } = string.Empty;
    public long Size { get; set; }
    public string Key { get; set; } = string.Empty;
}

/// <summary>已知會存明文金鑰的插件設定鍵（插件內部名＋JSON 鍵名）。</summary>
public sealed record KnownSecretKey(string Owner, string Key);

/// <summary>每條排除規則這次擋掉多少。</summary>
public sealed class ConfigBackupExcludedTotal
{
    public string Pattern { get; set; } = string.Empty;
    public int Files { get; set; }
    public long Bytes { get; set; }
}

/// <summary>一份備份的清單（存成 zip 旁的 .json）。</summary>
public sealed class ConfigBackupManifest
{
    public int Version { get; set; } = 1;
    public long CreatedUtcTicks { get; set; }
    public string Trigger { get; set; } = string.Empty;
    public string ZipName { get; set; } = string.Empty;
    public long ZipSize { get; set; }
    public List<ConfigBackupFileEntry> Files { get; set; } = [];
    public List<ConfigBackupSkip> Skipped { get; set; } = [];
    public List<ConfigBackupExcludedTotal> Excluded { get; set; } = [];

    /// <summary>含明文金鑰、又拿不掉（解析失敗）而整檔沒收的檔；舊版清單沒有這欄＝空。</summary>
    public List<ConfigBackupSecretSkip> SecretExcluded { get; set; } = [];

    /// <summary>拿掉金鑰後收進來的檔。</summary>
    [JsonIgnore]
    public IEnumerable<ConfigBackupFileEntry> MaskedFiles => Files.Where(f => f.IsMasked);

    /// <summary>沒有任何未確認的問題檔。最新一份乾淨的備份永遠不被輪替刪掉。</summary>
    public bool IsClean => Files.All(f => !ConfigBackupEngine.IsProblem(f.Status));

    public DateTime CreatedUtc => new(CreatedUtcTicks, DateTimeKind.Utc);
}

/// <summary>使用者確認過「這是我自己改的」那一刻的檔案狀態。</summary>
public sealed class ConfigBackupAck
{
    public long Size { get; set; }
    public long WriteUtcTicks { get; set; }
}

/// <summary>掃描發現的一個問題檔，附上能拿來還原的最近一份完好備份。</summary>
/// <param name="GoodMaskedKeys">那份完好備份裡這個檔被拿掉的金鑰鍵名；<c>null</c>＝原樣收的。</param>
public sealed record ConfigBackupIssue(
    string Path,
    string Owner,
    ConfigFileStatus Status,
    long Size,
    long ReferenceSize,
    long WriteUtcTicks,
    string? GoodZipName,
    DateTime? GoodBackupUtc,
    IReadOnlyList<string>? GoodMaskedKeys = null);

/// <summary>一次掃描（可順便寫備份）的結果。</summary>
public sealed record ConfigBackupScanResult(
    DateTime FinishedUtc,
    ConfigBackupManifest Manifest,
    IReadOnlyList<ConfigBackupIssue> Issues,
    bool WroteBackup,
    string? Error);

/// <summary>輪替的結果。</summary>
public sealed record ConfigBackupRotation(int Kept, int Deleted, string? PinnedZip, long TotalBytes);

/// <summary><see cref="ConfigBackupEngine.ReadStable"/> 的結果。</summary>
public sealed record StableRead(byte[]? Data, long Length, DateTime WriteUtc, string? Failure);

public sealed class ConfigBackupEngine
{
    /// <summary>單檔上限。實測最大的設定類檔約 5.3 MB（AutoHook），超過這個的都是資料庫或錄影。</summary>
    public const long DefaultMaxFileBytes = 20L * 1024 * 1024;

    /// <summary>一份備份收錄的原始大小上限。實測排除後約 80 MB。</summary>
    public const long DefaultMaxTotalBytes = 256L * 1024 * 1024;

    /// <summary>判「縮小」的最小參考大小：更小的檔清空一兩筆就會掉一大半。</summary>
    public const long ShrinkMinReferenceBytes = 4 * 1024;

    /// <summary>縮到參考大小的幾分之一以下才算（實測自己編輯的最大縮幅約剩 48%）。</summary>
    public const double ShrinkRatio = 0.20;

    public const string ZipPrefix = "cfgbak-";
    public const string GameZipPrefix = "gamebak-";
    public const string SavedBeforeRestoreDir = "restore-saved";
    public const string ExtractedDir = "extracted";

    private const int HeadProbeBytes = 4096;

    /// <summary>排除規則。順序就是設定頁上的順序。</summary>
    public static readonly ConfigBackupExclusion[] Exclusions =
    [
        new("*/replays/", "戰鬥錄影（BossModReborn 約 2.4 GB）"),
        new("*cache/", "快取：導航網格（vnavmesh meshcache 約 1.2 GB）、內建瀏覽器、語音等，可重建"),
        new("*/logs/、*/log/、*.log", "記錄檔"),
        new("Crossingway/dependencies/", "Crossingway 下載的瀏覽器元件（約 380 MB），可重新下載"),
        new("HuntHelper/Images/", "HuntHelper 下載的地圖圖片，可重新下載"),
        new("ChatTwo/chat-sqlite.db*", "ChatTwo 聊天紀錄資料庫（約 1 GB，不是設定）"),
        new("*.dll、*.exe、*.pak、*.pdb", "程式元件"),
        new("*.wav、*.mp3、*.ogg", "音訊快取"),
        new("*.tmp、*.lock、*-shm、*-journal", "暫存檔、鎖定檔、SQLite 暫存索引"),
        new(SecretPattern, "存著明文的 API 金鑰、配對金鑰、密碼或權杖，而且讀不懂內容、沒辦法只拿掉金鑰的檔：整檔不收" +
                           "（讀得懂的會拿掉金鑰欄位後照常備份）"),
    ];

    /// <summary>含明文金鑰又拿不掉的排除規則名（看內容判，不是看路徑；<see cref="ExclusionFor"/> 永遠不回它）。</summary>
    public const string SecretPattern = "含明文金鑰的設定檔";

    /// <summary>已知存明文金鑰的鍵：值非空（字串或陣列）就排除，不看長度。</summary>
    public static readonly KnownSecretKey[] KnownSecretKeys =
    [
        new("TataruPraise", "GeminiApiKey"),
        new("TataruPraise", "TtsApiKey"),
        new("ChatTwo", "LinkKey"),
        new("ChatTwo", "WebinterfacePassword"),
        new("ChatTwo", "AuthStore"),
        new("Marketbuddy", "SurveyLinkHostKey"),
        new("Marketbuddy", "SurveyLinkClientKey"),
    ];

    /// <summary>通用偵測：鍵名（忽略大小寫）以這些字結尾。</summary>
    public static readonly string[] SecretKeySuffixes =
    [
        "apikey", "api_key", "token", "secret", "password", "passwd", "passphrase",
        "pairedkey", "pairingkey", "accesskey", "privatekey", "authkey", "webhookurl",
    ];

    /// <summary>通用偵測的值至少幾個字元。短值多半是選項名（"Name"、"Off"），不是金鑰。</summary>
    public const int GenericSecretMinLength = 8;

    private static readonly string[] ExcludedExtensions =
        [".log", ".dll", ".exe", ".pak", ".pdb", ".wav", ".mp3", ".ogg", ".tmp", ".lock"];

    private static readonly string[] TextLikeExtensions =
        [".json", ".jsonl", ".yaml", ".yml", ".xml", ".ini", ".toml", ".txt", ".csv", ".lua", ".cfg", ".nfo"];

    private static readonly string[] ShrinkCheckedExtensions = [".json", ".yaml", ".yml"];

    /// <summary>GatherBuddy Reborn 收回 AutoHook 控制權後刻意清成 0 位元組的交接檔：空檔＝沒有待辦，是正常狀態。</summary>
    private const string EmptyWhenIdlePath = "GatherbuddyReborn/autohook_handoff.json";

    private static readonly JsonSerializerOptions ManifestJson = new() { WriteIndented = false };

    public string SourceDir { get; }
    public string BackupDir { get; }
    public long MaxFileBytes { get; init; } = DefaultMaxFileBytes;
    public long MaxTotalBytes { get; init; } = DefaultMaxTotalBytes;
    public ConfigBackupProfile Profile { get; }

    public ConfigBackupEngine(string sourceDir, string backupDir)
        : this(sourceDir, backupDir, ConfigBackupProfile.PluginConfigs)
    {
    }

    public ConfigBackupEngine(string sourceDir, string backupDir, ConfigBackupProfile profile)
    {
        SourceDir = Path.GetFullPath(sourceDir);
        BackupDir = Path.GetFullPath(backupDir);
        Profile = profile;
    }

    /// <summary>測試用：讀完一個檔、還沒複查大小與修改時間之前呼叫（模擬讀的同時被別人寫）。</summary>
    internal Action<string>? AfterReadForTest { get; set; }

    /// <summary>測試用：暫存 zip 寫完、讀回驗證之前呼叫（參數是暫存 zip 路徑，模擬寫壞）。</summary>
    internal Action<string>? BeforeVerifyForTest { get; set; }

    /// <summary>備份位置落在來源目錄裡（會把自己備份進去）就是設定錯誤。</summary>
    public static bool IsInside(string child, string parent)
    {
        var c = Path.GetFullPath(child).TrimEnd('\\', '/') + "\\";
        var p = Path.GetFullPath(parent).TrimEnd('\\', '/') + "\\";
        return c.StartsWith(p, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsProblem(ConfigFileStatus s) =>
        s is ConfigFileStatus.Nul or ConfigFileStatus.Empty or ConfigFileStatus.BadJson or ConfigFileStatus.Shrunk;

    /// <summary>還原按鈕能不能按；回傳擋下的原因（<c>null</c>＝可以）。</summary>
    /// <param name="plugin">同名的已安裝插件；<c>null</c>＝沒有或列舉失敗，兩者都不准（無法確認沒人在用這個檔）。</param>
    public static string? RestoreBlocker(bool hasGoodBackup, (string Name, bool Loaded)? plugin)
    {
        if (!hasGoodBackup) return "沒有完好的備份可還原。";
        if (plugin is not { } p)
            return "認不出這個檔屬於哪個已安裝的插件，無法確認它沒在用；請關掉遊戲後從備份資料夾手動取出。";
        return p.Loaded ? $"「{p.Name}」載入中，請先停用再還原。" : null;
    }

    /// <summary>相對路徑屬於哪個插件：Dalamud 的慣例是 <c>&lt;InternalName&gt;.json</c> 與 <c>&lt;InternalName&gt;/</c>。</summary>
    public static string OwnerOf(string relPath)
    {
        var slash = relPath.IndexOf('/');
        if (slash >= 0) return relPath[..slash];
        return relPath.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? relPath[..^5] : relPath;
    }

    /// <summary>回傳擋下這個路徑的規則（<see cref="Exclusions"/> 的 Pattern）；<c>null</c>＝不排除。</summary>
    public static string? ExclusionFor(string relPath, bool isDirectory)
    {
        var segments = relPath.Split('/');
        var dirCount = isDirectory ? segments.Length : segments.Length - 1;
        for (var i = 0; i < dirCount; i++)
        {
            var seg = segments[i];
            if (seg.Equals("replays", StringComparison.OrdinalIgnoreCase)) return Exclusions[0].Pattern;
            if (seg.EndsWith("cache", StringComparison.OrdinalIgnoreCase)) return Exclusions[1].Pattern;
            if (seg.Equals("logs", StringComparison.OrdinalIgnoreCase) || seg.Equals("log", StringComparison.OrdinalIgnoreCase))
                return Exclusions[2].Pattern;
        }

        if (StartsWithPath(relPath, "Crossingway/dependencies")) return Exclusions[3].Pattern;
        if (StartsWithPath(relPath, "HuntHelper/Images")) return Exclusions[4].Pattern;
        if (isDirectory) return null;

        if (relPath.StartsWith("ChatTwo/chat-sqlite.db", StringComparison.OrdinalIgnoreCase)) return Exclusions[5].Pattern;

        var ext = Path.GetExtension(relPath).ToLowerInvariant();
        var extIndex = Array.IndexOf(ExcludedExtensions, ext);
        if (extIndex >= 0)
        {
            return ext switch
            {
                ".log" => Exclusions[2].Pattern,
                ".dll" or ".exe" or ".pak" or ".pdb" => Exclusions[6].Pattern,
                ".wav" or ".mp3" or ".ogg" => Exclusions[7].Pattern,
                _ => Exclusions[8].Pattern,
            };
        }

        if (relPath.EndsWith("-shm", StringComparison.OrdinalIgnoreCase) ||
            relPath.EndsWith("-journal", StringComparison.OrdinalIgnoreCase))
            return Exclusions[8].Pattern;

        return null;
    }

    /// <summary>遊戲設定資料夾的排除規則。收錄是白名單：不在這兩處的 .cfg／.dat 一律算「其他」。</summary>
    public static readonly ConfigBackupExclusion[] GameExclusions =
    [
        new("screenshots/", "截圖"),
        new("FFXIV_CHR*/log/", "聊天記錄"),
        new("其他", "不是遊戲設定的檔案與資料夾（只收根目錄與 FFXIV_CHR* 裡的 .cfg、.dat）"),
    ];

    private const string CharacterDirPrefix = "FFXIV_CHR";

    private static bool IsGameConfigExt(string relPath)
    {
        var ext = Path.GetExtension(relPath);
        return ext.Equals(".cfg", StringComparison.OrdinalIgnoreCase) || ext.Equals(".dat", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>遊戲設定資料夾版的 <see cref="ExclusionFor"/>。</summary>
    public static string? GameExclusionFor(string relPath, bool isDirectory)
    {
        var segments = relPath.Split('/');
        var inCharDir = segments.Length >= 2 && segments[0].StartsWith(CharacterDirPrefix, StringComparison.OrdinalIgnoreCase);

        if (isDirectory)
        {
            if (segments.Length == 1)
            {
                if (segments[0].StartsWith(CharacterDirPrefix, StringComparison.OrdinalIgnoreCase)) return null;
                return segments[0].Equals("screenshots", StringComparison.OrdinalIgnoreCase)
                    ? GameExclusions[0].Pattern
                    : GameExclusions[2].Pattern;
            }

            return inCharDir && segments.Length == 2 && segments[1].Equals("log", StringComparison.OrdinalIgnoreCase)
                ? GameExclusions[1].Pattern
                : GameExclusions[2].Pattern;
        }

        if (segments.Length == 1 || (inCharDir && segments.Length == 2))
            return IsGameConfigExt(relPath) ? null : GameExclusions[2].Pattern;
        return GameExclusions[2].Pattern;
    }

    /// <summary>遊戲設定檔屬於哪個角色資料夾；根目錄的檔歸「共用」。</summary>
    public static string GameOwnerOf(string relPath)
    {
        var slash = relPath.IndexOf('/');
        return slash >= 0 ? relPath[..slash] : "共用";
    }

    /// <summary>遊戲設定檔的判定：.cfg／.dat 變成空檔或開頭全 NUL 就是壞的；遊戲的設定檔不會合法地長這樣。</summary>
    public static ConfigFileStatus ClassifyGame(string relPath, ReadOnlySpan<byte> data, long referenceSize)
    {
        if (!IsGameConfigExt(relPath)) return ConfigFileStatus.Ok;
        if (data.Length == 0) return ConfigFileStatus.Empty;
        var head = data[..Math.Min(HeadProbeBytes, data.Length)];
        return head.IndexOfAnyExcept((byte)0) < 0 ? ConfigFileStatus.Nul : ConfigFileStatus.Ok;
    }

    private static bool StartsWithPath(string relPath, string prefix) =>
        relPath.Equals(prefix, StringComparison.OrdinalIgnoreCase) ||
        relPath.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 判一個檔的內容。<paramref name="referenceSize"/>＝最近一次完好時的大小（0＝沒有）。
    /// </summary>
    /// <remarks>只檢查文字類設定檔；資料庫、圖片等二進位檔一律 Ok（全 0 開頭對它們可能是正常的）。</remarks>
    public static ConfigFileStatus Classify(string relPath, ReadOnlySpan<byte> data, long referenceSize)
    {
        var ext = Path.GetExtension(relPath).ToLowerInvariant();
        if (Array.IndexOf(TextLikeExtensions, ext) < 0) return ConfigFileStatus.Ok;

        var shrinkChecked = Array.IndexOf(ShrinkCheckedExtensions, ext) >= 0;
        if (data.Length == 0)
            return shrinkChecked && !relPath.Equals(EmptyWhenIdlePath, StringComparison.OrdinalIgnoreCase)
                ? ConfigFileStatus.Empty
                : ConfigFileStatus.Ok;

        var head = data[..Math.Min(HeadProbeBytes, data.Length)];
        if (head.IndexOfAnyExcept((byte)0) < 0) return ConfigFileStatus.Nul;

        if (ext == ".json" && !LooksBinary(data) && !IsStructurallyCompleteJson(data)) return ConfigFileStatus.BadJson;

        if (shrinkChecked && IsShrunk(data.Length, referenceSize)) return ConfigFileStatus.Shrunk;

        return ConfigFileStatus.Ok;
    }

    /// <summary>
    /// 副檔名是 .json、內容卻不是文字 JSON（GatherBuddyReborn 把 MessagePack 存成 .json）：第一個非空白位元組
    /// 既不是 NUL、也不是 JSON 值或註解的開頭。開頭是 NUL 不算二進位，照舊交給結構檢查判成受損。
    /// </summary>
    public static bool LooksBinary(ReadOnlySpan<byte> d)
    {
        var i = d.Length >= 3 && d[0] == 0xEF && d[1] == 0xBB && d[2] == 0xBF ? 3 : 0;
        while (i < d.Length && d[i] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') i++;
        if (i >= d.Length || d[i] == 0) return false;
        return d[i] is not ((byte)'{' or (byte)'[' or (byte)'"' or (byte)'-' or (>= (byte)'0' and <= (byte)'9')
            or (byte)'t' or (byte)'f' or (byte)'n' or (byte)'N' or (byte)'I' or (byte)'/');
    }

    /// <summary>
    /// 找 .json 設定裡的明文金鑰，回傳第一個命中的鍵名（<c>null</c>＝沒有）。只看鍵名與值的形狀，任何深度都算。
    /// 已知鍵（<see cref="KnownSecretKeys"/>）：值是非空字串或非空陣列就算；
    /// 通用鍵（<see cref="SecretKeySuffixes"/>）：值要是至少 <see cref="GenericSecretMinLength"/> 字、不含空白的字串。
    /// </summary>
    /// <remarks>寧可多排除：誤判只是那個檔不進備份（設定頁看得到檔名與鍵名），漏判才會多一份金鑰副本。</remarks>
    public static string? FindPlaintextSecret(string relPath, ReadOnlySpan<byte> d)
    {
        if (!Path.GetExtension(relPath).Equals(".json", StringComparison.OrdinalIgnoreCase) || LooksBinary(d)) return null;
        var owner = OwnerOf(relPath);

        var i = d.Length >= 3 && d[0] == 0xEF && d[1] == 0xBB && d[2] == 0xBF ? 3 : 0;
        while (i < d.Length)
        {
            var c = d[i];
            if (c == '/' && i + 1 < d.Length && (d[i + 1] == '/' || d[i + 1] == '*'))
            {
                if (!SkipComment(d, ref i)) return null;
                continue;
            }

            if (c != '"')
            {
                i++;
                continue;
            }

            var keyStart = i + 1;
            if (!SkipString(d, ref i)) return null;
            var keyEnd = i - 1;
            var j = SkipBlank(d, i);
            if (j >= d.Length || d[j] != ':') continue;

            var key = System.Text.Encoding.UTF8.GetString(d[keyStart..keyEnd]);
            var v = SkipBlank(d, j + 1);
            i = v;
            if (v >= d.Length) return null;

            var known = IsKnownSecretKey(owner, key);
            if (d[v] == '"')
            {
                var valStart = v + 1;
                if (!SkipString(d, ref i)) return null;
                var val = d[valStart..(i - 1)];
                if (known ? val.Length > 0 && val.IndexOfAnyExcept(Blank) >= 0 : IsGenericSecret(key, val)) return key;
            }
            else if (known && d[v] == '[' && SkipBlank(d, v + 1) is var first && first < d.Length && d[first] != ']')
                return key;
        }

        return null;
    }

    private static ReadOnlySpan<byte> Blank => " \t\r\n"u8;

    private static int SkipBlank(ReadOnlySpan<byte> d, int i)
    {
        while (i < d.Length && Blank.Contains(d[i])) i++;
        return i;
    }

    private static bool IsKnownSecretKey(string owner, string key)
    {
        foreach (var k in KnownSecretKeys)
        {
            if (k.Owner.Equals(owner, StringComparison.OrdinalIgnoreCase) && k.Key.Equals(key, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static bool IsGenericSecret(string key, ReadOnlySpan<byte> value)
    {
        if (value.Length < GenericSecretMinLength || value.IndexOfAny(Blank) >= 0) return false;
        foreach (var s in SecretKeySuffixes)
        {
            if (key.EndsWith(s, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }

    private static readonly JsonDocumentOptions MaskParseOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true, MaxDepth = 256,
    };

    private static readonly JsonWriterOptions MaskWriteOptions = new()
    {
        Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// 把 .json 設定裡 <see cref="FindPlaintextSecret"/> 會命中的鍵整個拿掉（任何深度），回傳要存進備份的內容；
    /// 鍵名照順序去重後填進 <paramref name="maskedKeys"/>。解析失敗、沒拿到任何鍵、或拿完還找得到金鑰都回 <c>null</c>（呼叫端整檔不收）。
    /// </summary>
    /// <remarks>
    /// 刻意拿掉鍵而不是填空字串：還原後插件讀到的是「沒設過」的預設值（等同新安裝）。
    /// 空字串對某些插件是合法狀態：ChatTwo 網頁介面拿空字串當密碼比對，送空白密碼就能登入。
    /// 其餘欄位與 <c>$type</c> 照原順序保留；註解會消失、縮排與跳脫寫法可能不同，內容等價。
    /// </remarks>
    public static byte[]? MaskSecrets(string relPath, byte[] data, List<string> maskedKeys)
    {
        if (!Path.GetExtension(relPath).Equals(".json", StringComparison.OrdinalIgnoreCase) || LooksBinary(data)) return null;
        var bom = data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF;
        var owner = OwnerOf(relPath);
        var keys = new List<string>();
        byte[] result;
        try
        {
            var root = JsonNode.Parse(data.AsSpan(bom ? 3 : 0), documentOptions: MaskParseOptions);
            if (root == null) return null;
            StripSecrets(root, owner, keys);
            if (keys.Count == 0) return null;

            using var ms = new MemoryStream(data.Length);
            if (bom) ms.Write([0xEF, 0xBB, 0xBF]);
            using (var w = new Utf8JsonWriter(ms, MaskWriteOptions)) root.WriteTo(w);
            result = ms.ToArray();
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException or FormatException)
        {
            return null;
        }

        if (FindPlaintextSecret(relPath, result) != null) return null;
        foreach (var k in keys)
        {
            if (!maskedKeys.Contains(k, StringComparer.Ordinal)) maskedKeys.Add(k);
        }

        return result;
    }

    private static void StripSecrets(JsonNode node, string owner, List<string> keys)
    {
        if (node is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (item != null) StripSecrets(item, owner, keys);
            }

            return;
        }

        if (node is not JsonObject obj) return;
        List<string>? remove = null;
        foreach (var (name, value) in obj)
        {
            if (value == null) continue;
            if (IsSecretValue(owner, name, value)) (remove ??= []).Add(name);
            else StripSecrets(value, owner, keys);
        }

        if (remove == null) return;
        foreach (var name in remove)
        {
            obj.Remove(name);
            keys.Add(name);
        }
    }

    /// <summary>和 <see cref="FindPlaintextSecret"/> 同一套判準，只是看解析後的值。</summary>
    private static bool IsSecretValue(string owner, string key, JsonNode value)
    {
        var kind = value.GetValueKind();
        if (IsKnownSecretKey(owner, key))
        {
            if (kind == JsonValueKind.Array) return value.AsArray().Count > 0;
            return kind == JsonValueKind.String && value.GetValue<string>().AsSpan().IndexOfAnyExcept(" \t\r\n") >= 0;
        }

        return kind == JsonValueKind.String && IsGenericSecret(key, System.Text.Encoding.UTF8.GetBytes(value.GetValue<string>()));
    }

    public static bool IsShrunk(long size, long referenceSize) =>
        referenceSize >= ShrinkMinReferenceBytes &&
        size < referenceSize * ShrinkRatio &&
        referenceSize - size >= 3 * 1024;

    /// <summary>
    /// JSON 結構完整性檢查（不是完整解析）：括號成對、字串有收尾、根值之後只剩空白、沒有 NUL。
    /// </summary>
    /// <remarks>
    /// 刻意不用 System.Text.Json 解析：Newtonsoft 寫出的 NaN／Infinity、註解、尾逗號在它眼裡都是錯，
    /// 會把正常的設定報成受損。非正常關機的損壞形狀是截斷與 NUL，這裡只抓這兩種。
    /// </remarks>
    public static bool IsStructurallyCompleteJson(ReadOnlySpan<byte> d)
    {
        var i = 0;
        if (d.Length >= 3 && d[0] == 0xEF && d[1] == 0xBB && d[2] == 0xBF) i = 3;
        else if (d.Length >= 2 && ((d[0] == 0xFF && d[1] == 0xFE) || (d[0] == 0xFE && d[1] == 0xFF))) return true;

        var stack = new List<byte>(16);
        var rootDone = false;
        var sawAnything = false;

        while (i < d.Length)
        {
            var c = d[i];
            if (c == 0) return false;

            if (c is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
            {
                i++;
                continue;
            }

            if (c == '/' && i + 1 < d.Length && (d[i + 1] == '/' || d[i + 1] == '*'))
            {
                if (!SkipComment(d, ref i)) return false;
                continue;
            }

            if (rootDone) return false;
            sawAnything = true;

            switch (c)
            {
                case (byte)'"':
                    if (!SkipString(d, ref i)) return false;
                    if (stack.Count == 0) rootDone = true;
                    continue;
                case (byte)'{':
                    stack.Add((byte)'}');
                    break;
                case (byte)'[':
                    stack.Add((byte)']');
                    break;
                case (byte)'}':
                case (byte)']':
                    if (stack.Count == 0 || stack[^1] != c) return false;
                    stack.RemoveAt(stack.Count - 1);
                    if (stack.Count == 0) rootDone = true;
                    break;
                default:
                    if (stack.Count == 0)
                    {
                        // 根是純量（數字、true、null…）：吃到分隔字元為止。
                        while (i < d.Length && d[i] is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n' or 0))
                            i++;
                        rootDone = true;
                        continue;
                    }

                    break;
            }

            i++;
        }

        return sawAnything && stack.Count == 0;
    }

    private static bool SkipString(ReadOnlySpan<byte> d, ref int i)
    {
        i++;
        while (i < d.Length)
        {
            var b = d[i];
            if (b == 0) return false;
            if (b == '\\')
            {
                i += 2;
                continue;
            }

            i++;
            if (b == '"') return true;
        }

        return false;
    }

    private static bool SkipComment(ReadOnlySpan<byte> d, ref int i)
    {
        if (d[i + 1] == '/')
        {
            while (i < d.Length && d[i] != '\n') i++;
            return true;
        }

        i += 2;
        while (i + 1 < d.Length)
        {
            if (d[i] == '*' && d[i + 1] == '/')
            {
                i += 2;
                return true;
            }

            i++;
        }

        return false;
    }

    /// <summary>讀回所有寫完的清單（新到舊）。讀不了的清單跳過並記在 <paramref name="problems"/>。</summary>
    public List<ConfigBackupManifest> LoadManifests(List<string>? problems = null)
    {
        var result = new List<ConfigBackupManifest>();
        if (!Directory.Exists(BackupDir)) return result;

        foreach (var path in Directory.EnumerateFiles(BackupDir, Profile.ZipPrefix + "*.json"))
        {
            try
            {
                var bytes = File.ReadAllBytes(path);
                var manifest = JsonSerializer.Deserialize<ConfigBackupManifest>(bytes, ManifestJson);
                if (manifest == null || manifest.CreatedUtcTicks <= 0) continue;
                if (!File.Exists(System.IO.Path.Combine(BackupDir, manifest.ZipName))) continue;
                result.Add(manifest);
            }
            catch (Exception ex)
            {
                problems?.Add($"{System.IO.Path.GetFileName(path)}：{ex.Message}");
            }
        }

        result.Sort((a, b) => b.CreatedUtcTicks.CompareTo(a.CreatedUtcTicks));
        return result;
    }

    /// <summary>
    /// 掃描來源目錄；<paramref name="writeZip"/> 為真時同一趟把檔案寫進新的備份。
    /// </summary>
    /// <param name="acks">使用者確認過的檔案（相對路徑 → 確認當下的大小與修改時間）。呼叫端給快照，這裡只讀。</param>
    public ConfigBackupScanResult Scan(
        bool writeZip, string trigger, IReadOnlyDictionary<string, ConfigBackupAck> acks,
        DateTime nowUtc, CancellationToken token)
    {
        var history = LoadManifests();
        var reference = BuildReference(history);

        var manifest = new ConfigBackupManifest { CreatedUtcTicks = nowUtc.Ticks, Trigger = trigger };
        var excluded = new Dictionary<string, ConfigBackupExcludedTotal>();
        var candidates = new List<(string Rel, FileInfo Info)>();
        CollectFiles(new DirectoryInfo(SourceDir), string.Empty, candidates, excluded, manifest.Skipped);
        manifest.Excluded = Profile.Exclusions
            .Select(e => excluded.TryGetValue(e.Pattern, out var t) ? t : new ConfigBackupExcludedTotal { Pattern = e.Pattern })
            .ToList();
        var secretTotal = manifest.Excluded.FirstOrDefault(e => e.Pattern == SecretPattern);

        string? tmpZip = null;
        FileStream? zipStream = null;
        ZipArchive? zip = null;
        var wrote = false;
        try
        {
            if (writeZip)
            {
                Directory.CreateDirectory(BackupDir);
                var stamp = nowUtc.ToLocalTime().ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
                manifest.ZipName = $"{Profile.ZipPrefix}{stamp}-{trigger}.zip";
                tmpZip = System.IO.Path.Combine(BackupDir, manifest.ZipName + ".tmp");
                zipStream = new FileStream(tmpZip, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                zip = new ZipArchive(zipStream, ZipArchiveMode.Create, leaveOpen: true);
            }

            long total = 0;
            foreach (var (rel, info) in candidates)
            {
                token.ThrowIfCancellationRequested();

                if (info.Length > MaxFileBytes)
                {
                    manifest.Skipped.Add(new ConfigBackupSkip { Path = rel, Size = info.Length, Reason = "單檔超過上限" });
                    continue;
                }

                if (total + info.Length > MaxTotalBytes)
                {
                    manifest.Skipped.Add(new ConfigBackupSkip { Path = rel, Size = info.Length, Reason = "整份超過上限" });
                    continue;
                }

                byte[] data;
                DateTime writeUtc;
                var unstable = false;
                try
                {
                    var before = Profile.RequireStableRead ? Stat(info.FullName) : default;

                    // 對方可能正開著這個檔：只要它允許讀就讀，不允許就跳過，絕不搶鎖。
                    using (var fs = new FileStream(info.FullName, FileMode.Open, FileAccess.Read,
                               FileShare.ReadWrite | FileShare.Delete, bufferSize: 0))
                    {
                        data = ReadAll(fs, MaxFileBytes);
                    }

                    writeUtc = File.GetLastWriteTimeUtc(info.FullName);
                    if (Profile.RequireStableRead)
                    {
                        AfterReadForTest?.Invoke(rel);
                        var after = Stat(info.FullName);
                        unstable = after != before || after.Length != data.Length;
                        writeUtc = after.WriteUtc;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    manifest.Skipped.Add(new ConfigBackupSkip
                    {
                        Path = rel, Size = info.Length,
                        Reason = ex is UnauthorizedAccessException ? "沒有讀取權限" : "檔案被鎖住（可能正在寫入）",
                    });
                    continue;
                }

                if (data.Length > MaxFileBytes)
                {
                    manifest.Skipped.Add(new ConfigBackupSkip { Path = rel, Size = data.Length, Reason = "單檔超過上限" });
                    continue;
                }

                if (unstable)
                {
                    manifest.Skipped.Add(new ConfigBackupSkip
                        { Path = rel, Size = data.Length, Reason = "讀取時檔案正在被寫入，這次不收（下次備份再收）" });
                    continue;
                }

                // 判定與大小一律看原檔；只有存進 zip 的是拿掉金鑰的版本。
                // 整檔不收的不進 Files：問題檔的「最近完好備份」只從真的收進去的檔找。
                var stored = data;
                List<string>? maskedKeys = null;
                if (Profile.ExcludeSecrets && FindPlaintextSecret(rel, data) is { } secretKey)
                {
                    maskedKeys = [];
                    if (MaskSecrets(rel, data, maskedKeys) is { } masked) stored = masked;
                    else
                    {
                        manifest.SecretExcluded.Add(new ConfigBackupSecretSkip { Path = rel, Size = data.Length, Key = secretKey });
                        if (secretTotal != null)
                        {
                            secretTotal.Files++;
                            secretTotal.Bytes += data.Length;
                        }

                        continue;
                    }
                }

                reference.TryGetValue(rel, out var refSize);
                var status = Profile.Classify(rel, data, refSize);
                if (IsProblem(status) && acks.TryGetValue(rel, out var ack) &&
                    ack.Size == data.Length && ack.WriteUtcTicks == writeUtc.Ticks)
                    status = ConfigFileStatus.Acknowledged;

                var store = !(Profile.RejectProblemContent && IsProblem(status));
                var fileEntry = new ConfigBackupFileEntry
                {
                    Path = rel, Size = data.Length, WriteUtcTicks = writeUtc.Ticks, Status = status, ReferenceSize = refSize,
                    Sha256 = Profile.VerifyArchive && store ? Convert.ToHexStringLower(SHA256.HashData(stored)) : null,
                    MaskedKeys = maskedKeys,
                    StoredSize = ReferenceEquals(stored, data) ? null : stored.Length,
                };
                manifest.Files.Add(fileEntry);
                total += data.Length;

                if (zip != null && store)
                {
                    var entry = zip.CreateEntry(rel, CompressionLevel.Optimal);
                    if (writeUtc.Year is >= 1980 and < 2107) entry.LastWriteTime = writeUtc.ToLocalTime();
                    using var es = entry.Open();
                    es.Write(stored, 0, stored.Length);
                }
            }

            if (zip != null)
            {
                zip.Dispose();
                zip = null;
                zipStream!.Flush(true);
                manifest.ZipSize = zipStream.Length;
                zipStream.Dispose();
                zipStream = null;

                if (Profile.VerifyArchive)
                {
                    BeforeVerifyForTest?.Invoke(tmpZip!);
                    VerifyArchive(tmpZip!, manifest);
                }

                var finalZip = System.IO.Path.Combine(BackupDir, manifest.ZipName);
                File.Move(tmpZip!, finalZip);
                tmpZip = null;
                WriteManifest(manifest);
                wrote = true;
            }
        }
        finally
        {
            zip?.Dispose();
            zipStream?.Dispose();
            if (tmpZip != null) TryDelete(tmpZip);
        }

        var issues = BuildIssues(manifest, history);
        return new ConfigBackupScanResult(DateTime.UtcNow, manifest, issues, wrote, null);
    }

    private readonly record struct FileStamp(long Length, DateTime WriteUtc);

    private static FileStamp Stat(string path)
    {
        var fi = new FileInfo(path);
        return new FileStamp(fi.Length, fi.LastWriteTimeUtc);
    }

    /// <summary>
    /// 和 <see cref="Scan"/> 同一套讀法讀單一檔：不搶鎖、讀前讀後大小與修改時間都要相同。
    /// 失敗時 <see cref="StableRead.Failure"/> 是給人看的原因，<see cref="StableRead.Data"/> 為 <c>null</c>。
    /// </summary>
    public static StableRead ReadStable(string path, long cap = DefaultMaxFileBytes)
    {
        try
        {
            var before = Stat(path);
            if (before.Length > cap) return new StableRead(null, before.Length, before.WriteUtc, "單檔超過上限");
            byte[] data;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0))
                data = ReadAll(fs, cap);
            var after = Stat(path);
            if (after != before || after.Length != data.Length)
                return new StableRead(null, after.Length, after.WriteUtc, "讀取時檔案正在被寫入");
            return new StableRead(data, after.Length, after.WriteUtc, null);
        }
        catch (FileNotFoundException)
        {
            return new StableRead(null, 0, default, "檔案不存在");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new StableRead(null, 0, default,
                ex is UnauthorizedAccessException ? "沒有讀取權限" : "檔案被鎖住（可能正在寫入）");
        }
    }

    /// <summary>讀出備份裡的一個檔，並對清單記的長度與 SHA-256；對不上或清單沒有雜湊就擲例外。</summary>
    public byte[] ReadBackupEntry(string zipName, string relPath)
    {
        if (!IsOwnZipName(zipName)) throw new InvalidOperationException("備份檔名不合法");
        var manifest = LoadManifests().FirstOrDefault(m => string.Equals(m.ZipName, zipName, StringComparison.Ordinal))
                       ?? throw new FileNotFoundException("找不到這份備份的清單", zipName);
        var entryInfo = manifest.Files.FirstOrDefault(f => string.Equals(f.Path, relPath, StringComparison.Ordinal) && f.Sha256 != null)
                        ?? throw new FileNotFoundException("備份裡沒有這個檔", relPath);

        using var zip = ZipFile.OpenRead(Path.Combine(BackupDir, zipName));
        var entry = zip.GetEntry(relPath) ?? throw new FileNotFoundException("備份裡沒有這個檔", relPath);
        var data = ReadEntry(entry);
        if (data.Length != (entryInfo.StoredSize ?? entryInfo.Size) ||
            Convert.ToHexStringLower(SHA256.HashData(data)) != entryInfo.Sha256)
            throw new InvalidDataException($"備份裡的 {relPath} 和清單記的雜湊對不上");
        return data;
    }

    /// <summary>暫存 zip 寫完後整份讀回：清單裡有雜湊的檔必須在、長度與 SHA-256 都對；多出的項目也算壞。失敗擲例外。</summary>
    private static void VerifyArchive(string zipPath, ConfigBackupManifest manifest)
    {
        var expected = manifest.Files.Where(f => f.Sha256 != null)
            .ToDictionary(f => f.Path, f => f, StringComparer.Ordinal);
        using var zip = ZipFile.OpenRead(zipPath);
        if (zip.Entries.Count != expected.Count)
            throw new InvalidDataException($"備份寫入後驗證失敗：應有 {expected.Count} 個檔，讀回 {zip.Entries.Count} 個");

        // 邊讀邊算雜湊：只比長度與 SHA-256，不必把每個檔整份讀進記憶體。檢查順序與訊息同 ReadEntry。
        var buffer = new byte[ReadChunkBytes];
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> digest = stackalloc byte[32];
        foreach (var entry in zip.Entries)
        {
            if (!expected.TryGetValue(entry.FullName, out var f))
                throw new InvalidDataException($"備份寫入後驗證失敗：多出 {entry.FullName}");
            long length = 0;
            using (var es = entry.Open())
            {
                int n;
                while ((n = es.Read(buffer, 0, buffer.Length)) > 0)
                {
                    sha.AppendData(buffer, 0, n);
                    length += n;
                }
            }

            sha.GetHashAndReset(digest);
            if (length != entry.Length) throw new InvalidDataException("備份內容長度對不上");
            if (length != (f.StoredSize ?? f.Size) || Convert.ToHexStringLower(digest) != f.Sha256)
                throw new InvalidDataException($"備份寫入後驗證失敗：{entry.FullName} 內容對不上");
        }
    }

    /// <summary>預配長度的上限：zip 檔頭記的長度不可信，壞檔不該一次要一大塊記憶體。</summary>
    private const int EntryPresizeLimitBytes = 64 * 1024 * 1024;

    private const int ReadChunkBytes = 81920;

    private static byte[] ReadEntry(ZipArchiveEntry entry)
    {
        using var es = entry.Open();
        using var ms = new MemoryStream((int)Math.Clamp(entry.Length, 0, EntryPresizeLimitBytes));
        es.CopyTo(ms);
        if (ms.Length != entry.Length) throw new InvalidDataException("備份內容長度對不上");
        // 緩衝長度剛好等於內容長度＝它就是整份內容，不再複製一份。
        return ms.Capacity == ms.Length ? ms.GetBuffer() : ms.ToArray();
    }

    /// <summary>
    /// 讀到檔尾，或讀到超過 <paramref name="cap"/> 為止（超過時回傳的比 cap 長，呼叫端據此判上限）。
    /// 長度已知且在上限內時配剛好的陣列一次讀滿，再試讀確認到了檔尾；讀的途中檔案變長或變短就從頭改用 <see cref="ReadChunked"/>，結果和它相同。
    /// </summary>
    private static byte[] ReadAll(FileStream fs, long cap)
    {
        if (fs.CanSeek && fs.Position == 0)
        {
            var len = fs.Length;
            if (len <= cap && len <= Array.MaxLength)
            {
                var data = len == 0 ? [] : new byte[len];
                var got = 0;
                int n;
                while (got < data.Length && (n = fs.Read(data, got, data.Length - got)) > 0) got += n;
                Span<byte> probe = stackalloc byte[1];
                if (got == data.Length && fs.Read(probe) == 0) return data;
                fs.Position = 0;
            }
        }

        return ReadChunked(fs, cap);
    }

    private static byte[] ReadChunked(FileStream fs, long cap)
    {
        using var ms = new MemoryStream(fs.CanSeek ? (int)Math.Min(fs.Length, cap + 1) : 0);
        var buffer = new byte[ReadChunkBytes];
        int n;
        while ((n = fs.Read(buffer, 0, buffer.Length)) > 0)
        {
            ms.Write(buffer, 0, n);
            if (ms.Length > cap) break;
        }

        return ms.ToArray();
    }

    private void WriteManifest(ConfigBackupManifest manifest)
    {
        var path = System.IO.Path.Combine(BackupDir, System.IO.Path.ChangeExtension(manifest.ZipName, ".json"));
        var tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(fs, manifest, ManifestJson);
            fs.Flush(true);
        }

        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>每個檔「最近一次完好」時的大小（判縮小用）。</summary>
    private static Dictionary<string, long> BuildReference(List<ConfigBackupManifest> newestFirst)
    {
        var map = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in newestFirst)
        {
            foreach (var f in m.Files)
            {
                if (IsProblem(f.Status)) continue;
                map.TryAdd(f.Path, f.Size);
            }
        }

        return map;
    }

    private List<ConfigBackupIssue> BuildIssues(ConfigBackupManifest current, List<ConfigBackupManifest> history)
    {
        var issues = new List<ConfigBackupIssue>();
        foreach (var f in current.Files)
        {
            if (!IsProblem(f.Status)) continue;

            ConfigBackupManifest? good = null;
            ConfigBackupFileEntry? goodEntry = null;
            foreach (var m in history)
            {
                goodEntry = m.Files.FirstOrDefault(x =>
                    string.Equals(x.Path, f.Path, StringComparison.OrdinalIgnoreCase) && !IsProblem(x.Status));
                if (goodEntry != null)
                {
                    good = m;
                    break;
                }
            }

            issues.Add(new ConfigBackupIssue(f.Path, Profile.OwnerOf(f.Path), f.Status, f.Size, f.ReferenceSize, f.WriteUtcTicks,
                good?.ZipName, good?.CreatedUtc, goodEntry is { IsMasked: true } ? goodEntry.MaskedKeys : null));
        }

        return issues;
    }

    private void CollectFiles(
        DirectoryInfo dir, string relDir, List<(string, FileInfo)> files,
        Dictionary<string, ConfigBackupExcludedTotal> excluded, List<ConfigBackupSkip> skipped)
    {
        IEnumerable<FileSystemInfo> children;
        try
        {
            children = dir.EnumerateFileSystemInfos().ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            skipped.Add(new ConfigBackupSkip { Path = relDir + "/", Reason = "資料夾讀不到" });
            return;
        }

        foreach (var child in children)
        {
            var rel = relDir.Length == 0 ? child.Name : relDir + "/" + child.Name;
            var isDir = child is DirectoryInfo;

            // 目錄連結可能指回自己或別處，不跟進去。
            if ((child.Attributes & FileAttributes.ReparsePoint) != 0) continue;

            var rule = Profile.ExclusionFor(rel, isDir);
            if (rule != null)
            {
                if (!excluded.TryGetValue(rule, out var t)) excluded[rule] = t = new ConfigBackupExcludedTotal { Pattern = rule };
                if (isDir) AddDirectorySize((DirectoryInfo)child, t);
                else
                {
                    t.Files++;
                    t.Bytes += ((FileInfo)child).Length;
                }

                continue;
            }

            if (isDir)
            {
                if (SameDir(child.FullName, BackupDir)) continue;
                CollectFiles((DirectoryInfo)child, rel, files, excluded, skipped);
            }
            else files.Add((rel, (FileInfo)child));
        }
    }

    private static bool SameDir(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'),
            StringComparison.OrdinalIgnoreCase);

    private static void AddDirectorySize(DirectoryInfo dir, ConfigBackupExcludedTotal total)
    {
        try
        {
            foreach (var f in dir.EnumerateFiles("*", new EnumerationOptions
                     {
                         RecurseSubdirectories = true, IgnoreInaccessible = true,
                         AttributesToSkip = FileAttributes.ReparsePoint,
                     }))
            {
                total.Files++;
                total.Bytes += f.Length;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// 輪替：留最新 <paramref name="keepRecent"/> 份、最近 <paramref name="keepDays"/> 天每天最新的一份，
    /// 以及最新一份乾淨的（永遠不刪）。沒寫完的殘檔超過一小時才清。
    /// </summary>
    public ConfigBackupRotation Rotate(int keepRecent, int keepDays, DateTime nowUtc)
    {
        var manifests = LoadManifests();
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var m in manifests.Take(Math.Max(1, keepRecent))) keep.Add(m.ZipName);

        var cutoffDay = nowUtc.ToLocalTime().Date.AddDays(-(Math.Max(1, keepDays) - 1));
        var seenDays = new HashSet<DateTime>();
        foreach (var m in manifests)
        {
            var day = m.CreatedUtc.ToLocalTime().Date;
            if (day < cutoffDay) continue;
            if (seenDays.Add(day)) keep.Add(m.ZipName);
        }

        var pinned = manifests.FirstOrDefault(m => m.IsClean)?.ZipName;
        if (pinned != null) keep.Add(pinned);

        var deleted = 0;
        foreach (var m in manifests)
        {
            if (keep.Contains(m.ZipName)) continue;
            TryDelete(System.IO.Path.Combine(BackupDir, m.ZipName));
            TryDelete(System.IO.Path.Combine(BackupDir, System.IO.Path.ChangeExtension(m.ZipName, ".json")));
            deleted++;
        }

        long totalBytes = 0;
        if (Directory.Exists(BackupDir))
        {
            // 沒有清單的 zip 不刪：清單可能是被非正常關機弄壞的，zip 本身仍可手動解開。
            foreach (var f in new DirectoryInfo(BackupDir).EnumerateFiles(Profile.ZipPrefix + "*"))
            {
                if (f.Name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                {
                    if (nowUtc - f.LastWriteTimeUtc > TimeSpan.FromHours(1)) TryDelete(f.FullName);
                    continue;
                }

                totalBytes += f.Length;
            }
        }

        return new ConfigBackupRotation(keep.Count, deleted, pinned, totalBytes);
    }

    /// <summary>
    /// 從指定備份還原一個檔。現有的檔先另存到 <see cref="SavedBeforeRestoreDir"/>。
    /// </summary>
    /// <returns>另存的路徑（原本沒有這個檔時為空字串）。失敗擲例外，訊息給人看。</returns>
    /// <remarks>🔴 呼叫端負責先確認所屬插件沒有載入；這裡無從得知。</remarks>
    public string RestoreFile(string zipName, string relPath, DateTime nowUtc)
    {
        if (!Profile.AllowRestoreIntoSource)
            throw new InvalidOperationException("這類備份不寫回原資料夾，請用「解開到資料夾」");
        if (!IsOwnZipName(zipName)) throw new InvalidOperationException("備份檔名不合法");

        var target = Path.GetFullPath(Path.Combine(SourceDir, relPath));
        if (!IsInside(target, SourceDir) || SameDir(target, SourceDir))
            throw new InvalidOperationException("還原路徑不在插件設定資料夾裡");

        byte[] data;
        using (var zip = ZipFile.OpenRead(Path.Combine(BackupDir, zipName)))
        {
            var entry = zip.GetEntry(relPath) ?? throw new FileNotFoundException("備份裡沒有這個檔", relPath);
            using var es = entry.Open();
            using var ms = new MemoryStream();
            es.CopyTo(ms);
            data = ms.ToArray();
            if (data.Length != entry.Length) throw new InvalidDataException("備份內容長度對不上");
        }

        if (IsProblem(Profile.Classify(relPath, data, 0)))
            throw new InvalidDataException("備份裡的這份也不完整，沒有還原");

        var saved = string.Empty;
        if (File.Exists(target))
        {
            var stamp = nowUtc.ToLocalTime().ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
            saved = Path.Combine(BackupDir, SavedBeforeRestoreDir, stamp, relPath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(saved)!);
            File.Copy(target, saved, overwrite: false);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var tmp = target + ".tcbak-restore.tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            fs.Write(data, 0, data.Length);
            fs.Flush(true);
        }

        File.Move(tmp, target, overwrite: true);
        return saved;
    }

    private bool IsOwnZipName(string zipName) =>
        !zipName.Contains('/') && !zipName.Contains('\\') && zipName.StartsWith(Profile.ZipPrefix, StringComparison.Ordinal) &&
        zipName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 把一份備份整份解開到 <see cref="BackupDir"/>/<see cref="ExtractedDir"/>/ 底下的新資料夾，回傳該資料夾。
    /// 先解到暫存資料夾、逐檔對清單的長度與雜湊，全部對上才改名成正式名稱。
    /// </summary>
    /// <remarks>🔴 只寫備份資料夾，永遠不碰來源資料夾。</remarks>
    public string ExtractBackup(string zipName, DateTime nowUtc)
    {
        if (!IsOwnZipName(zipName)) throw new InvalidOperationException("備份檔名不合法");

        var manifest = LoadManifests().FirstOrDefault(m => string.Equals(m.ZipName, zipName, StringComparison.Ordinal))
                       ?? throw new FileNotFoundException("找不到這份備份的清單", zipName);
        var hashes = manifest.Files.Where(f => f.Sha256 != null)
            .ToDictionary(f => f.Path, f => f.Sha256!, StringComparer.Ordinal);

        var stamp = nowUtc.ToLocalTime().ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture);
        var dest = Path.Combine(BackupDir, ExtractedDir, $"{Path.GetFileNameWithoutExtension(zipName)}_解開於{stamp}");
        var staging = dest + ".tmp";
        if (IsInside(dest, SourceDir)) throw new InvalidOperationException("解開位置落在原資料夾裡");

        try
        {
            Directory.CreateDirectory(staging);
            using (var zip = ZipFile.OpenRead(Path.Combine(BackupDir, zipName)))
            {
                foreach (var entry in zip.Entries)
                {
                    var target = Path.GetFullPath(Path.Combine(staging, entry.FullName.Replace('/', Path.DirectorySeparatorChar)));
                    if (!IsInside(target, staging) || SameDir(target, staging))
                        throw new InvalidDataException($"備份裡的路徑不合法：{entry.FullName}");

                    var data = ReadEntry(entry);
                    if (hashes.TryGetValue(entry.FullName, out var sha) && Convert.ToHexStringLower(SHA256.HashData(data)) != sha)
                        throw new InvalidDataException($"備份裡的 {entry.FullName} 和清單記的雜湊對不上");

                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.WriteAllBytes(target, data);
                    if (entry.LastWriteTime.Year >= 1980) File.SetLastWriteTime(target, entry.LastWriteTime.DateTime);
                }
            }

            Directory.Move(staging, dest);
            return dest;
        }
        catch
        {
            try
            {
                if (Directory.Exists(staging)) Directory.Delete(staging, true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }

            throw;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
