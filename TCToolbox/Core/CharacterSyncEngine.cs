using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;

namespace TCToolbox.Core;

// 本檔假設與契約：
// - 純檔案邏輯，不碰任何 Dalamud 服務，任何執行緒都能呼叫（離線探針直接連結本檔測）。
// - 🔴 唯一會寫遊戲使用者資料夾的是 ApplyTargetFile（拒絕來源、Forbidden、白名單外；暫存檔＋改名取代，不碰 .old）。
// - 遊戲開這些檔只給 FILE_SHARE_READ：遊戲開著目標檔時改名會失敗（＝跳過），不會讀到半個檔。
// - 每個目標動手前先整份快照（ConfigBackupEngine，SHA-256＋讀回驗證），取代前再對一次快照當下的大小與修改時間。

/// <summary>可以同步的項目。數值寫進設定檔，不可改。</summary>
public enum CharacterSyncItem
{
    Hotbar = 0,
    Gearset = 1,
    Macro = 2,
    Keybind = 3,
    CharacterConfig = 4,
    HudLayout = 5,
    ControlKeyboard = 6,
    ControlGamepad = 7,
    LogFilter = 8,
    TriadDecks = 9,
}

/// <param name="BinaryType">檔頭第一個 u16 應有的值；<c>null</c>＝文字格式（COMMON／CONTROL）。</param>
public sealed record CharacterSyncItemInfo(
    CharacterSyncItem Item, string FileName, string Label, string ShortLabel, bool DefaultOn, ushort? BinaryType, string Tooltip);

/// <summary>一個不同步的檔與原因（設定頁照這份列出）。</summary>
public sealed record CharacterSyncExcludedFile(string FileName, string Reason);

/// <summary>寫入前對目標檔的預期：取代那一刻目標檔必須還是這個樣子（不存在／這個大小與修改時間）。</summary>
public readonly record struct TargetFileStamp(bool Exists, long Length, long WriteUtcTicks)
{
    public static readonly TargetFileStamp Missing = new(false, 0, 0);
}

public enum CharacterSyncWriteStatus
{
    /// <summary>沒寫：被禁令擋下（來源、登入中、白名單外…）。零值刻意是這個：沒設定就等於沒寫。</summary>
    Refused = 0,
    Written = 1,
    Deleted = 2,

    /// <summary>目標檔被開著（遊戲或別的程式），改名失敗。下次再試。</summary>
    Locked = 3,

    /// <summary>目標檔在快照之後又被寫過。下次再試。</summary>
    Changed = 4,

    Failed = 5,
}

public sealed record CharacterSyncWrite(CharacterSyncWriteStatus Status, string Detail);

public enum CharacterSyncOutcomeKind
{
    /// <summary>不知道（沒跑到）。零值刻意是這個。</summary>
    Unknown = 0,
    Synced = 1,
    Same = 2,

    /// <summary>這次沒做到，原因會自己消失（被鎖、剛寫入…），下次再試。</summary>
    Retry = 3,

    /// <summary>這次沒做，要等狀況改變（來源檔壞了、版本較舊…）。</summary>
    Blocked = 4,
}

/// <param name="DeliveredSha">目標這個檔現在和來源的哪份內容一致（成功或本來就一樣時才有）。</param>
public sealed record CharacterSyncOutcome(CharacterSyncItem Item, CharacterSyncOutcomeKind Kind, string Detail, string? DeliveredSha);

public sealed record CharacterSyncTargetResult(ulong Cid, IReadOnlyList<CharacterSyncOutcome> Items, string? TargetProblem)
{
    public bool HasRetry => TargetProblem != null || Items.Any(i => i.Kind == CharacterSyncOutcomeKind.Retry);
}

/// <summary>讀好、驗過的來源檔。</summary>
public sealed record CharacterSyncSource(CharacterSyncItem Item, byte[]? Data, string? Sha, string? Failure, bool Retryable);

/// <summary>試算：這個目標有哪些檔和來源不同（第一次覆蓋前給使用者確認用）。</summary>
public sealed record CharacterSyncPlan(ulong Cid, IReadOnlyList<CharacterSyncItem> WillOverwrite, IReadOnlyList<CharacterSyncOutcome> NotPossible, string? TargetProblem);

