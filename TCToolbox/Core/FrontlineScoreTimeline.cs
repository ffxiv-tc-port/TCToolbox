using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TCToolbox.Core;

// 本檔假設與契約：
// - 純受管理、不依賴 Dalamud（離線探針直接編這一份＋FrontlineResult.cs＋FrontlineObjectiveTracker.cs）。
// - 分數來源＝BMR 轉發的 DirectorUpdate：0x4＝[隊伍, 目前總分]、0x8＝[勝利分數]；director 必須等於該圖的值。
// - 一份 recorder 只屬於「一次進區」：換區一律 Reset，結算時只交出同一區的點，所以上一場的點不會掛到下一場。
// - 時間一律是呼叫端給的單調秒數；本類別不加鎖，呼叫端負責同一時間只有一條執行緒在用。

/// <summary>某一隊在某一刻的總分。<see cref="Seconds"/>＝距這次進區收到的第一筆事件幾秒。</summary>
[JsonConverter(typeof(FrontlineScorePointJsonConverter))]
public readonly record struct FrontlineScorePoint(double Seconds, int Team, int Score);

/// <summary>寫進每場 JSON 的 <c>scoreTimeline</c>（可選欄位：沒有＝紀錄比這功能舊）。</summary>
public sealed class FrontlineScoreTimeline
{
    public int Schema { get; set; } = 1;

    /// <summary>從比賽開頭就在記（判準見 <see cref="FrontlineMatchStartDetector"/>）；false＝中途進場或中途載入。</summary>
    public bool FromMatchStart { get; set; }

    /// <summary>勝利分數；0＝沒收到也沒有退回值。</summary>
    public int WinScore { get; set; }

    /// <summary>true＝沒收到 0x8，<see cref="WinScore"/> 是該圖的退回常數；顯示要標「（預設）」。</summary>
    public bool WinScoreIsDefault { get; set; }

    /// <summary>第一筆事件到結算的秒數；沒有任何事件＝0。</summary>
    public double CoveredSeconds { get; set; }

    /// <summary>結算當下 BossModReborn 有沒有載入；null＝問不到。</summary>
    public bool? BmrLoaded { get; set; }

    /// <summary>這次進區收到、但 director 對不上本圖而丟掉的事件數。</summary>
    public int ForeignEvents { get; set; }

    /// <summary>點數到上限後不再記（正常一場約一千出頭點）。</summary>
    public bool Truncated { get; set; }

    public List<FrontlineScorePoint> Points { get; set; } = [];

    /// <summary>相鄰兩點（不分隊）最長的間隔秒數；不到兩點＝0。</summary>
    public double LongestGapSeconds()
    {
        var gap = 0d;
        for (var i = 1; i < Points.Count; i++)
            gap = Math.Max(gap, Points[i].Seconds - Points[i - 1].Seconds);
        return gap;
    }

    /// <summary>各隊點數（0..2）。</summary>
    public int[] TeamPointCounts()
    {
        var counts = new int[FrontlineResultLayout.TeamCount];
        foreach (var p in Points)
        {
            if (p.Team is >= 0 and < FrontlineResultLayout.TeamCount) counts[p.Team]++;
        }

        return counts;
    }

    /// <summary>給 log 的一行計數（不含角色名）。</summary>
    public string Summary()
    {
        var counts = TeamPointCounts();
        var last = Points.Count > 0 ? CoveredSeconds - Points[^1].Seconds : (double?)null;
        var bmr = BmrLoaded switch { true => "已載入", false => "未載入", null => "?" };
        return string.Create(CultureInfo.InvariantCulture,
            $"分數走勢 {Points.Count} 點（各隊 {counts[0]}/{counts[1]}/{counts[2]}）、涵蓋 {CoveredSeconds:0} 秒、{(FromMatchStart ? "從開場起" : "中途開始")}、"
            + $"最後一筆距結算 {(last is { } l ? l.ToString("0.0", CultureInfo.InvariantCulture) : "?")} 秒、最長空檔 {LongestGapSeconds():0.0} 秒、"
            + $"勝利分數 {(WinScore > 0 ? WinScore.ToString(CultureInfo.InvariantCulture) + (WinScoreIsDefault ? "（預設）" : string.Empty) : "?")}、BMR {bmr}、director 對不上 {ForeignEvents} 筆{(Truncated ? "、已達上限截斷" : string.Empty)}");
    }
}

/// <summary>一次進區的分數變化紀錄器：只在分數真的變了時加一點。</summary>
public sealed class FrontlineScoreRecorder
{
    public const int MaxPoints = 8000;

    private readonly List<FrontlineScorePoint> points = new(1024);
    private readonly int[] last = [-1, -1, -1];
    private uint expectedDirector;
    private double origin = -1;
    private readonly FrontlineMatchStartDetector startDetector = new();
    private int winScore;
    private int foreign;
    private bool truncated;

    public uint Territory { get; private set; }

    public void Reset(uint territory)
    {
        Territory = territory;
        expectedDirector = FrontlineObjectiveTracker.DirectorOf(FrontlineObjectiveTracker.MapOf(territory));
        points.Clear();
        Array.Fill(last, -1);
        origin = -1;
        startDetector.Reset();
        winScore = 0;
        foreign = 0;
        truncated = false;
    }

