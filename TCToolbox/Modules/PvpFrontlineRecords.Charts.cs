using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using TCToolbox.Core;
using TcUiKit;

namespace TCToolbox.Modules;

// 刻意不用 ImPlot：兩張圖都只是折線，用 DrawList 畫就夠，不必多管一份 ImPlot context 的生命週期。
public sealed partial class PvpFrontlineRecords
{
    private static readonly Vector4 UnknownColor = new(0.68f, 0.68f, 0.68f, 1f);
    private static readonly Vector4 ChartBg = new(0f, 0f, 0f, 0.35f);
    private static readonly Vector4 ChartGrid = new(1f, 1f, 1f, 0.15f);
    private static readonly Vector4 ChartCursor = new(1f, 1f, 1f, 0.45f);

    // 分數走勢圖的每隊點列：選的場次換了才重排，每幀只讀。
    private FrontlineMatchRecord? chartFor;
    private readonly List<FrontlineScorePoint>[] chartTeams = [[], [], []];
    private double chartMaxX;
    private int chartMaxY;

    private void DrawScoreTimeline(FrontlineMatchRecord r)
    {
        var tl = r.ScoreTimeline;
        if (tl == null || tl.Points.Count == 0)
        {
            ImGui.TextColored(UnknownColor, "這場沒有分數走勢資料");
            Tip(NoTimelineReason(tl));
            return;
        }

        PrepareScoreChart(r, tl);
        ImGui.TextDisabled($"{tl.Points.Count} 點・涵蓋 {Clock(tl.CoveredSeconds)}{(tl.WinScore > 0 ? $"・勝利 {tl.WinScore}" : string.Empty)}");
        Tip("每當有隊伍的分數變動就記一點；資料由 BossModReborn 轉發。橫軸＝從這場收到第一筆事件起的時間。");
        if (tl.WinScoreIsDefault)
        {
            ImGui.SameLine(0, 0);
            ImGui.TextColored(UnknownColor, "（預設）");
            Tip("這場沒收到勝利分數，用的是這張圖平常的勝利分數；官方改規則時這個數字可能不對。");
        }
        if (!tl.FromMatchStart)
        {
            ImGui.SameLine();
            ImGui.TextColored(UnknownColor, "（中途開始）");
            Tip("比賽開始後才開始記（中途進場或中途載入插件），之前的分數變化看不到；某隊在那之後沒變過分數就不會有線。");
        }

        if (tl.Truncated)
        {
            ImGui.SameLine();
            ImGui.TextColored(WarnColor, "（點數已達上限，後段沒記）");
        }

        var width = ImGui.GetContentRegionAvail().X;
        if (width < UiScale.Px(40)) return;
        var size = new Vector2(width, UiScale.Px(150));
        var min = ImGui.GetCursorScreenPos();
        ImGui.InvisibleButton("##pvpScoreChart", size);
        var hovered = ImGui.IsItemHovered();

        var dl = ImGui.GetWindowDrawList();
        var max = min + size;
        dl.AddRectFilled(min, max, ImGui.GetColorU32(ChartBg));
        dl.AddRect(min, max, ImGui.GetColorU32(ChartGrid));

        var pad = UiScale.Px(4);
        var inMin = min + new Vector2(pad, pad);
        var inMax = max - new Vector2(pad, pad);
        var w = inMax.X - inMin.X;
        var h = inMax.Y - inMin.Y;
        Vector2 At(double t, int score) => new(inMin.X + (float)(t / chartMaxX) * w, inMax.Y - ((float)score / chartMaxY) * h);

        if (tl.WinScore > 0) DashedHLine(dl, At(0, tl.WinScore).Y, inMin.X, inMax.X, ImGui.GetColorU32(ChartGrid));

        var thickness = UiScale.Px(1.5f);
        for (var team = 0; team < chartTeams.Length; team++)
        {
            var pts = chartTeams[team];
            if (pts.Count == 0) continue;
            var col = ImGui.GetColorU32(TeamColor(team));
            var prev = At(pts[0].Seconds, pts[0].Score);
            for (var i = 1; i < pts.Count; i++)
            {
                var cur = At(pts[i].Seconds, pts[i].Score);
                dl.AddLine(prev, cur, col, thickness);
                prev = cur;
            }

            dl.AddLine(prev, new Vector2(inMax.X, prev.Y), col, thickness);
        }

        var textCol = ImGui.GetColorU32(UnknownColor);
        dl.AddText(inMin, textCol, chartMaxY.ToString(CultureInfo.InvariantCulture));
        var endLabel = Clock(chartMaxX);
        dl.AddText(new Vector2(inMax.X - ImGui.CalcTextSize(endLabel).X, inMax.Y - ImGui.GetTextLineHeight()), textCol, endLabel);

        if (!hovered) return;
        var mouseX = Math.Clamp(ImGui.GetMousePos().X, inMin.X, inMax.X);
        dl.AddLine(new Vector2(mouseX, inMin.Y), new Vector2(mouseX, inMax.Y), ImGui.GetColorU32(ChartCursor));
        var t = (mouseX - inMin.X) / w * chartMaxX;
        var tip = Clock(t);
        for (var team = 0; team < chartTeams.Length; team++)
        {
            var score = ScoreAt(chartTeams[team], t);
            tip += $"\n{FrontlineTeams.Name(team)} {(score is { } s ? s.ToString(CultureInfo.InvariantCulture) : "?")}";
        }

        TcUi.Tooltip(tip);
    }

