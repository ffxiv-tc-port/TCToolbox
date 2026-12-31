using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.Config;
using TCToolbox.Core;
using BattalionRow = Lumina.Excel.Sheets.Battalion;
using CSCharacter = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;
using TcUiKit;

namespace TCToolbox.Modules;

// 本檔：面板裡的俯視小圖（鳥瞰圖）。
// - 玩家位置每 250 ms 在框架執行緒（Draw）重掃一次物件表、只抄值（座標、Battalion、敵對旗標、Battalion 表的敵我）；繪製用這份快照。
// - 隊伍＝CharacterData.Battalion 相對自己那組的起始值（FrontlineTeamRules）；判不出就畫灰色並在列上標「?」。
// - 判不出隊伍時霧的敵人備援＝遊戲 Battalion 表判敵對 或 敵對旗標亮（兩者聯集，不比舊版少算）。
// - 範圍、隊伍、領先、倍率全在 Core/FrontlineBirdsEye.cs，敵人密度霧在 Core/FrontlineEnemyFog.cs（純類別，離線探針）。
// - 霧只在玩家快照更新時重算；只算物件表裡看得到的敵人（太遠的遊戲不載入），所以圖例上直接寫「附近」與人數。
public sealed partial class FrontlineObjectivePanel
{
    private const long PlayerSnapshotIntervalMs = 250;

    private const string FogLegendEmpty = "霧：附近敵人 0";

    private readonly FrontlineEnemyFog fog = new();

    // 霧和玩家點同一組陣營色；判不出隊伍、靠敵對判定算進來的用灰色。
    private readonly Vector3[] fogPalette = BuildFogPalette();

    /// <summary>圖例上各隊一段（含分隔號），沒有人的那隊是 null；重算霧時才組字串。</summary>
    private readonly string?[] fogLegendParts = new string?[FrontlineEnemyFog.Channels];

    /// <summary>開戰後多久才寫每場那行診斷：開戰前大家都還在自己的基地，敵隊沒載入、人數與分數都還沒意義。</summary>
    private const double SummaryAfterStartSeconds = 30;

    /// <summary>一直沒看到開戰訊號時，第一次畫圖後最多等這麼久就照樣寫，並在行內註明。</summary>
    private const double SummaryNoStartSeconds = 300;

    /// <param name="Flag">CharacterData 的敵對旗標（＝Dalamud StatusFlags.Hostile 同一個位元）。</param>
    /// <param name="TableHostile">遊戲 Battalion 表判自己對他敵對；null＝表沒載入或在表外。</param>
    /// <param name="Threat">威脅外框圈數（0＝不畫）；沒開威脅外框時一律 0。</param>
    private readonly record struct PlayerDot(Vector2 Pos, byte Battalion, bool Flag, bool? TableHostile, byte Threat);

    private readonly List<PlayerDot> players = [];
    private readonly FrontlineViewArea viewArea = new();
    private readonly int[] scoreCopy = [-1, -1, -1];
    private long playersTakenAt = ElapsedGate.Never;
    private byte? selfBattalion;
    private FrontlineMap viewMap = FrontlineMap.None;
    private double matchSeenAt = -1;
    private double startedSeenAt = -1;
    private bool loggedSummary;
    private BattalionTable? battalionTable;
    private bool battalionTableTried;
    private bool loggedGrowth;

    /// <summary>圖例三隊的文字只由「我方」與領先位元組決定；兩者沒變就沿用。</summary>
    private readonly string[] legendLabels = new string[3];
    private int legendSelfTeam = int.MinValue;
    private int legendLeaderMask = int.MinValue;

    /// <summary>第一次畫圖起多久快照仍一直是 0 人就寫一行「不該發生」。</summary>
    private const double EmptySnapshotAlarmSeconds = 120;

    /// <summary>重掃物件表時各濾除條件的次數；只用 int，寫 log 時才組字串。</summary>
    private struct ScanCounts
    {
        public int Refreshes, NoLocal, Listed, AddrZero, Self, NotPlayer, Dead, Kept;

