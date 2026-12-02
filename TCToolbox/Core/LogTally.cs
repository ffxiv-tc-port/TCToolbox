using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace TCToolbox.Core;

/// <summary>
/// 把逐事件的記錄行攢成定期一行彙總。視窗從第一筆事件開始算，滿 <see cref="WindowMs"/> 才由
/// <see cref="TryFlush"/> 交出一行並清空；沒有事件就不開視窗、什麼都不寫。
/// 非執行緒安全：同一個實例只在同一條執行緒（框架執行緒）上用。時間戳用 <see cref="Environment.TickCount64"/>。
/// </summary>
public sealed class LogTally(long windowMs)
{
    private readonly List<string> keys = [];
    private readonly List<int> counts = [];
    private long windowStartMs;
    private bool open;
    private string last = string.Empty;

    public long WindowMs => windowMs;

    /// <summary>目前視窗裡累計的事件數（所有分類合計）。</summary>
    public int Total { get; private set; }

    /// <summary>記一筆；<paramref name="lastDetail"/> 非 null 時取代「最後一筆」的說明。</summary>
    public void Add(string key, long nowMs, string? lastDetail = null)
    {
        if (!open)
        {
            open = true;
            windowStartMs = nowMs;
        }

        var i = keys.IndexOf(key);
        if (i < 0)
        {
            keys.Add(key);
            counts.Add(1);
        }
        else
        {
            counts[i]++;
        }

        Total++;
        if (lastDetail != null) last = lastDetail;
    }

    /// <summary>每幀可呼叫：視窗沒開或還沒滿時不配置、直接回 false。</summary>
    public bool TryFlush(long nowMs, out string line)
    {
        if (!open || nowMs - windowStartMs < windowMs)
        {
            line = string.Empty;
            return false;
        }

        line = FormatAt(nowMs, DateTime.Now);
        Reset();
        return true;
    }

    public void Reset()
    {
        keys.Clear();
        counts.Clear();
        open = false;
        Total = 0;
        last = string.Empty;
    }

    /// <summary>「12:58:24 起 5 分 3 秒：甲 12、乙 3；最後一筆：…」；起點換算自 <paramref name="nowLocal"/>。</summary>
    internal string FormatAt(long nowMs, DateTime nowLocal)
    {
        var elapsed = Math.Max(0, nowMs - windowStartMs);
        var start = nowLocal - TimeSpan.FromMilliseconds(elapsed);
        var sb = new StringBuilder(96);
        sb.Append(start.ToString("HH:mm:ss", CultureInfo.InvariantCulture))
          .Append(" 起 ").Append(elapsed / 60_000).Append(" 分 ").Append(elapsed / 1000 % 60).Append(" 秒：");

        for (var i = 0; i < keys.Count; i++)
        {
            if (i > 0) sb.Append('、');
            sb.Append(keys[i]).Append(' ').Append(counts[i]);
        }

        if (last.Length > 0) sb.Append("；最後一筆：").Append(last);
        return sb.ToString();
    }
}