public enum CharacterSyncRestoreKind
{
    /// <summary>最近一次同步前的快照。</summary>
    BeforeLastSync = 0,

    /// <summary>第一次加入同步前的整份快照。</summary>
    BeforeFirstSync = 1,
}

/// <summary>一次同步／還原工作的環境。整份在呼叫端建好後唯讀。</summary>
public sealed class CharacterSyncContext
{
    public required string UserDir { get; init; }
    public required ulong SourceCid { get; init; }

    /// <summary>🔴 絕不寫的角色：目前登入中的角色，以及還沒登入別的角色前、剛登出的那個。</summary>
    public required IReadOnlySet<ulong> Forbidden { get; init; }

    public required string BackupRoot { get; init; }
    public int KeepSnapshots { get; init; } = 5;

    /// <summary>來源檔最後修改後至少要過多久才讀（避開遊戲正在寫）。</summary>
    public TimeSpan SourceQuiet { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>目標資料夾任何檔在這段時間內被寫過就整個跳過（可能正在別的遊戲視窗登入）。</summary>
    public TimeSpan TargetQuiet { get; init; } = TimeSpan.FromSeconds(30);

    public CancellationToken Token { get; init; }
    public Func<DateTime> UtcNow { get; init; } = () => DateTime.UtcNow;

    /// <summary>測試用：暫存檔寫好、改名之前呼叫（參數是目標檔完整路徑）。</summary>
    internal Action<string>? BeforeReplaceForTest { get; init; }
}

public static class CharacterSyncEngine
{
    public const string CharacterDirPrefix = "FFXIV_CHR";
    public const string TempSuffix = ".tcsync.tmp";
    public const string SnapshotTrigger = "presync";
    public const string RestoreSnapshotTrigger = "prerestore";
    public const string InitialTrigger = "initial";
    private const int BinaryHeaderBytes = 0x10;
    private const int BinaryOverheadBytes = 0x20;
    private const int HeadProbeBytes = 4096;

    public static readonly CharacterSyncItemInfo[] Items =
    [
        new(CharacterSyncItem.Hotbar, "HOTBAR.DAT", "快速鍵（快捷列）", "快速鍵", true, 0x02,
            "各職業的快速鍵與十字快速鍵內容和設定。\n" +
            "快速鍵上的巨集格只記「個人巨集第幾個」，建議和「個人巨集」一起同步；套裝格只記套裝編號，建議和「套裝」一起同步。\n" +
            "分身還沒學會的技能會顯示成不能用。"),
        new(CharacterSyncItem.Gearset, "GEARSET.DAT", "套裝列表", "套裝", true, 0x05,
            "套裝記的是裝備的物品編號、連結的投影台編號與肖像編號。\n" +
            "分身沒有的裝備會在套裝裡標成缺少，換裝時那幾格不會換；投影台與肖像是各角色自己的，連到的那一格可能是別的內容或空的。\n" +
            "分身原本的套裝會被整份取代（還原按鈕可以拿回來）。"),
        new(CharacterSyncItem.Macro, "MACRO.DAT", "個人巨集", "巨集", false, 0x01,
            "角色專用巨集。共用巨集本來就是全角色共用，不需要同步。"),
        new(CharacterSyncItem.Keybind, "KEYBIND.DAT", "鍵位設定", "鍵位", false, 0x03,
            "鍵盤的鍵位設定。"),
        new(CharacterSyncItem.CharacterConfig, "COMMON.DAT", "角色設定", "角色設定", true, null,
            "「角色設定」視窗裡的項目（顯示、名牌、對話視窗等）。"),
        new(CharacterSyncItem.HudLayout, "ADDON.DAT", "介面佈局", "介面佈局", false, 0x00,
            "HUD 介面佈局（各介面的位置、大小、儲存的介面編號）。"),
        new(CharacterSyncItem.ControlKeyboard, "CONTROL0.DAT", "操作設定（鍵盤滑鼠）", "鍵鼠", false, null,
            "「角色設定」裡鍵盤滑鼠模式的操作設定。"),
        new(CharacterSyncItem.ControlGamepad, "CONTROL1.DAT", "操作設定（控制器）", "控制器", false, null,
            "「角色設定」裡控制器模式的操作設定。"),
        new(CharacterSyncItem.LogFilter, "LOGFLTR.DAT", "訊息過濾", "訊息過濾", false, 0x04,
            "對話視窗各分頁的訊息過濾設定。"),
        new(CharacterSyncItem.TriadDecks, "GS.DAT", "九宮幻卡卡組", "幻卡", false, 0x0A,
            "九宮幻卡的卡組。分身沒有的卡片在卡組裡不能用。"),
    ];

