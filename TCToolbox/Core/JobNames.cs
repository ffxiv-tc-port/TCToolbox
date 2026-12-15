using System.Collections.Concurrent;
using Lumina.Excel.Sheets;

namespace TCToolbox.Core;

/// <summary>職業顯示名查表（台服 ClassJob 表自帶繁中，不自建對照表）。快取只存字串，任何執行緒都可呼叫。</summary>
public static class JobNames
{
    private static readonly ConcurrentDictionary<int, JobNameText> Cache = new();

    public static JobNameText Get(int id) => Cache.GetOrAdd(id, Lookup);

    private static JobNameText Lookup(int id)
    {
        var row = id >= 0 ? Svc.Data.GetExcelSheet<ClassJob>().GetRowOrDefault((uint)id) : null;
        return row is { } r
            ? JobNameText.Compose(id, r.Name.ExtractText(), r.NameFemale.ExtractText(), r.Abbreviation.ExtractText())
            : JobNameText.Compose(id, string.Empty, string.Empty, string.Empty);
    }
}