    /// <summary>換區通知：區不同才 Reset。換區事件可能晚於新區第一批分數事件到，同區重複通知不能清掉它們。</summary>
    public void Enter(uint territory)
    {
        if (territory != Territory) Reset(territory);
    }

    /// <summary>事件所在的區和目前的不同時先 Reset（等於換區）。</summary>
    /// <returns>true＝這筆加了一個分數點。</returns>
    public bool Feed(double now, uint territory, uint directorId, uint updateId, uint p1, uint p2)
    {
        Enter(territory);
        if (expectedDirector == 0) return false;
        if (directorId != expectedDirector)
        {
            foreign++;
            return false;
        }

        if (origin < 0) origin = now;
        startDetector.Feed(now, updateId, p1, p2);
        switch (updateId)
        {
            case 0x8:
                winScore = (int)Math.Min(p1, int.MaxValue);
                return false;
            case 0x4 when p1 < FrontlineResultLayout.TeamCount:
            {
                var score = (int)Math.Min(p2, int.MaxValue);
                if (last[p1] == score) return false;
                if (points.Count >= MaxPoints)
                {
                    truncated = true;
                    return false;
                }

                last[p1] = score;
                points.Add(new FrontlineScorePoint(Math.Round(now - origin, 1), (int)p1, score));
                return true;
            }
            default:
                return false;
        }
    }

    /// <summary>結算當下交出一份複本；<paramref name="territory"/> 不是本 recorder 的區＝零點（不拿別區的點充數）。</summary>
    public FrontlineScoreTimeline Snapshot(double now, uint territory, bool? bmrLoaded)
    {
        var same = territory == Territory;
        var fallback = same && winScore == 0 ? FrontlineObjectiveTracker.DefaultWinScore(FrontlineObjectiveTracker.MapOf(Territory)) : 0;
        return new FrontlineScoreTimeline
        {
            FromMatchStart = same && startDetector.Seen,
            WinScore = same && winScore > 0 ? winScore : fallback,
            WinScoreIsDefault = fallback > 0,
            CoveredSeconds = same && origin >= 0 ? Math.Round(Math.Max(0, now - origin), 1) : 0,
            BmrLoaded = bmrLoaded,
            ForeignEvents = same ? foreign : 0,
            Truncated = same && truncated,
            Points = same ? new List<FrontlineScorePoint>(points) : [],
        };
    }
}

/// <summary>每點寫成緊湊的 <c>[秒,隊伍,分數]</c>（原樣寫入、不縮排）：一場上千點，逐欄縮排會讓檔案大好幾倍。</summary>
public sealed class FrontlineScorePointJsonConverter : JsonConverter<FrontlineScorePoint>
{
    public override FrontlineScorePoint Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartArray) throw new JsonException("分數點應為 [秒, 隊伍, 分數]。");

        Span<double> v = stackalloc double[3];
        var n = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType != JsonTokenType.Number) throw new JsonException("分數點只能有數字。");
            if (n < 3) v[n] = reader.GetDouble();
            n++;
        }

        if (n < 3) throw new JsonException($"分數點只有 {n} 個數字。");
        return new FrontlineScorePoint(v[0], (int)v[1], (int)v[2]);
    }

    public override void Write(Utf8JsonWriter writer, FrontlineScorePoint value, JsonSerializerOptions options) =>
        writer.WriteRawValue(string.Create(CultureInfo.InvariantCulture, $"[{value.Seconds:0.#},{value.Team},{value.Score}]"), true);
}

/// <summary>報表的時間範圍：以本機日期算的最近 N 天（含今天）。</summary>
public static class FrontlineDayFilter
{
    /// <summary>0＝全部。</summary>
    public static readonly int[] Choices = [7, 30, 0];

    public static string Label(int days) => days > 0 ? $"最近 {days} 天" : "全部";

    /// <summary>今天往前第 <c>days-1</c> 天的 0 點（<paramref name="nowLocal"/> 的時區）；<paramref name="days"/> ≤ 0＝不設限。</summary>
    public static DateTimeOffset? Cutoff(int days, DateTimeOffset nowLocal) =>
        days > 0 ? new DateTimeOffset(nowLocal.Date.AddDays(1 - days), nowLocal.Offset) : null;

    /// <summary>保留原順序。</summary>
    public static List<FrontlineMatchRecord> Apply(IEnumerable<FrontlineMatchRecord> records, int days, DateTimeOffset nowLocal)
    {
        var cutoff = Cutoff(days, nowLocal);
        return cutoff is { } c ? records.Where(r => r.CapturedLocal >= c).ToList() : records.ToList();
    }
}

/// <summary>名次走勢的一點：依場次時間由舊到新排。</summary>
public sealed record FrontlinePlacementPoint(DateTimeOffset CapturedLocal, string MapName, int? Placement);

public static class FrontlinePlacementTrend
{
    /// <summary>時間由舊到新；同一時間照輸入順序（穩定排序）。</summary>
    public static List<FrontlinePlacementPoint> Build(IEnumerable<FrontlineMatchRecord> records) =>
        records.Select(r => new FrontlinePlacementPoint(r.CapturedLocal, r.MapName.Length > 0 ? r.MapName : $"地圖 {r.TerritoryId}", r.SelfPlacement))
            .OrderBy(p => p.CapturedLocal)
            .ToList();
}