    /// <summary>角色資料夾裡刻意不同步的檔。</summary>
    public static readonly CharacterSyncExcludedFile[] ExcludedFiles =
    [
        new("ITEMODR.DAT", "背包、兵裝庫等的物品排列（各角色的物品不同）"),
        new("ITEMFDR.DAT", "物品搜尋用的資料，檔案裡寫著角色 ID"),
        new("UISAVE.DAT", "各種介面的保存資料，檔案裡寫著角色 ID，還有好友等其他角色的 ID"),
        new("ACQ.DAT", "最近交流過的玩家（悄悄話、組隊對象）"),
    ];

    public static CharacterSyncItemInfo Info(CharacterSyncItem item) =>
        Array.Find(Items, i => i.Item == item) ?? throw new ArgumentOutOfRangeException(nameof(item));

    public static bool IsKnownItem(CharacterSyncItem item) => Array.Exists(Items, i => i.Item == item);

    /// <summary>可寫的檔名白名單（大小寫照遊戲寫的樣子，比對忽略大小寫）。</summary>
    public static bool IsSyncableFile(string fileName) =>
        Array.Exists(Items, i => i.FileName.Equals(fileName, StringComparison.OrdinalIgnoreCase));

    public static string CharacterDirName(ulong cid) => CharacterDirPrefix + cid.ToString("X16");

    /// <summary>只認遊戲自己建的資料夾名（<c>FFXIV_CHR</c>＋16 個大寫十六進位）；手動複製出來的「- 複製」之類一律不算。</summary>
    public static bool TryParseCharacterDir(string name, out ulong cid)
    {
        cid = 0;
        if (name.Length != CharacterDirPrefix.Length + 16 || !name.StartsWith(CharacterDirPrefix, StringComparison.Ordinal))
            return false;
        foreach (var c in name.AsSpan(CharacterDirPrefix.Length))
        {
            if (c is not ((>= '0' and <= '9') or (>= 'A' and <= 'F'))) return false;
        }

        cid = Convert.ToUInt64(name[CharacterDirPrefix.Length..], 16);
        return cid != 0;
    }

    /// <summary>使用者資料夾裡的角色（資料夾修改時間＝最後一次有檔被建立或改名）。</summary>
    public static List<(ulong Cid, DateTime DirWriteUtc)> ListCharacters(string userDir)
    {
        var result = new List<(ulong, DateTime)>();
        foreach (var d in new DirectoryInfo(userDir).EnumerateDirectories())
        {
            if ((d.Attributes & FileAttributes.ReparsePoint) != 0) continue;
            if (TryParseCharacterDir(d.Name, out var cid)) result.Add((cid, d.LastWriteTimeUtc));
        }

        return result;
    }

    /// <summary>
    /// 內容像不像遊戲寫完整的檔；回傳不像的原因（<c>null</c>＝可以用）。
    /// 二進位檔：檔頭 u16 類型對得上、u32 資料長度＋0x20＝檔長、最後 16 bytes 是 0；文字檔：以 CRLF＋NUL 結尾、中間沒有 NUL。
    /// </summary>
    public static string? ValidateContent(CharacterSyncItemInfo info, ReadOnlySpan<byte> data)
    {
        if (data.Length == 0) return "空檔";
        if (data[..Math.Min(HeadProbeBytes, data.Length)].IndexOfAnyExcept((byte)0) < 0) return "開頭全是 NUL";

        if (info.BinaryType is not { } type)
        {
            return data.Length >= 3 && data[^3] == '\r' && data[^2] == '\n' && data[^1] == 0 && data.IndexOf((byte)0) == data.Length - 1
                ? null
                : "文字設定檔不完整（結尾不對或中間有 NUL）";
        }

        if (data.Length < BinaryOverheadBytes) return "比檔頭還短";
        if (BitConverter.ToUInt16(data[..2]) != type) return "檔頭的類型不是這個檔";
        if ((long)BitConverter.ToUInt32(data.Slice(4, 4)) + BinaryOverheadBytes != data.Length) return "檔頭記的長度和檔案大小對不上（可能沒寫完）";
        if (data[^16..].IndexOfAnyExcept((byte)0) >= 0) return "檔尾不是遊戲寫的樣子";
        return null;
    }

