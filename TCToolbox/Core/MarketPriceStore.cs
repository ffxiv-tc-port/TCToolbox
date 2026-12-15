using System;
using System.IO;
using System.Text.Json;
using System.Threading;

namespace TCToolbox.Core;

/// <summary>查價快取與每小時額度的存檔：插件重載後接續，不用整包重查、額度也不歸零。</summary>
/// <remarks>
/// 只碰 <c>Svc.Log</c>，離線探針直接編本檔。存檔只在背景批次的執行緒呼叫（同時只有一條），不在主執行緒。
/// 先寫 <c>.tmp</c> 再改名蓋過去；讀到壞檔就當沒有。放在名字以 cache 結尾的資料夾：插件設定自動備份會排除它。
/// </remarks>
internal sealed class MarketPriceStore
{
    private const string LogPrefix = "[MarketPriceIpc]";
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    private readonly string path;
    private int saveFailLogged;

    public MarketPriceStore(string path) => this.path = path;

    /// <summary>讀回存檔；沒有檔或讀不懂回 (0, 0)。</summary>
    public (int Entries, int Requests) Load(MarketPriceBook book, long nowMs)
    {
        try
        {
            if (!File.Exists(path)) return (0, 0);
            var snapshot = JsonSerializer.Deserialize<MarketPriceSnapshot>(File.ReadAllBytes(path), Json);
            return snapshot == null ? (0, 0) : book.ImportSnapshot(snapshot, nowMs);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            Svc.Log.Information($"{LogPrefix} 讀不到上次留下的查價快取，從空的開始：{ex.GetType().Name} {ex.Message}");
            return (0, 0);
        }
    }

    public void Save(MarketPriceBook book, long nowMs)
    {
        var tmp = path + ".tmp";
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(book.ExportSnapshot(nowMs), Json);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            if (Interlocked.Exchange(ref saveFailLogged, 1) == 0)
                Svc.Log.Warning(ex, $"{LogPrefix} 查價快取存檔失敗（本次載入只記這一次）；重載後會重查、額度從頭算");
        }
    }
}