        public void Add(in ScanCounts o)
        {
            Refreshes += o.Refreshes;
            NoLocal += o.NoLocal;
            Listed += o.Listed;
            AddrZero += o.AddrZero;
            Self += o.Self;
            NotPlayer += o.NotPlayer;
            Dead += o.Dead;
            Kept += o.Kept;
        }

        public readonly string Describe() =>
            $"重掃 {Refreshes} 次、讀不到自己 {NoLocal} 次；列舉 {Listed}、位址 0 {AddrZero}、自己 {Self}、不是玩家 {NotPlayer}、倒下 {Dead}、收進 {Kept}";
    }

    private ScanCounts lastScan;
    private ScanCounts totalScan;
    private double mapFirstDrawnAt = -1;
    private bool sawPlayers;
    private bool loggedEmptyAlarm;

    private void ResetMatchView()
    {
        lock (gate)
            rowCache.Invalidate();
        lastScan = default;
        totalScan = default;
        mapFirstDrawnAt = -1;
        sawPlayers = false;
        loggedEmptyAlarm = false;
        players.Clear();
        playersTakenAt = ElapsedGate.Never;
        selfBattalion = null;
        fog.Clear();
        Array.Clear(fogLegendParts);
        viewMap = FrontlineMap.None;
        matchSeenAt = -1;
        startedSeenAt = -1;
        loggedSummary = false;
        loggedGrowth = false;
        rowLabels.Clear();
        ResetThreatMatch();
    }

    /// <summary>只在框架執行緒呼叫；物件表的包裝當場讀完就丟，不留到下一幀。</summary>
    /// <returns>true＝這次真的重掃了（快照換新）。</returns>
    private unsafe bool RefreshPlayers()
    {
        var now = Environment.TickCount64;
        if (!ElapsedGate.Due(now, playersTakenAt, PlayerSnapshotIntervalMs))
            return false;
        playersTakenAt = now;
        players.Clear();
        selfBattalion = null;
        lastScan = default;
        lastScan.Refreshes = 1;
        try
        {
            ScanPlayers();
        }
        finally
        {
            totalScan.Add(lastScan);
        }

        if (players.Count > 0)
            sawPlayers = true;
        return true;
    }

    private unsafe void ScanPlayers()
    {
        var local = Svc.Objects.LocalPlayer;
        if (local == null || local.Address == nint.Zero)
        {
            lastScan.NoLocal++;
            return;
        }

        var localId = local.EntityId;
        var self = ((CSCharacter*)local.Address)->CharacterData.Battalion;
        selfBattalion = self;
        var table = GetBattalionTable();
        var threat = ThreatOn && ThreatTable is { Matches: > 0 } t ? t : null;

        foreach (var o in Svc.Objects.PlayerObjects)
        {
            lastScan.Listed++;
            var addr = o.Address;
            // 位址先判：EntityId／ObjectKind 會解參。
            if (addr == nint.Zero)
            {
                lastScan.AddrZero++;
                continue;
            }

            if (o.EntityId == localId)
            {
                lastScan.Self++;
                continue;
            }

            if (o.ObjectKind != ObjectKind.Player)
            {
                lastScan.NotPlayer++;
                continue;
            }

            var ch = (CSCharacter*)addr;
            if (ch->CharacterData.Health == 0)
            {
                lastScan.Dead++;
                continue;
            }

            var pos = o.Position;
            var battalion = ch->CharacterData.Battalion;
            var level = threat != null ? ThreatFor(o, ch, threat) : (byte)0;
            players.Add(new PlayerDot(new Vector2(pos.X, pos.Z), battalion, ch->IsHostile, table?.Hostile(self, battalion), level));
            lastScan.Kept++;
        }
    }

    /// <summary>用剛換新的玩家快照重算霧；格點蓋住當下的可視範圍。</summary>
    private void RebuildFog()
    {
        var (center, extent) = viewArea.View();
        fog.Begin(center, extent);
        var battalionBase = selfBattalion is { } sb ? FrontlineTeamRules.BattalionBase(sb) : null;
        var selfTeam = selfBattalion is { } sb2 ? FrontlineTeamRules.TeamOf(sb2, battalionBase) : -1;
        foreach (var p in players)
            fog.Add(p.Pos, FrontlineEnemyFog.EnemyChannel(p.Battalion, p.TableHostile == true || p.Flag, battalionBase, selfTeam));

        fog.Finish(fogPalette);
        var first = true;
        for (var c = 0; c < FrontlineEnemyFog.Channels; c++)
        {
            var n = fog.CountOf(c);
            if (n == 0)
            {
                fogLegendParts[c] = null;
                continue;
            }

            var name = c == FrontlineEnemyFog.UnknownChannel ? "不明" : FrontlineObjectiveTracker.TeamName(c);
            fogLegendParts[c] = (first ? string.Empty : "・") + $"{name} {n}";
            first = false;
        }
    }