    /// <summary>二進位檔的格式版本（檔頭第二個 u16）；文字檔或太短回 <c>null</c>。</summary>
    public static ushort? FormatVersion(CharacterSyncItemInfo info, ReadOnlySpan<byte> data) =>
        info.BinaryType != null && data.Length >= BinaryHeaderBytes ? BitConverter.ToUInt16(data.Slice(2, 2)) : null;

    public static string Sha(ReadOnlySpan<byte> data) => Convert.ToHexStringLower(SHA256.HashData(data));

    private static string CharacterDir(CharacterSyncContext ctx, ulong cid) =>
        Path.GetFullPath(Path.Combine(ctx.UserDir, CharacterDirName(cid)));

    private static bool SameDir(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);

    /// <summary>讀來源角色的這些項目（每個項目一次，給所有目標共用）。</summary>
    public static Dictionary<CharacterSyncItem, CharacterSyncSource> ReadSources(CharacterSyncContext ctx, IEnumerable<CharacterSyncItem> items)
    {
        var result = new Dictionary<CharacterSyncItem, CharacterSyncSource>();
        var dir = CharacterDir(ctx, ctx.SourceCid);
        foreach (var item in items.Distinct())
        {
            if (!IsKnownItem(item)) continue;
            var info = Info(item);
            var path = Path.Combine(dir, info.FileName);
            var fi = new FileInfo(path);
            if (!fi.Exists)
            {
                result[item] = new(item, null, null, "來源角色沒有這個檔", false);
                continue;
            }

            if (ctx.UtcNow() - fi.LastWriteTimeUtc < ctx.SourceQuiet)
            {
                result[item] = new(item, null, null, "來源檔剛被寫入，等它寫完再同步", true);
                continue;
            }

            var read = ConfigBackupEngine.ReadStable(path);
            if (read.Data == null)
            {
                result[item] = new(item, null, null, $"讀不到來源檔：{read.Failure}", true);
                continue;
            }

            if (ValidateContent(info, read.Data) is { } bad)
            {
                result[item] = new(item, null, null, $"來源檔不完整：{bad}", false);
                continue;
            }

            result[item] = new(item, read.Data, Sha(read.Data), null, false);
        }

        return result;
    }

    /// <summary>目標資料夾能不能動；回傳不能的原因（<c>null</c>＝可以）。</summary>
    private static string? TargetBlocker(CharacterSyncContext ctx, ulong cid, bool checkQuiet)
    {
        if (cid == 0) return "角色 ID 是 0";
        if (cid == ctx.SourceCid) return "這是來源角色";
        if (ctx.Forbidden.Contains(cid)) return "這個角色正在登入中（或剛登出、還沒登入別的角色）";
        var dir = CharacterDir(ctx, cid);
        if (!Directory.Exists(dir)) return "找不到這個角色的資料夾";
        if (!checkQuiet) return null;

        var cutoff = ctx.UtcNow() - ctx.TargetQuiet;
        foreach (var f in new DirectoryInfo(dir).EnumerateFiles())
        {
            if (f.Name.EndsWith(TempSuffix, StringComparison.OrdinalIgnoreCase)) continue;
            if (f.LastWriteTimeUtc > cutoff) return "這個角色的設定檔剛被寫過（可能正在別的遊戲視窗登入），等一下再試";
        }

        return null;
    }