    private static string NoTimelineReason(FrontlineScoreTimeline? tl)
    {
        if (tl == null) return "這份紀錄比「分數走勢」功能舊，當時沒有記。";
        var why = tl.BmrLoaded switch
        {
            false => "結算時 BossModReborn 沒有載入；分數走勢由它轉發。",
            null => "整場沒收到分數事件；問不到插件清單，不確定 BossModReborn 有沒有載入。",
            _ => "BossModReborn 有載入，但整場沒收到這張圖的分數事件（它的版本太舊、攔遊戲事件的 hook 沒裝成，或改版換了編號）。",
        };
        return tl.ForeignEvents > 0 ? $"{why}\n另外收到 {tl.ForeignEvents} 筆對不上本圖的事件。" : why;
    }

    private void PrepareScoreChart(FrontlineMatchRecord r, FrontlineScoreTimeline tl)
    {
        if (ReferenceEquals(r, chartFor)) return;
        chartFor = r;
        foreach (var list in chartTeams) list.Clear();

        var maxX = Math.Max(tl.CoveredSeconds, 1);
        var maxY = Math.Max(tl.WinScore, 1);
        foreach (var p in tl.Points)
        {
            if (p.Team is < 0 or >= FrontlineResultLayout.TeamCount) continue;
            chartTeams[p.Team].Add(p);
            maxX = Math.Max(maxX, p.Seconds);
            maxY = Math.Max(maxY, p.Score);
        }

        chartMaxX = maxX;
        chartMaxY = maxY;
    }

