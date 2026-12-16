using System;
using System.IO;

namespace TCToolbox.Core;

/// <summary>遊戲目錄的 <c>ffxivgame.ver</c>。</summary>
internal static class GameVersionFile
{
    /// <summary>讀遊戲目錄的 <c>ffxivgame.ver</c>；讀不到回 null。</summary>
    /// <param name="logSource">讀檔擲例外時以此為前綴記一行 Information；<see langword="null"/>＝不記。</param>
    public static string? Read(string? logSource)
    {
        try
        {
            var dir = Path.GetDirectoryName(Environment.ProcessPath);
            if (string.IsNullOrEmpty(dir)) return null;

            var path = Path.Combine(dir, "ffxivgame.ver");
            if (!File.Exists(path)) return null;

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            var version = reader.ReadToEnd().Trim();
            return version.Length == 0 ? null : version;
        }
        catch (Exception ex)
        {
            if (logSource != null)
                Svc.Log.Information($"[{logSource}] 讀取 ffxivgame.ver 失敗：{ex.GetType().Name} {ex.Message}");
            return null;
        }
    }
}