    /// <summary>
    /// 🔴 唯一寫遊戲使用者資料夾的地方。把目標角色的一個檔整個換成 <paramref name="data"/>（<c>null</c>＝刪掉，只給回復用）。
    /// </summary>
    /// <param name="expected">取代那一刻目標檔必須還是這個樣子，不是就不寫（<see cref="CharacterSyncWriteStatus.Changed"/>）。</param>
    public static CharacterSyncWrite ApplyTargetFile(
        CharacterSyncContext ctx, ulong targetCid, string fileName, byte[]? data, TargetFileStamp expected)
    {
        if (targetCid == ctx.SourceCid) return Refuse("不寫來源角色");
        if (targetCid == 0 || ctx.Forbidden.Contains(targetCid)) return Refuse("不寫登入中（或剛登出）的角色");
        if (fileName.IndexOfAny(['/', '\\', ':']) >= 0 || !IsSyncableFile(fileName)) return Refuse("不在可同步的檔案清單裡");
        var info = Array.Find(Items, i => i.FileName.Equals(fileName, StringComparison.OrdinalIgnoreCase))!;
        if (data != null && ValidateContent(info, data) is { } bad) return Refuse($"要寫的內容不完整：{bad}");

        var userDir = Path.GetFullPath(ctx.UserDir);
        var dir = CharacterDir(ctx, targetCid);
        if (SameDir(dir, CharacterDir(ctx, ctx.SourceCid))) return Refuse("不寫來源角色");
        if (!SameDir(Path.GetDirectoryName(dir)!, userDir)) return Refuse("目標不在遊戲設定資料夾裡");
        if (!Directory.Exists(dir)) return Refuse("找不到這個角色的資料夾");

        var target = Path.Combine(dir, info.FileName);
        var tmp = target + TempSuffix;
        if (ctx.Token.IsCancellationRequested) return Refuse("已中止");
        if (!Matches(target, expected)) return new(CharacterSyncWriteStatus.Changed, "目標檔在備份之後又被改過");

        try
        {
            if (data == null)
            {
                File.Delete(target);
                return new(CharacterSyncWriteStatus.Deleted, "已刪除");
            }

            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            {
                fs.Write(data, 0, data.Length);
                fs.Flush(true);
                fs.Position = 0;
                var back = new byte[data.Length];
                fs.ReadExactly(back);
                if (!back.AsSpan().SequenceEqual(data)) throw new InvalidDataException("暫存檔讀回和要寫的內容不同");
            }

            ctx.BeforeReplaceForTest?.Invoke(target);
            // 改名前最後再判一次：卸載、登出或目標被改，都在這裡停下。
            if (ctx.Token.IsCancellationRequested)
            {
                TryDelete(tmp);
                return Refuse("已中止");
            }

            if (!Matches(target, expected))
            {
                TryDelete(tmp);
                return new(CharacterSyncWriteStatus.Changed, "目標檔在備份之後又被改過");
            }

            File.Move(tmp, target, overwrite: true);
            return new(CharacterSyncWriteStatus.Written, "已寫入");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDelete(tmp);
            return ex is UnauthorizedAccessException || IsSharingViolation(ex)
                ? new(CharacterSyncWriteStatus.Locked, "目標檔被開著（可能遊戲正在讀寫），這次跳過")
                : new(CharacterSyncWriteStatus.Failed, $"{ex.GetType().Name}：{ex.Message}");
        }
        catch (InvalidDataException ex)
        {
            TryDelete(tmp);
            return new(CharacterSyncWriteStatus.Failed, ex.Message);
        }

        static CharacterSyncWrite Refuse(string why) => new(CharacterSyncWriteStatus.Refused, why);
    }

    private static bool IsSharingViolation(Exception ex) => (ex.HResult & 0xFFFF) is 32 or 33;

    private static bool Matches(string path, TargetFileStamp expected)
    {
        var fi = new FileInfo(path);
        if (!fi.Exists) return !expected.Exists;
        return expected.Exists && fi.Length == expected.Length && fi.LastWriteTimeUtc.Ticks == expected.WriteUtcTicks;
    }