    /// <summary>該隊在 <paramref name="t"/> 秒時的分數＝最後一個不晚於它的點；還沒有點＝null。</summary>
    private static int? ScoreAt(List<FrontlineScorePoint> pts, double t)
    {
        int lo = 0, hi = pts.Count - 1, found = -1;
        while (lo <= hi)
        {
            var mid = (lo + hi) / 2;
            if (pts[mid].Seconds <= t)
            {
                found = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return found >= 0 ? pts[found].Score : null;
    }

    private void DrawPlacementTrend(FilteredReport view)
    {
        var trend = view.Trend;
        if (trend.Count == 0)
        {
            ImGui.TextDisabled($"{FrontlineDayFilter.Label(view.Days)}沒有場次。");
            return;
        }

        int first = 0, second = 0, third = 0, unknown = 0;
        foreach (var p in trend)
        {
            switch (p.Placement)
            {
                case 1: first++; break;
                case 2: second++; break;
                case 3: third++; break;
                default: unknown++; break;
            }
        }

        ImGui.TextUnformatted($"{FrontlineDayFilter.Label(view.Days)} {trend.Count} 場：第一名 {first}・第二名 {second}・第三名 {third}");
        if (unknown > 0)
        {
            ImGui.SameLine();
            ImGui.TextColored(UnknownColor, $"・名次不明 {unknown}");
            Tip("名單裡找不到自己，或自己的隊伍編號對不上三隊之一；圖上畫成灰色「?」。");
        }

        HelpText.Fold("由左（舊）到右（新），每一點是一場；越上面名次越好。", sameLine: true);

        var width = ImGui.GetContentRegionAvail().X;
        if (width < UiScale.Px(40)) return;
        var size = new Vector2(width, UiScale.Px(140));
        var min = ImGui.GetCursorScreenPos();
        ImGui.InvisibleButton("##pvpPlacementChart", size);
        var hovered = ImGui.IsItemHovered();

        var dl = ImGui.GetWindowDrawList();
        var max = min + size;
        dl.AddRectFilled(min, max, ImGui.GetColorU32(ChartBg));
        dl.AddRect(min, max, ImGui.GetColorU32(ChartGrid));

        var labelW = ImGui.CalcTextSize("第 3 名").X + UiScale.Px(8);
        var pad = UiScale.Px(10);
        var inMin = min + new Vector2(labelW, pad);
        var inMax = max - new Vector2(pad, pad);
        var w = inMax.X - inMin.X;
        var h = inMax.Y - inMin.Y;
        float X(int i) => trend.Count == 1 ? inMin.X + (w / 2) : inMin.X + (w * i / (trend.Count - 1));
        float Y(int place) => inMin.Y + (h * (place - 1) / 2);

        var gridCol = ImGui.GetColorU32(ChartGrid);
        var textCol = ImGui.GetColorU32(UnknownColor);
        for (var place = 1; place <= 3; place++)
        {
            dl.AddLine(new Vector2(inMin.X, Y(place)), new Vector2(inMax.X, Y(place)), gridCol);
            dl.AddText(new Vector2(min.X + UiScale.Px(4), Y(place) - (ImGui.GetTextLineHeight() / 2)), textCol, $"第 {place} 名");
        }

        var lineCol = ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.6f));
        var dotCol = ImGui.GetColorU32(Vector4.One);
        var radius = UiScale.Px(trend.Count > 60 ? 2f : 3.5f);
        Vector2? prev = null;
        for (var i = 0; i < trend.Count; i++)
        {
            if (trend[i].Placement is { } place)
            {
                var pt = new Vector2(X(i), Y(place));
                if (prev is { } pv) dl.AddLine(pv, pt, lineCol, UiScale.Px(1.5f));
                dl.AddCircleFilled(pt, radius, dotCol);
                prev = pt;
            }
            else
            {
                var q = ImGui.CalcTextSize("?");
                dl.AddText(new Vector2(X(i) - (q.X / 2), Y(2) - (q.Y / 2)), textCol, "?");
                prev = null;
            }
        }

        if (!hovered) return;
        var mx = ImGui.GetMousePos().X;
        var idx = trend.Count == 1 ? 0 : (int)Math.Round(Math.Clamp((mx - inMin.X) / w, 0f, 1f) * (trend.Count - 1));
        var hp = trend[idx];
        dl.AddLine(new Vector2(X(idx), inMin.Y), new Vector2(X(idx), inMax.Y), ImGui.GetColorU32(ChartCursor));
        TcUi.Tooltip($"第 {idx + 1} 場　{hp.CapturedLocal:yyyy-MM-dd HH:mm}　{hp.MapName}\n{(hp.Placement is { } pl ? $"第 {pl} 名" : "名次 ?")}");
    }

    private static void DashedHLine(ImDrawListPtr dl, float y, float x0, float x1, uint col)
    {
        var dash = UiScale.Px(6);
        for (var x = x0; x < x1; x += dash * 2)
            dl.AddLine(new Vector2(x, y), new Vector2(Math.Min(x + dash, x1), y), col);
    }

    private static string Clock(double seconds)
    {
        var s = (int)Math.Max(0, seconds);
        return $"{s / 60}:{s % 60:00}";
    }
}
