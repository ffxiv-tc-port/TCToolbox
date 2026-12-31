using System;
using System.Collections.Generic;

namespace TCToolbox.Core;

// 本檔假設與契約：
// - 純函式，不碰 Dalamud、不碰原生記憶體（離線探針直接編這一份）。
// - 同一人＝結算名單的名字＋原始伺服器（紀錄沒存其他玩家的 ContentId）；改名或轉伺服器就是新的人。
// - 只用使用者自己存下的前線紀錄，不送出、不上傳。

/// <summary>由歷史前線紀錄算出的「威脅等級」：常在傷害、擊倒、協助任一項排進該場前段的人等級高。</summary>
public static class FrontlineThreat
{
    /// <summary>一場裡某項數值排進前幾名才算「突出」（並列算進去）；72 人一場約前 11%。</summary>
    public const int TopN = 8;

    public const byte MaxLevel = 3;

    /// <summary>只算最近幾天（含今天）的紀錄；日界與戰績報表的「最近 N 天」同一套（<see cref="FrontlineDayFilter.Cutoff"/>）。</summary>
    public const int WindowDays = 90;

    /// <summary>突出幾場、且突出場數占見過場數多少以上才給該級；由高往低比。</summary>
    private static readonly (byte Level, int MinStandouts, double MinRatio)[] Rules =
    [
        (3, 3, 0.5),
        (2, 2, 0.34),
        (1, 1, 0.25),
    ];

    public static byte LevelFor(int seen, int standouts)
    {
        if (seen <= 0 || standouts <= 0)
            return 0;
        var ratio = (double)standouts / seen;
        foreach (var (level, minStandouts, minRatio) in Rules)
        {
            if (standouts >= minStandouts && ratio >= minRatio)
                return level;
        }

        return 0;
    }

    /// <summary>自己（<see cref="FrontlineMatchRecord.SelfIndex"/>）不計；名字空白或伺服器 0 的列略過。</summary>
    /// <param name="since">null＝全部算；否則 <see cref="FrontlineMatchRecord.CapturedLocal"/> 早於它的不算（沒有日期＝預設值，也不算）。</param>
    public static FrontlineThreatTable Build(IEnumerable<FrontlineMatchRecord> records, int unreadable = 0, DateTimeOffset? since = null)
    {
        var stats = new Dictionary<(string Name, int World), (int Seen, int Standouts)>();
        var matches = 0;
        var outOfWindow = 0;
        var standout = new HashSet<int>();
        var values = new List<uint>();
        foreach (var r in records)
        {
            if (r.Players.Count == 0)
                continue;
            if (since is { } cutoff && r.CapturedLocal < cutoff)
            {
                outOfWindow++;
                continue;
            }

            matches++;
            standout.Clear();
            MarkTop(r.Players, static p => p.DamageDealt, standout, values);
            MarkTop(r.Players, static p => (uint)Math.Max(p.Kills, 0), standout, values);
            MarkTop(r.Players, static p => (uint)Math.Max(p.Assists, 0), standout, values);
            for (var i = 0; i < r.Players.Count; i++)
            {
                if (i == r.SelfIndex)
                    continue;
                var p = r.Players[i];
                if (string.IsNullOrEmpty(p.Name) || p.WorldId <= 0)
                    continue;
                var key = (p.Name, p.WorldId);
                var s = stats.GetValueOrDefault(key);
                stats[key] = (s.Seen + 1, s.Standouts + (standout.Contains(i) ? 1 : 0));
            }
        }

        var levels = new Dictionary<(string Name, int World), byte>();
        var counts = new int[MaxLevel + 1];
        foreach (var (key, s) in stats)
        {
            var level = LevelFor(s.Seen, s.Standouts);
            counts[level]++;
            if (level > 0)
                levels[key] = level;
        }

        return new FrontlineThreatTable(matches, stats.Count, levels, counts) { Unreadable = unreadable, OutOfWindow = outOfWindow };
    }

    /// <summary>把該項數值大於 0、且嚴格比它大的人少於 <see cref="TopN"/> 個的索引加進 <paramref name="into"/>。</summary>
    private static void MarkTop(List<FrontlinePlayerResult> players, Func<FrontlinePlayerResult, uint> value, HashSet<int> into, List<uint> scratch)
    {
        scratch.Clear();
        foreach (var p in players)
            scratch.Add(value(p));
        scratch.Sort();
        var threshold = scratch[Math.Max(scratch.Count - TopN, 0)];
        for (var i = 0; i < players.Count; i++)
        {
            var v = value(players[i]);
            if (v > 0 && v >= threshold)
                into.Add(i);
        }
    }
}

/// <summary>建好後不再改動，可跨執行緒唯讀。</summary>
public sealed class FrontlineThreatTable
{
    public static readonly FrontlineThreatTable Empty = new(0, 0, new Dictionary<(string, int), byte>(), new int[FrontlineThreat.MaxLevel + 1]);

    private readonly Dictionary<(string Name, int World), byte> levels;
    private readonly int[] counts;

    public FrontlineThreatTable(int matches, int players, Dictionary<(string Name, int World), byte> levels, int[] counts)
    {
        Matches = matches;
        Players = players;
        this.levels = levels;
        this.counts = counts;
    }

    /// <summary>算進來的紀錄場數。</summary>
    public int Matches { get; }

    /// <summary>紀錄裡出現過的其他玩家人數。</summary>
    public int Players { get; }

    /// <summary>讀不到（壞檔）的紀錄份數；由載入端填。</summary>
    public int Unreadable { get; init; }

    /// <summary>早於時間窗（或沒有日期）而沒算進來的場數。</summary>
    public int OutOfWindow { get; init; }

    /// <summary>0＝沒有紀錄或不突出。</summary>
    public byte LevelOf(string name, int world) =>
        levels.TryGetValue((name, world), out var level) ? level : (byte)0;

    public int CountAt(int level) => (uint)level < (uint)counts.Length ? counts[level] : 0;
}