    public static TargetFileStamp StampOf(string path)
    {
        var fi = new FileInfo(path);
        return fi.Exists ? new TargetFileStamp(true, fi.Length, fi.LastWriteTimeUtc.Ticks) : TargetFileStamp.Missing;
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

    private static string BackupDirFor(CharacterSyncContext ctx, ulong cid, bool initial) =>
        Path.Combine(ctx.BackupRoot, CharacterDirName(cid), initial ? "initial" : "snapshots");

    private static ConfigBackupEngine SnapshotEngine(CharacterSyncContext ctx, ulong cid, bool initial) =>
        new(CharacterDir(ctx, cid), BackupDirFor(ctx, cid, initial), ConfigBackupProfile.GameUserData);

    private static readonly IReadOnlyDictionary<string, ConfigBackupAck> NoAcks = new Dictionary<string, ConfigBackupAck>();

    /// <summary>這個目標有沒有「加入同步前」的整份快照。</summary>
    public static bool HasInitialSnapshot(CharacterSyncContext ctx, ulong cid) =>
        SnapshotEngine(ctx, cid, true).LoadManifests().Count > 0;

    /// <summary>整份快照目標角色資料夾；有檔沒收進去（被鎖、正在寫）就回傳原因，這次不動這個目標。</summary>
    private static (ConfigBackupManifest? Manifest, string? Problem) Snapshot(CharacterSyncContext ctx, ulong cid, bool initial, string trigger)
    {
        var eng = SnapshotEngine(ctx, cid, initial);
        var r = eng.Scan(true, trigger, NoAcks, ctx.UtcNow(), ctx.Token);
        if (!r.WroteBackup) return (null, "備份沒有寫成");
        if (r.Manifest.Skipped.Count > 0)
            return (null, $"備份時有 {r.Manifest.Skipped.Count} 個檔沒收進去（{r.Manifest.Skipped[0].Path}：{r.Manifest.Skipped[0].Reason}）");
        if (!initial) eng.Rotate(Math.Max(1, ctx.KeepSnapshots), 1, ctx.UtcNow());
        return (r.Manifest, null);
    }

    private sealed record PendingWrite(CharacterSyncItem Item, byte[] Data, string Sha, byte[]? Original, TargetFileStamp Stamp);

    /// <summary>試算一個目標：哪些檔會被覆蓋、哪些做不到（不寫任何東西）。</summary>
    public static CharacterSyncPlan PlanTarget(
        CharacterSyncContext ctx, ulong cid, IReadOnlyCollection<CharacterSyncItem> items, IReadOnlyDictionary<CharacterSyncItem, CharacterSyncSource> sources)
    {
        if (TargetBlocker(ctx, cid, checkQuiet: false) is { } blocker) return new(cid, [], [], blocker);
        var (writes, outcomes) = Diff(ctx, cid, items, sources);
        return new(cid, writes.Select(w => w.Item).ToList(), outcomes.Where(o => o.Kind is CharacterSyncOutcomeKind.Retry or CharacterSyncOutcomeKind.Blocked).ToList(), null);
    }

    private static (List<PendingWrite> Writes, List<CharacterSyncOutcome> Outcomes) Diff(
        CharacterSyncContext ctx, ulong cid, IReadOnlyCollection<CharacterSyncItem> items, IReadOnlyDictionary<CharacterSyncItem, CharacterSyncSource> sources)
    {
        var writes = new List<PendingWrite>();
        var outcomes = new List<CharacterSyncOutcome>();
        var dir = CharacterDir(ctx, cid);
        foreach (var item in items.Distinct())
        {
            if (!IsKnownItem(item)) continue;
            var info = Info(item);
            if (!sources.TryGetValue(item, out var src) || src.Data == null)
            {
                outcomes.Add(new(item, src?.Retryable == true ? CharacterSyncOutcomeKind.Retry : CharacterSyncOutcomeKind.Blocked,
                    src?.Failure ?? "沒有讀來源檔", null));
                continue;
            }

            var path = Path.Combine(dir, info.FileName);
            var stamp = StampOf(path);
            byte[]? current = null;
            if (stamp.Exists)
            {
                var read = ConfigBackupEngine.ReadStable(path);
                if (read.Data == null)
                {
                    outcomes.Add(new(item, CharacterSyncOutcomeKind.Retry, $"讀不到目標檔：{read.Failure}", null));
                    continue;
                }

                current = read.Data;
                stamp = new TargetFileStamp(true, read.Length, read.WriteUtc.Ticks);
                if (current.AsSpan().SequenceEqual(src.Data))
                {
                    outcomes.Add(new(item, CharacterSyncOutcomeKind.Same, "本來就一樣", src.Sha));
                    continue;
                }

                if (ValidateContent(info, current) == null &&
                    FormatVersion(info, current) is { } tv && FormatVersion(info, src.Data) is { } sv && tv > sv)
                {
                    outcomes.Add(new(item, CharacterSyncOutcomeKind.Blocked,
                        "來源檔的格式版本比這個角色的舊（來源角色改版後還沒登入過），等來源角色登入一次再同步", null));
                    continue;
                }
            }

            writes.Add(new(item, src.Data, src.Sha!, current, stamp));
        }

        return (writes, outcomes);
    }

    /// <summary>
    /// 同步一個目標：先整份快照，再逐檔取代；中途有檔寫不進去，就把這次已寫的檔換回原樣（不留半套）。
    /// </summary>
    public static CharacterSyncTargetResult SyncTarget(
        CharacterSyncContext ctx, ulong cid, IReadOnlyCollection<CharacterSyncItem> items, IReadOnlyDictionary<CharacterSyncItem, CharacterSyncSource> sources)
    {
        if (TargetBlocker(ctx, cid, checkQuiet: true) is { } blocker) return new(cid, [], blocker);

        if (!HasInitialSnapshot(ctx, cid))
        {
            var (_, initialProblem) = Snapshot(ctx, cid, initial: true, InitialTrigger);
            if (initialProblem != null) return new(cid, [], $"加入同步前的整份備份沒做成：{initialProblem}");
        }

        var (writes, outcomes) = Diff(ctx, cid, items, sources);
        if (writes.Count == 0) return new(cid, outcomes, null);

        var (manifest, snapProblem) = Snapshot(ctx, cid, initial: false, SnapshotTrigger);
        if (manifest == null) return new(cid, outcomes, $"同步前的備份沒做成：{snapProblem}");

        // 快照裡的大小與修改時間要和比對時讀到的一致，否則備份到的不是要被蓋掉的那一份。
        foreach (var w in writes)
        {
            if (!w.Stamp.Exists) continue;
            var entry = manifest.Files.FirstOrDefault(f => f.Path.Equals(Info(w.Item).FileName, StringComparison.OrdinalIgnoreCase));
            if (entry == null || entry.Size != w.Stamp.Length || entry.WriteUtcTicks != w.Stamp.WriteUtcTicks ||
                (entry.Sha256 == null && !ConfigBackupEngine.IsProblem(entry.Status)))
                return new(cid, outcomes, "目標檔在備份的同時被改了，這次不同步這個角色");
        }

        var done = new List<(PendingWrite W, TargetFileStamp After)>();
        foreach (var w in writes)
        {
            var r = ApplyTargetFile(ctx, cid, Info(w.Item).FileName, w.Data, w.Stamp);
            if (r.Status == CharacterSyncWriteStatus.Written)
            {
                done.Add((w, StampOf(Path.Combine(CharacterDir(ctx, cid), Info(w.Item).FileName))));
                continue;
            }

            var rollback = RollBack(ctx, cid, done);
            var why = $"{Info(w.Item).Label}：{r.Detail}";
            var kind = r.Status is CharacterSyncWriteStatus.Locked or CharacterSyncWriteStatus.Changed || ctx.Token.IsCancellationRequested
                ? CharacterSyncOutcomeKind.Retry
                : CharacterSyncOutcomeKind.Blocked;
            outcomes.AddRange(writes.Select(x => new CharacterSyncOutcome(x.Item, kind,
                ReferenceEquals(x, w) ? r.Detail : $"同一批的{why}，這次整批不同步", null)));
            return new(cid, outcomes, rollback);
        }

        outcomes.AddRange(writes.Select(w => new CharacterSyncOutcome(w.Item, CharacterSyncOutcomeKind.Synced, "已同步", w.Sha)));
        return new(cid, outcomes, null);
    }

    /// <summary>把這次已寫的檔換回寫之前的內容；回傳換不回去的說明（<c>null</c>＝全部換回）。</summary>
    private static string? RollBack(CharacterSyncContext ctx, ulong cid, List<(PendingWrite W, TargetFileStamp After)> done)
    {
        var failed = new List<string>();
        var undo = new CharacterSyncContext
        {
            UserDir = ctx.UserDir, SourceCid = ctx.SourceCid, Forbidden = ctx.Forbidden, BackupRoot = ctx.BackupRoot,
            KeepSnapshots = ctx.KeepSnapshots, UtcNow = ctx.UtcNow,
        };
        foreach (var (w, after) in done)
        {
            var r = ApplyTargetFile(undo, cid, Info(w.Item).FileName, w.Original, after);
            if (r.Status is not (CharacterSyncWriteStatus.Written or CharacterSyncWriteStatus.Deleted))
                failed.Add($"{Info(w.Item).Label}（{r.Detail}）");
        }

        return failed.Count == 0
            ? null
            : $"中途失敗，而且 {string.Join("、", failed)} 沒能換回原樣，請按「還原」拿回同步前的版本";
    }

    /// <summary>從快照還原一個目標的可同步檔（不在快照裡的檔不動）。還原前也先快照一次，還原本身可以再還原。</summary>
    public static CharacterSyncTargetResult RestoreTarget(CharacterSyncContext ctx, ulong cid, CharacterSyncRestoreKind kind)
    {
        if (TargetBlocker(ctx, cid, checkQuiet: false) is { } blocker) return new(cid, [], blocker);

        var initial = kind == CharacterSyncRestoreKind.BeforeFirstSync;
        var eng = SnapshotEngine(ctx, cid, initial);
        var manifest = eng.LoadManifests()
            .FirstOrDefault(m => initial || m.Trigger == SnapshotTrigger);
        if (manifest == null) return new(cid, [], initial ? "沒有加入同步前的備份" : "沒有同步前的備份");

        var restoreSources = new Dictionary<CharacterSyncItem, CharacterSyncSource>();
        foreach (var info in Items)
        {
            var entry = manifest.Files.FirstOrDefault(f => f.Path.Equals(info.FileName, StringComparison.OrdinalIgnoreCase) && f.Sha256 != null);
            if (entry == null) continue;
            try
            {
                var data = eng.ReadBackupEntry(manifest.ZipName, entry.Path);
                var bad = ValidateContent(info, data);
                restoreSources[info.Item] = bad == null
                    ? new(info.Item, data, Sha(data), null, false)
                    : new(info.Item, null, null, $"備份裡的這份也不完整：{bad}", false);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                restoreSources[info.Item] = new(info.Item, null, null, $"讀不出備份：{ex.Message}", false);
            }
        }

        var items = restoreSources.Keys.ToList();
        var (writes, outcomes) = Diff(ctx, cid, items, restoreSources);
        if (writes.Count == 0) return new(cid, outcomes, null);

        var (_, snapProblem) = Snapshot(ctx, cid, initial: false, RestoreSnapshotTrigger);
        if (snapProblem != null) return new(cid, outcomes, $"還原前的備份沒做成：{snapProblem}");

        var done = new List<(PendingWrite W, TargetFileStamp After)>();
        foreach (var w in writes)
        {
            var r = ApplyTargetFile(ctx, cid, Info(w.Item).FileName, w.Data, w.Stamp);
            if (r.Status == CharacterSyncWriteStatus.Written)
            {
                done.Add((w, StampOf(Path.Combine(CharacterDir(ctx, cid), Info(w.Item).FileName))));
                continue;
            }

            var rollback = RollBack(ctx, cid, done);
            outcomes.AddRange(writes.Select(x => new CharacterSyncOutcome(x.Item, CharacterSyncOutcomeKind.Retry,
                ReferenceEquals(x, w) ? r.Detail : "同一批有檔還原失敗，這次整批不還原", null)));
            return new(cid, outcomes, rollback ?? $"{Info(w.Item).Label}：{r.Detail}");
        }

        outcomes.AddRange(writes.Select(w => new CharacterSyncOutcome(w.Item, CharacterSyncOutcomeKind.Synced, "已還原", null)));
        return new(cid, outcomes, null);
    }

    /// <summary>
    /// 目標角色登入時：哪些項目這次用的是舊設定（來源在上次送達之後變了，或上次沒送到）。
    /// </summary>
    /// <param name="delivered">每個項目上次送達的來源內容雜湊。</param>
    public static List<(CharacterSyncItem Item, string Reason)> MissedItems(
        IReadOnlyCollection<CharacterSyncItem> items, IReadOnlyDictionary<CharacterSyncItem, string> delivered,
        IReadOnlyDictionary<CharacterSyncItem, CharacterSyncSource> sources)
    {
        var result = new List<(CharacterSyncItem, string)>();
        foreach (var item in items.Distinct())
        {
            if (!IsKnownItem(item) || !sources.TryGetValue(item, out var src) || src.Sha == null) continue;
            if (!delivered.TryGetValue(item, out var sha)) result.Add((item, "還沒同步過"));
            else if (sha != src.Sha) result.Add((item, "來源角色在上次同步後改過"));
        }

        return result;
    }
}