    /// <summary>每個模組實例只讀一次；讀不到或格式不對就回 null（備援退回只看敵對旗標），並寫一行原因。</summary>
    private BattalionTable? GetBattalionTable()
    {
        if (battalionTableTried)
            return battalionTable;
        battalionTableTried = true;
        try
        {
            var sheet = Svc.Data.GetExcelSheet<BattalionRow>();
            var t = new BattalionTable(BattalionColumns);
            foreach (var row in sheet)
            {
                for (var c = 0; c < BattalionColumns; c++)
                    t.Set((int)row.RowId, c, BattalionColumn(row, c));
            }

            if (!t.LooksLikeFrontline())
            {
                Svc.Log.Information($"[{ModuleInternalName}] 鳥瞰圖：Battalion 表讀到的內容不是預期的三隊互相敵對（{sheet.Count} 列），不拿來判敵我；判不出隊伍時只看敵對旗標。");
                return null;
            }

            battalionTable = t;
        }
        catch (Exception ex)
        {
            Svc.Log.Information($"[{ModuleInternalName}] 鳥瞰圖：讀不到 Battalion 表，判不出隊伍時只看敵對旗標：{ex.Message}");
        }

        return battalionTable;
    }

    private const int BattalionColumns = 15;

    private static bool BattalionColumn(in BattalionRow r, int c) => c switch
    {
        0 => r.Unknown0,
        1 => r.Unknown1,
        2 => r.Unknown2,
        3 => r.Unknown3,
        4 => r.Unknown4,
        5 => r.Unknown5,
        6 => r.Unknown6,
        7 => r.Unknown7,
        8 => r.Unknown8,
        9 => r.Unknown9,
        10 => r.Unknown10,
        11 => r.Unknown11,
        12 => r.Unknown12,
        13 => r.Unknown13,
        14 => r.Unknown14,
        _ => false,
    };

    private static Vector3[] BuildFogPalette()
    {
        var palette = new Vector3[FrontlineEnemyFog.Channels];
        for (var c = 0; c < 3; c++)
            palette[c] = new Vector3(TeamColors[c].X, TeamColors[c].Y, TeamColors[c].Z);
        palette[FrontlineEnemyFog.UnknownChannel] = new Vector3(UnknownColor.X, UnknownColor.Y, UnknownColor.Z);
        return palette;
    }

    private static Vector4 FogChannelColor(int channel) => channel is >= 0 and <= 2 ? TeamColors[channel] : UnknownColor;

    /// <summary>圖例：「霧：雙蛇黨 12・不滅隊 9」，各段用該隊顏色；整段當一個項目給 tooltip。</summary>
    private void DrawFogLegend()
    {
        ImGui.BeginGroup();
        try
        {
            if (fog.EnemyCount == 0)
            {
                ImGui.TextColored(UnknownColor, FogLegendEmpty);
            }
            else
            {
                ImGui.TextUnformatted("霧：");
                for (var c = 0; c < FrontlineEnemyFog.Channels; c++)
                {
                    if (fogLegendParts[c] is not { } part)
                        continue;
                    ImGui.SameLine(0f, 0f);
                    ImGui.TextColored(FogChannelColor(c), part);
                }
            }
        }
        finally
        {
            ImGui.EndGroup();
        }

        UiHelperTooltip("霧照陣營顏色（和玩家點同色）標出敵人聚集的地方，人越多越濃；兩隊交戰的地方顏色混在一起。\n"
            + "灰色＝判不出隊伍、靠遊戲的敵我設定算進來的敵人。我方不算，倒下的不算。\n"
            + "只算遊戲有載入的敵人：太遠的玩家不會載入，沒有霧不代表那裡沒有敵人。");
    }

