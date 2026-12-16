using System;
using System.Collections.Generic;

namespace TCToolbox.Core;

/// <summary>區域（TerritoryType）名稱查表。</summary>
internal static class TerritoryNames
{
    /// <summary>區域名稱；查不到回空字串（<b>不回一個看起來正常的假名字</b>）。</summary>
    /// <param name="cache">呼叫端自己的快取（每個模組一份：查表失敗時各自記一次 log）。</param>
    /// <param name="logSource">log 前綴的來源名。</param>
    public static string GetCached(Dictionary<uint, string> cache, uint territoryId, string logSource)
    {
        if (territoryId == 0) return string.Empty;
        if (cache.TryGetValue(territoryId, out var cached)) return cached;

        var name = string.Empty;
        try
        {
            name = Svc.Data.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>()
                      .GetRowOrDefault(territoryId)?.PlaceName.ValueNullable?.Name.ExtractText()
                   ?? string.Empty;
        }
        catch (Exception ex)
        {
            // 🔴 這支在 ImGui 的 Draw 路徑上，擲例外的代價是整個模組的設定區被錯誤面板取代。
            Svc.Log.Warning(ex, $"[{logSource}] 查 territory {territoryId} 的名稱失敗");
        }

        cache[territoryId] = name;
        return name;
    }
}
