using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;

namespace TCToolbox.Core;

/// <summary>快照存檔：每個角色一個檔，放在名字以 cache 結尾的資料夾（插件設定自動備份會排除它）。</summary>
/// <remarks>
/// 契約：<see cref="Serialize"/> 在主執行緒呼叫（拍下當下的內容），<see cref="Write"/> 在背景執行緒呼叫，同時只有一個寫入。
/// 先寫 <c>.tmp</c> 再改名蓋過去；讀不到或讀不懂＝當作沒讀過，只記一次 Information。
/// </remarks>
internal static class RetainerGearSnapshotStore
{
    private const string LogPrefix = "[僱員換裝]";
    private const int Version = 1;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };
    private static int writeFailLogged;

    private sealed class FileBody
    {
        public int Version { get; set; }
        public List<RetainerGearSnapshot> Retainers { get; set; } = [];
    }

    public static string PathFor(string directory, ulong contentId) =>
        System.IO.Path.Combine(directory, "RetainerGearCache", $"{contentId}.json");

    public static Dictionary<ulong, RetainerGearSnapshot> Load(string path)
    {
        var result = new Dictionary<ulong, RetainerGearSnapshot>();
        try
        {
            if (!File.Exists(path)) return result;
            var body = JsonSerializer.Deserialize<FileBody>(File.ReadAllBytes(path), Json);
            if (body is not { Version: Version }) throw new JsonException($"版本 {body?.Version.ToString() ?? "null"}");
            foreach (var s in body.Retainers)
                if (s is { RetainerId: not 0 }) result[s.RetainerId] = s;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            Svc.Log.Information($"{LogPrefix} 讀不到上次記下的僱員快照，全部當作沒讀過：{ex.GetType().Name} {ex.Message}");
            result.Clear();
        }

        return result;
    }

    public static byte[] Serialize(IEnumerable<RetainerGearSnapshot> snapshots) =>
        JsonSerializer.SerializeToUtf8Bytes(new FileBody { Version = Version, Retainers = [.. snapshots] }, Json);

    public static void Write(string path, byte[] bytes)
    {
        var tmp = path + ".tmp";
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            if (Interlocked.Exchange(ref writeFailLogged, 1) == 0)
                Svc.Log.Warning(ex, $"{LogPrefix} 僱員快照存檔失敗（本次載入只記這一次）；重開遊戲後要重新選過僱員");
        }
    }
}