    private void DrawMapToggles()
    {
        var showMap = Config.ShowMap;
        if (ImGui.Checkbox("俯視小圖", ref showMap))
        {
            Config.ShowMap = showMap;
            Plugin.Instance.Config.Save();
        }

        ImGui.SameLine();
        DrawFogCheckbox();
        ImGui.SameLine();
        DrawThreatCheckbox();
    }

    private void DrawFogCheckbox()
    {
        var fogOn = Config.ShowEnemyFog;
        var showPlayers = Config.ShowPlayers;
        var disabled = !showPlayers;
        if (disabled)
            ImGui.BeginDisabled();
        try
        {
            if (ImGui.Checkbox("敵人密度霧", ref fogOn))
            {
                Config.ShowEnemyFog = fogOn;
                Plugin.Instance.Config.Save();
                playersTakenAt = ElapsedGate.Never;
            }
        }
        finally
        {
            if (disabled)
                ImGui.EndDisabled();
        }

        UiHelperTooltip(showPlayers
            ? "俯視小圖上照陣營顏色用霧標出敵人聚集的地方，人越多越濃；每 0.25 秒更新一次。\n只算遊戲有載入的敵人（太遠的不會載入），沒有霧不代表那裡沒有敵人。"
            : "要先打開「俯視小圖上畫出其他玩家」才有敵人位置可以算。");
    }

    /// <summary>霧畫在玩家點與目標底下；每格四角各自取色，邊緣由繪圖內插成漸層。</summary>
    private void DrawFog(ImDrawListPtr dl, Vector2 mapCenterScreen, Vector2 viewCenter, float scale)
    {
        if (!fog.Any)
            return;
        const int n = FrontlineEnemyFog.Cells;
        for (var y = 0; y < n; y++)
        {
            for (var x = 0; x < n; x++)
            {
                var c00 = fog.ColorAt(x, y);
                var c10 = fog.ColorAt(x + 1, y);
                var c11 = fog.ColorAt(x + 1, y + 1);
                var c01 = fog.ColorAt(x, y + 1);
                if ((c00 | c10 | c11 | c01) == 0u)
                    continue;
                var min = mapCenterScreen + ((fog.VertexWorld(x, y) - viewCenter) * scale);
                var max = mapCenterScreen + ((fog.VertexWorld(x + 1, y + 1) - viewCenter) * scale);
                dl.AddRectFilledMultiColor(min, max, c00, c10, c11, c01);
            }
        }
    }

    /// <summary>每場第一次畫圖寫一行；之後快照一直是 0 人超過 <see cref="EmptySnapshotAlarmSeconds"/> 秒再寫一行。都不帶角色名。</summary>
    private void LogDrawDiagnostics(uint territory, bool showPlayers)
    {
        var now = Now;
        if (mapFirstDrawnAt < 0)
        {
            mapFirstDrawnAt = now;
            var snapshot = showPlayers ? $"{players.Count} 人（{lastScan.Describe()}）" : "未取（沒開顯示其他玩家）";
            Svc.Log.Information($"[{ModuleInternalName}] 鳥瞰圖：本場（{territory}）第一次畫圖；顯示其他玩家 {(showPlayers ? "開" : "關")}、敵人密度霧 {(Config.ShowEnemyFog ? "開" : "關")}；當下快照 {snapshot}。");
            return;
        }

        if (loggedEmptyAlarm || sawPlayers || totalScan.Refreshes == 0 || now - mapFirstDrawnAt < EmptySnapshotAlarmSeconds)
            return;
        loggedEmptyAlarm = true;
        Svc.Log.Information($"[{ModuleInternalName}] 鳥瞰圖：本場（{territory}）第一次畫圖後 {now - mapFirstDrawnAt:0} 秒，玩家快照一直是 0 人（不該發生：前線裡至少有自己隊的人）。累計 {totalScan.Describe()}；最近一次 {lastScan.Describe()}。");
    }

    /// <summary>判得出隊伍就比隊伍；判不出時只認 Battalion 表判敵對（不用敵對旗標：台服前線對敵隊恆為 false）。</summary>
    private static bool IsEnemyDot(in PlayerDot p, int team, int selfTeam) =>
        team >= 0 && selfTeam >= 0 ? team != selfTeam : p.TableHostile == true;

