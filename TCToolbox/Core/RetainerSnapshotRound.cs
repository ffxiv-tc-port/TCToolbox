using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace TCToolbox.Core;

/// <summary>把同一輪（同一次待在傳喚鈴前）記下的僱員快照攢成一行 log。</summary>
/// <remarks>
/// 離開傳喚鈴就交出一行；一直不離開時，從第一筆起滿 <see cref="MaxMs"/> 也交一次。每位僱員只留最後一次的內容。
/// 純邏輯、非執行緒安全：只在框架執行緒用。
/// </remarks>
internal sealed class RetainerSnapshotRound
{
    internal const long MaxMs = 10 * 60_000;

    private readonly List<(ulong Id, string Text)> entries = [];
    private int records;
    private long firstMs;

    internal void Add(ulong retainerId, string text, long nowMs)
    {
        if (records++ == 0) firstMs = nowMs;
        var at = entries.FindIndex(e => e.Id == retainerId);
        if (at < 0) entries.Add((retainerId, text));
        else entries[at] = (retainerId, text);
    }

    /// <summary>每幀可呼叫：沒有東西要寫時不配置、直接回 false。</summary>
    internal bool TryFlush(bool atBell, long nowMs, out string line)
    {
        if (records == 0 || (atBell && nowMs - firstMs < MaxMs))
        {
            line = string.Empty;
            return false;
        }

        var sb = new StringBuilder(64 + (entries.Count * 48));
        sb.Append(CultureInfo.InvariantCulture, $"{entries.Count} 位、{records} 次，歷時 {Math.Max(0, nowMs - firstMs) / 1000} 秒：");
        for (var i = 0; i < entries.Count; i++)
        {
            if (i > 0) sb.Append('、');
            sb.Append(entries[i].Text);
        }

        line = sb.ToString();
        entries.Clear();
        records = 0;
        return true;
    }
}