    private void EnsureViewArea(FrontlineMap map, (Vector2 Min, Vector2 Max)? objectiveBounds)
    {
        if (viewMap == map)
            return;
        viewMap = map;
        viewArea.Reset(map, objectiveBounds);
    }

    private void DrawMiniMap(List<FrontlineObjectiveView> rows, Vector2? playerPos, float playerRot, uint territory, FrontlineMap map, int winScore)
    {
        if (!viewArea.Valid)
            return;

        if (playerPos is { } selfPos && viewArea.Include(selfPos) && !loggedGrowth)
        {
            loggedGrowth = true;
            Svc.Log.Information($"[{ModuleInternalName}] 鳥瞰圖：本場（{territory}）自己的位置 ({selfPos.X:0},{selfPos.Y:0}) 超出預設範圍，已擴大到 X {viewArea.Min.X:0}～{viewArea.Max.X:0}、Z {viewArea.Min.Y:0}～{viewArea.Max.Y:0}。本場不再重複記。");
        }

        var showPlayers = Config.ShowPlayers;
        var showFog = showPlayers && Config.ShowEnemyFog;
        if (showPlayers && RefreshPlayers() && showFog)
            RebuildFog();
        LogDrawDiagnostics(territory, showPlayers);

        var battalionBase = selfBattalion is { } sb ? FrontlineTeamRules.BattalionBase(sb) : null;
        var selfTeam = selfBattalion is { } sb2 ? FrontlineTeamRules.TeamOf(sb2, battalionBase) : -1;
        var leaderMask = FrontlineTeamRules.LeaderMask(scoreCopy);

        if (showPlayers)
        {
            DrawLegend(selfTeam, leaderMask, battalionBase);
            if (showFog)
            {
                ImGui.SameLine();
                DrawFogLegend();
            }
        }

        var size = UiScale.Px(220);
        var origin = ImGui.GetCursorScreenPos();
        ImGui.Dummy(new Vector2(size, size));
        var hover = ImGui.IsItemHovered();
        var dl = ImGui.GetWindowDrawList();
        var boxMax = origin + new Vector2(size, size);
        dl.AddRectFilled(origin, boxMax, ImGui.GetColorU32(new Vector4(0f, 0f, 0f, 0.35f)));
        dl.AddRect(origin, boxMax, ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.25f)));

        var (center, extent) = viewArea.View();
        var scale = size / extent;
        Vector2 ToScreen(Vector2 w) => origin + new Vector2(size * 0.5f) + ((w - center) * scale);

        var mouse = ImGui.GetMousePos();
        FrontlineObjectiveView? hovered = null;
        var radius = UiScale.Px(6);
        var outline = ImGui.GetColorU32(new Vector4(0f, 0f, 0f, 0.85f));

        dl.PushClipRect(origin, boxMax, true);
        try
        {
            if (showFog)
                DrawFog(dl, origin + new Vector2(size * 0.5f), center, scale);

            if (showPlayers)
            {
                var dot = UiScale.Px(3f);
                foreach (var p in players)
                {
                    var team = FrontlineTeamRules.TeamOf(p.Battalion, battalionBase);
                    var r = dot * FrontlineTeamRules.PlayerScale(team, selfTeam, leaderMask, Config.LeaderEnemyScale);
                    var (s, _) = FrontlineTeamRules.ClampToSquare(ToScreen(p.Pos), origin, boxMax, r + 1f);
                    var color = ImGui.GetColorU32(team >= 0 ? TeamColors[team] : UnknownColor);
                    dl.AddCircleFilled(s, r + 1f, outline);
                    dl.AddCircleFilled(s, r, color);
                    if (p.Threat > 0 && IsEnemyDot(p, team, selfTeam))
                        DrawThreatRings(dl, s, r, p.Threat, color, outline);
                }
            }

            foreach (var v in rows)
            {
                if (v.Position is not { } p)
                    continue;
                var s = ToScreen(p);
                if (v.Phase is FrontlineObjectivePhase.Idle)
                {
                    dl.AddCircleFilled(s, radius * 0.35f, ImGui.GetColorU32(WithAlpha(EndedColor, 0.6f)));
                    continue;
                }

                var r = radius * FrontlineTeamRules.ObjectiveScale(v.Phase, v.Owner, Config.NeutralObjectiveScale);
                DrawObjectiveMarker(dl, s, r, v, outline);

                if (hover && Vector2.DistanceSquared(mouse, s) <= (r + 3) * (r + 3))
                    hovered = v;
            }

            if (playerPos is { } me)
            {
                var r = UiScale.Px(7);
                var (s, _) = FrontlineTeamRules.ClampToSquare(ToScreen(me), origin, boxMax, r);
                var d = new Vector2(MathF.Sin(playerRot), MathF.Cos(playerRot));
                var n = new Vector2(-d.Y, d.X);
                var tip = s + (d * r);
                var a = s - (d * r * 0.6f) + (n * r * 0.55f);
                var b = s - (d * r * 0.6f) - (n * r * 0.55f);
                dl.AddTriangleFilled(tip, a, b, ImGui.GetColorU32(Vector4.One));
                dl.AddTriangle(tip, a, b, outline, 1.5f);
            }
        }
        finally
        {
            dl.PopClipRect();
        }

        if (hovered != null)
            TcUi.Tooltip($"{hovered.Name}：{hovered.Status}\n{hovered.Detail}");

        if (showPlayers)
            MaybeLogSummary(territory, map, battalionBase, selfTeam, leaderMask, winScore);
    }

    /// <summary>圖上方一列：三隊顏色、我方、領先；判不出隊伍時列上直接是「?」。</summary>
    private void DrawLegend(int selfTeam, int leaderMask, int? battalionBase)
    {
        if (battalionBase == null)
        {
            ImGui.TextColored(UnknownColor, "隊伍 ?");
            UiHelperTooltip(selfBattalion == null
                ? "讀不到自己的資料，其他玩家先畫成灰色。"
                : $"自己的隊伍編號（{selfBattalion}）不在已知的三組裡，分不出誰是哪隊，其他玩家先畫成灰色。");
            return;
        }

        if (legendSelfTeam != selfTeam || legendLeaderMask != leaderMask)
        {
            legendSelfTeam = selfTeam;
            legendLeaderMask = leaderMask;
            for (var t = 0; t < 3; t++)
            {
                var mark = (t == selfTeam ? "（我方）" : string.Empty) + ((leaderMask & (1 << t)) != 0 ? "▲" : string.Empty);
                legendLabels[t] = FrontlineObjectiveTracker.TeamName(t) + mark;
            }
        }

        for (var t = 0; t < 3; t++)
        {
            if (t > 0)
                ImGui.SameLine();
            ImGui.TextColored(TeamColors[t], legendLabels[t]);
        }

        UiHelperTooltip("▲＝分數領先；領先的敵隊玩家點畫得稍大。白色箭頭是自己。\n只畫得到遊戲有載入的玩家（太遠的不會出現）；倒下的不畫。");
    }

    private void MaybeLogSummary(uint territory, FrontlineMap map, int? battalionBase, int selfTeam, int leaderMask, int winScore)
    {
        if (loggedSummary)
            return;
        var now = Now;
        if (matchSeenAt < 0)
            matchSeenAt = now;
        // 開戰＝Dalamud DutyState 的任務開始（TataruPraise「任務開始」同一個來源；中途加入時它改看進入戰鬥）。
        if (startedSeenAt < 0 && Svc.DutyState.IsDutyStarted)
            startedSeenAt = now;
        var started = startedSeenAt >= 0;
        if (started ? now - startedSeenAt < SummaryAfterStartSeconds : now - matchSeenAt < SummaryNoStartSeconds)
            return;
        if (players.Count == 0)
            return;
        loggedSummary = true;
        WriteSummary(territory, map, battalionBase, selfTeam, leaderMask, winScore, now, started);
    }

    // 與 MaybeLogSummary 分開：這裡的 lambda 捕獲參數，閉包在方法一進入就配置，留在每幀都會進的方法裡就是每幀一個物件。
    private void WriteSummary(uint territory, FrontlineMap map, int? battalionBase, int selfTeam, int leaderMask, int winScore, double now, bool started)
    {
        var counts = new int[4];
        var threatCounts = new int[FrontlineThreat.MaxLevel + 1];
        int tableHostile = 0, tableFriendly = 0, tableUnknown = 0, flagOnHostile = 0, flagOnFriendly = 0;
        var byBattalion = new SortedDictionary<byte, int>();
        foreach (var p in players)
        {
            var team = FrontlineTeamRules.TeamOf(p.Battalion, battalionBase);
            counts[team >= 0 ? team : 3]++;
            if (IsEnemyDot(p, team, selfTeam))
                threatCounts[Math.Min(p.Threat, FrontlineThreat.MaxLevel)]++;
            byBattalion[p.Battalion] = byBattalion.GetValueOrDefault(p.Battalion) + 1;
            switch (p.TableHostile)
            {
                case true:
                    tableHostile++;
                    if (p.Flag)
                        flagOnHostile++;
                    break;
                case false:
                    tableFriendly++;
                    if (p.Flag)
                        flagOnFriendly++;
                    break;
                default:
                    tableUnknown++;
                    break;
            }
        }

        var flagCheck = HostileFlagCheck.Describe(tableHostile, tableFriendly, tableUnknown, flagOnHostile, flagOnFriendly);
        var timing = started ? $"開戰後 {now - startedSeenAt:0} 秒" : $"沒看到開戰訊號（第一次畫圖後 {now - matchSeenAt:0} 秒）";

        var leaders = Enumerable.Range(0, 3).Where(t => (leaderMask & (1 << t)) != 0).Select(FrontlineObjectiveTracker.TeamName).ToList();
        var gc = Svc.PlayerState.GrandCompany.RowId;
        var gcFree = Svc.GameConfig.TryGet(UiConfigOption.PvPFrontlinesGCFree, out uint free) ? free.ToString() : "?";
        Svc.Log.Information(
            $"[{ModuleInternalName}] 鳥瞰圖：本場（{territory}，{map}）{timing}；自己 Battalion {selfBattalion?.ToString() ?? "?"}、起始值 {battalionBase?.ToString() ?? "?"}（我方 {FrontlineObjectiveTracker.TeamName(selfTeam)}）；"
            + $"其他玩家 {players.Count} 人，Battalion 分布 {string.Join(" ", byBattalion.Select(kv => $"{kv.Key}:{kv.Value}"))}，{flagCheck}；"
            + $"各隊 黑渦團 {counts[0]}・雙蛇黨 {counts[1]}・不滅隊 {counts[2]}・不明 {counts[3]}；分數 {string.Join("/", scoreCopy)}（勝利 {(winScore > 0 ? winScore.ToString() : $"{FrontlineObjectiveTracker.DefaultWinScore(map)}（預設）")}），領先 {(leaders.Count > 0 ? string.Join("、", leaders) : "無")}；"
            + $"範圍 X {viewArea.Min.X:0}～{viewArea.Max.X:0}、Z {viewArea.Min.Y:0}～{viewArea.Max.Y:0}（擴大過：{(viewArea.Grown ? "是" : "否")}）；倍率 領先敵隊 {Config.LeaderEnemyScale:0.##}、中立 {Config.NeutralObjectiveScale:0.##}；"
            + $"大國防聯軍 {gc}、前線不限國防聯軍設定 {gcFree}；敵人密度霧 {(Config.ShowEnemyFog ? $"開，算進 {fog.EnemyCount} 名敵人（黑渦團 {fog.CountOf(0)}・雙蛇黨 {fog.CountOf(1)}・不滅隊 {fog.CountOf(2)}・不明 {fog.CountOf(3)}）" : "關")}；"
            + $"威脅外框 {(ThreatOn ? (ThreatTable is { } tt ? $"開（近 {FrontlineThreat.WindowDays} 天 {tt.Matches} 場紀錄），附近敵人 3 圈 {threatCounts[3]}・2 圈 {threatCounts[2]}・1 圈 {threatCounts[1]}・無 {threatCounts[0]}" : "開，紀錄還沒讀好") : "關")}；"
            + $"物件表 最近一次 {lastScan.Describe()}，累計 {totalScan.Describe()}。");
    }
}
