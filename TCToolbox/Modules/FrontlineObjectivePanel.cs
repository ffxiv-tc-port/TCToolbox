using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Plugin.Ipc;
using TCToolbox.Core;
using TcUiKit;

namespace TCToolbox.Modules;

/// <summary>
/// 紛爭前線目標面板：把 BossModReborn 轉發的 DirectorUpdate 整理成目標清單（預告倒數、可契約、已占領、剩餘點數、冰 HP、即將失效），附距離、方向與俯視小圖（含照隊伍上色的玩家位置）。
/// </summary>
/// <remarks>
/// 🔴 PvP 只顯示、零自動化：不選目標、不移動、不施放。
/// 刻意不自己掛 ActorControl hook：委派參數個數跟 CS 世代綁定，全艦隊只留 BMR 一處，跳世代時才不會漏改一份而傳錯參數。
/// 狀態語意全在 <see cref="FrontlineObjectiveTracker"/>（純類別，離線探針直接重放錄影驗）。
/// </remarks>
public sealed partial class FrontlineObjectivePanel : TcModule
{
    public const string ModuleInternalName = "FrontlineObjectivePanel";

    private const string BmrInternalName = "BossModReborn";
    private const string IpcName = "BossMod.WorldState.DirectorUpdate";

    public override string InternalName => ModuleInternalName;
    public override string DisplayName => "前線目標面板";

    public override string Description =>
        "紛爭前線（塵封秘岩、榮譽野、昂薩哈凱爾、周邊遺跡群）的目標清單：快要可用的倒數、可契約、已占領與即將失效、石文剩餘點數、冰的 HP，附距離、方向與俯視小圖；小圖上照隊伍顏色畫出所有玩家，分數領先的敵隊與中立的目標畫大一點，附近敵人聚集的地方照陣營顏色用霧標出（人越多越濃）。"
        + "資料由 BossModReborn 轉發（需要它載入）。只顯示，不選目標、不移動、不施放。";

    public override ModuleCategory Category => ModuleCategory.Combat;

    /// <summary>只畫一扇唯讀面板，開著不按也不會改變任何遊戲行為。</summary>
    public override bool IsManualTrigger => true;

    public override bool HasConfigUI => true;

    private static readonly Vector4 UnknownColor = new(0.68f, 0.68f, 0.68f, 1f);
    private static readonly Vector4 UpcomingColor = new(1f, 0.92f, 0.55f, 1f);
    private static readonly Vector4 AvailableColor = new(0.55f, 0.95f, 0.55f, 1f);
    private static readonly Vector4 ActiveColor = new(1f, 0.65f, 0.25f, 1f);
    private static readonly Vector4 EndedColor = new(0.55f, 0.55f, 0.55f, 1f);

    // 前線三隊的慣用色：黑渦團紅、雙蛇黨黃、不滅隊藍。
    private static readonly Vector4[] TeamColors =
    [
        new(0.95f, 0.35f, 0.35f, 1f),
        new(0.95f, 0.85f, 0.30f, 1f),
        new(0.40f, 0.65f, 1f, 1f),
    ];

    /// <summary>淡色（可能有／預告）的透明度；實色＝1。</summary>
    private const float PossibleAlpha = 0.5f;

    // 🔒 tracker 只在持有 gate 時碰；IPC 回呼與 Draw 目前都在主執行緒，鎖是防日後 BMR 改從別的執行緒送。鎖內不呼叫 ImGui。
    private readonly object gate = new();
    private readonly FrontlineObjectiveTracker tracker = new();
    private readonly FrontlineSnapshotCache rowCache = new();
    private readonly Dictionary<(string Name, int Rank), string> rowLabels = [];
    private ICallGateSubscriber<uint, uint, uint, uint, uint, uint, object>? subscriber;

    private static FrontlineObjectivePanelConfig Config => Plugin.Instance.Config.FrontlineObjectivePanel;

    private bool windowOpen = true;
    private bool previewOutside;
    private uint lastSeenTerritory = uint.MaxValue;

    private bool? bmrLoaded;
    private long bmrCheckedAt = ElapsedGate.Never;
    private bool loggedFirstEvent;
    private bool loggedForeign;

    private static double Now => Environment.TickCount64 / 1000.0;

    protected override void OnEnable()
    {
        lock (gate)
            tracker.Reset(Svc.ClientState.TerritoryType);
        loggedFirstEvent = false;
        loggedForeign = false;
        lastSeenTerritory = uint.MaxValue;
        ResetMatchView();
        subscriber = Svc.PluginInterface.GetIpcSubscriber<uint, uint, uint, uint, uint, uint, object>(IpcName);
        subscriber.Subscribe(OnDirectorUpdate);
        Svc.PluginInterface.UiBuilder.Draw += DrawWindow;
    }

    protected override void OnDisable()
    {
        Svc.PluginInterface.UiBuilder.Draw -= DrawWindow;
        subscriber?.Unsubscribe(OnDirectorUpdate);
        subscriber = null;
        lock (gate)
            tracker.Reset(0);
        previewOutside = false;
    }

    /// <summary>BMR 在執行它自己那一幀的 ops 時同步呼叫進來。</summary>
    /// <remarks>🔴 不得擲例外：Dalamud 的 SendMessage 會把例外丟回 BMR 並跳過其他訂閱者。</remarks>
    private void OnDirectorUpdate(uint directorId, uint updateId, uint p1, uint p2, uint p3, uint p4)
    {
        try
        {
            var territory = (uint)Svc.ClientState.TerritoryType;
            bool first;
            lock (gate)
            {
                if (tracker.Territory != territory)
                    tracker.Reset(territory);
                first = tracker.Feed(Now, directorId, updateId, p1, p2, p3, p4) && tracker.EventCount == 1;
            }

            if (first && !loggedFirstEvent)
            {
                loggedFirstEvent = true;
                Svc.Log.Information($"[{ModuleInternalName}] 收到本區（{territory}）第一筆前線目標事件，面板開始有資料。");
            }
        }
        catch (Exception ex)
        {
            if (Throttle.Pass($"{ModuleInternalName}-Feed", 60_000))
                Svc.Log.Information($"[{ModuleInternalName}] 處理 DirectorUpdate 時發生例外，已略過：{ex}");
        }
    }

    public override void DrawConfig()
    {
        if (ImGui.Button(previewOutside ? "關閉面板預覽" : "在前線外也打開面板（預覽）"))
            previewOutside = !previewOutside;
        var showPlayers = Config.ShowPlayers;
        if (ImGui.Checkbox("俯視小圖上畫出其他玩家", ref showPlayers))
        {
            Config.ShowPlayers = showPlayers;
            Plugin.Instance.Config.Save();
        }

        UiHelperTooltip("照隊伍顏色（黑渦團紅、雙蛇黨黃、不滅隊藍）畫出其他玩家，自己是白色箭頭；位置每 0.25 秒更新一次。\n只畫得到遊戲有載入的玩家。");
        DrawFogCheckbox();
        DrawThreatCheckbox();
        HelpText.Fold(ThreatHelp, sameLine: true);
        DrawScaleSlider("領先敵隊放大", Config.LeaderEnemyScale, v => Config.LeaderEnemyScale = v,
            "分數領先的敵隊，玩家點放大的倍率；自己隊單獨領先時不放大。");
        DrawScaleSlider("中立目標放大", Config.NeutralObjectiveScale, v => Config.NeutralObjectiveScale = v,
            "還沒有隊伍擁有、現在能拿的目標（石文與據點的「中立」、敖包的「可契約」）放大的倍率。");
        HelpText.Fold(
            "進入紛爭前線時面板會自己打開；關掉後下次進場再打開。"
            + "\n" + "需要 BossModReborn 載入；只顯示，不選目標、不移動、不施放。");
    }

    private static void DrawScaleSlider(string label, float value, Action<float> set, string tooltip)
    {
        ImGui.SetNextItemWidth(UiScale.Px(160));
        if (ImGui.SliderFloat(label, ref value, 1f, 2.5f, "%.1f 倍"))
            set(Math.Clamp(value, 1f, 2.5f));
        if (ImGui.IsItemDeactivatedAfterEdit())
            Plugin.Instance.Config.Save();
        UiHelperTooltip(tooltip);
    }

    private bool? BmrLoaded()
    {
        var now = Environment.TickCount64;
        if (ElapsedGate.Due(now, bmrCheckedAt, 1000))
        {
            bmrCheckedAt = now;
            bmrLoaded = PluginPresence.IsLoaded(BmrInternalName);
        }

        return bmrLoaded;
    }

    private void DrawWindow()
    {
        if (!Svc.ClientState.IsLoggedIn)
            return;

        var territory = (uint)Svc.ClientState.TerritoryType;
        if (territory != lastSeenTerritory)
        {
            lastSeenTerritory = territory;
            loggedFirstEvent = false;
            loggedForeign = false;
            ResetMatchView();
            if (FrontlineObjectiveTracker.MapOf(territory) != FrontlineMap.None)
            {
                windowOpen = true;
                // 上一場的紀錄在離場前才寫好，進下一場時重讀才算得進去。
                if (ThreatOn)
                    Plugin.Instance.FrontlineThreat.RequestReload("前線目標面板");
            }
        }

        var inFrontline = FrontlineObjectiveTracker.MapOf(territory) != FrontlineMap.None;
        if (!(inFrontline && windowOpen) && !previewOutside)
            return;

        // 先在鎖內抄完要畫的東西，鎖外才碰 ImGui。
        List<FrontlineObjectiveView> rows;
        FrontlineMap map;
        int events, foreign;
        uint lastForeign;
        bool sawStart;
        double? measuredExpire;
        (Vector2 Min, Vector2 Max)? bounds;
        int winScore;
        var now = Now;
        lock (gate)
        {
            if (tracker.Territory != territory)
                tracker.Reset(territory);
            rows = rowCache.Get(tracker, now);
            map = tracker.Map;
            events = tracker.EventCount;
            foreign = tracker.ForeignDirectorCount;
            lastForeign = tracker.LastForeignDirector;
            sawStart = tracker.SawMatchStart;
            measuredExpire = tracker.MeasuredOvooExpireSeconds;
            // 只有 EnsureViewArea 要重設範圍時才用得到；MapBounds 每次呼叫都會配置。
            bounds = events > 0 && viewMap != map ? tracker.MapBounds() : null;
            tracker.Scores.CopyTo(scoreCopy);
            winScore = tracker.WinScore;
        }

        if (map != FrontlineMap.None && events == 0 && foreign >= 20 && !loggedForeign)
        {
            loggedForeign = true;
            Svc.Log.Information($"[{ModuleInternalName}] 本區（{territory}）收到 {foreign} 筆 director 0x{lastForeign:X8} 的事件但沒有一筆對得上本圖，面板無資料（可能改版換了 director id）。");
        }

        // 玩家位置每幀現取、只抄值。
        var player = Svc.Objects.LocalPlayer;
        Vector2? playerPos = player is null ? null : new Vector2(player.Position.X, player.Position.Z);
        var playerRot = player?.Rotation ?? 0f;

        ImGui.SetNextWindowSize(UiScale.Px(460, 360), ImGuiCond.FirstUseEver);
        var open = true;
        if (ImGui.Begin($"{DisplayName}###TCToolboxFrontlineObjectives", ref open))
        {
            DrawHeader(map, events, foreign, sawStart, measuredExpire);
            // 刻意不列：連一筆事件都沒有時列出的全是「?」，只會淹掉「無資料」那句。
            // 圖在清單上方、清單在剩下的空間自己捲動：標頭固定一列，圖的上緣才不隨清單行數移動。
            if (map != FrontlineMap.None && events > 0)
            {
                EnsureViewArea(map, bounds);
                DrawMapToggles();
                if (Config.ShowMap)
                    DrawMiniMap(rows, playerPos, playerRot, territory, map, winScore);

                var listHeight = MathF.Max(ImGui.GetContentRegionAvail().Y, ImGui.GetTextLineHeightWithSpacing() * 4);
                // 不用 ImRaii：它的結束物件是裝箱的 struct，每幀配置；EndChild 與 BeginChild 的結果無關、一律呼叫。
                var listVisible = ImGui.BeginChild("##frontlineObjectiveList", new Vector2(0, listHeight));
                try
                {
                    if (listVisible)
                        DrawRows(rows, playerPos);
                }
                finally
                {
                    ImGui.EndChild();
                }
            }
        }

        ImGui.End();
        if (!open)
        {
            windowOpen = false;
            previewOutside = false;
        }
    }

    private void DrawHeader(FrontlineMap map, int events, int foreign, bool sawStart, double? measuredExpire)
    {
        var mapName = map switch
        {
            FrontlineMap.SealRock => "塵封秘岩（爭奪戰）",
            FrontlineMap.FieldsOfGlory => "榮譽野（碎冰戰）",
            FrontlineMap.OnsalHakair => "昂薩哈凱爾（競爭戰）",
            FrontlineMap.Secure => "周邊遺跡群（陣地戰）",
            _ => "不在紛爭前線",
        };
        ImGui.TextUnformatted(mapName);

        if (map == FrontlineMap.None)
        {
            ImGui.TextColored(UnknownColor, "無資料");
            UiHelperTooltip("目前不在支援的紛爭前線地圖；進場後才會有資料。");
            return;
        }

        if (events == 0)
        {
            ImGui.SameLine();
            ImGui.TextColored(UnknownColor, "無資料");
            var bmr = BmrLoaded();
            var why = bmr switch
            {
                false => "BossModReborn 沒有載入；本面板的資料由它轉發。",
                null => "問不到插件清單，不確定 BossModReborn 有沒有載入。",
                _ => "還沒收到這場的目標事件：剛進場還沒開打、BossModReborn 版本太舊還沒有這個介面，或它攔遊戲事件的 hook 沒裝成（看它的降級通知）。",
            };
            if (foreign > 0)
                why += $"\n另外收到 {foreign} 筆對不上本圖的事件（可能改版換了編號）。";
            UiHelperTooltip(why);
            return;
        }

        if (!sawStart)
        {
            ImGui.SameLine();
            ImGui.TextColored(UnknownColor, "（中途載入）");
            UiHelperTooltip("比賽開始後才開始收資料：載入前發生的事看不到，那些目標在列上顯示「?」，等它們下一次有動靜就會補上。");
        }

        if (map == FrontlineMap.OnsalHakair)
        {
            ImGui.SameLine();
            // 分兩支呼叫：三元運算式會先把插值組成 string；直接傳給 ImGui 才走它的免配置插值。
            if (measuredExpire is { } m)
                ImGui.TextDisabled($"失效 {m:0.0} 秒（實測）");
            else
                ImGui.TextDisabled("失效約 30 秒（未實測）");
            UiHelperTooltip("敖包占領後多久失效，資料裡沒有；先用觀察值 30 秒，本場量到一次「占領→失效」就改用實測值。");
        }
        else if (map == FrontlineMap.Secure)
        {
            ImGui.SameLine();
            ImGui.TextColored(UnknownColor, "只有據點擁有者");
            UiHelperTooltip("周邊遺跡群目前只解出據點占領與失去；占領進度、無人機、截擊系統尚未支援。");
        }

        if (map == FrontlineMap.FieldsOfGlory)
        {
            ImGui.SameLine();
            var showIdle = Config.ShowIdle;
            if (ImGui.Checkbox("顯示待機中的冰", ref showIdle))
            {
                Config.ShowIdle = showIdle;
                Plugin.Instance.Config.Save();
            }
        }
    }

    private void DrawRows(List<FrontlineObjectiveView> rows, Vector2? playerPos)
    {
        var idle = 0;
        if (ImGui.BeginTable("##frontlineObjectives", 4, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingFixedFit))
        {
            try
            {
                ImGui.TableSetupColumn("目標", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("狀態");
                ImGui.TableSetupColumn("進度");
                ImGui.TableSetupColumn("距離");
                ImGui.TableHeadersRow();
                var showIdle = Config.ShowIdle;
                foreach (var v in rows)
                {
                    if (v.Phase == FrontlineObjectivePhase.Idle && !showIdle)
                    {
                        idle++;
                        continue;
                    }

                    DrawRow(v, playerPos);
                }
            }
            finally
            {
                ImGui.EndTable();
            }
        }

        if (idle > 0)
            ImGui.TextDisabled($"另有 {idle} 個待機中（未顯示）");
    }

    private void DrawRow(FrontlineObjectiveView v, Vector2? playerPos)
    {
        var color = WithAlpha(PhaseColor(v), v.Confirmed ? 1f : PossibleAlpha);
        ImGui.TableNextRow();

        ImGui.TableNextColumn();
        ImGui.TextColored(v.Phase == FrontlineObjectivePhase.Unknown ? UnknownColor : WithAlpha(Vector4.One, v.Confirmed ? 1f : PossibleAlpha), RowLabel(v));
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            TcUi.Tooltip(v.Estimated ? v.Detail + "\n倒數是推估值。" : v.Detail);

        ImGui.TableNextColumn();
        ImGui.TextColored(color, v.Status);

        ImGui.TableNextColumn();
        var barWidth = UiScale.Px(120);
        if (v.ProgressUnknown)
        {
            ImGui.TextColored(UnknownColor, "?");
        }
        else if (v.Fraction is { } f)
        {
            // 進度文字直接交給 ImGui 的插值（不先組成 string）；顏色不經 ImRaii.PushColor（每次 new 一個物件）。
            var fraction = Math.Clamp(f, 0f, 1f);
            var size = new Vector2(barWidth, 0);
            ImGui.PushStyleColor(ImGuiCol.PlotHistogram, color);
            try
            {
                if (v.SecondsLeft is not { } s)
                    ImGui.ProgressBar(fraction, size, $"{f * 100:0}%");
                else if (v.Estimated)
                    ImGui.ProgressBar(fraction, size, $"約 {s:0} 秒");
                else
                    ImGui.ProgressBar(fraction, size, $"{s:0} 秒");
            }
            finally
            {
                ImGui.PopStyleColor();
            }
        }
        else if (v.SecondsLeft is { } s)
        {
            ImGui.TextColored(color, $"{s:0} 秒");
        }
        else
        {
            ImGui.TextDisabled("—");
        }

        ImGui.TableNextColumn();
        if (v.Position is { } pos && playerPos is { } me)
        {
            var delta = pos - me;
            DrawArrow(delta, UiScale.Px(7));
            ImGui.SameLine();
            ImGui.TextUnformatted($"{delta.Length():0} 米");
        }
        else
        {
            ImGui.TextColored(UnknownColor, "?");
            UiHelperTooltip(v.Position == null ? "這個目標的座標還沒驗過，不顯示距離。" : "讀不到自己的位置。");
        }
    }

    /// <summary>列上的「名稱［等級］」；同一組名稱與等級只組一次字串（每場換區時清空）。</summary>
    private string RowLabel(FrontlineObjectiveView v)
    {
        if (v.Rank < 0)
            return v.Name;
        if (!rowLabels.TryGetValue((v.Name, v.Rank), out var label))
        {
            label = v.Name + $"［{FrontlineObjectiveTracker.RankName(v.Rank)}］";
            rowLabels[(v.Name, v.Rank)] = label;
        }

        return label;
    }

    /// <summary>在目前游標處畫一個北朝上的方向箭頭（世界 X＝右、Z＝下，與遊戲地圖同向）。</summary>
    private static void DrawArrow(Vector2 worldDelta, float radius)
    {
        var start = ImGui.GetCursorScreenPos();
        var center = start + new Vector2(radius, ImGui.GetTextLineHeight() * 0.5f);
        var dl = ImGui.GetWindowDrawList();
        var outline = ImGui.GetColorU32(new Vector4(0f, 0f, 0f, 0.85f));
        var body = ImGui.GetColorU32(Vector4.One);
        if (worldDelta.LengthSquared() < 1f)
        {
            dl.AddCircleFilled(center, radius * 0.4f, body);
        }
        else
        {
            var d = Vector2.Normalize(worldDelta);
            var n = new Vector2(-d.Y, d.X);
            var tip = center + (d * radius);
            var a = center - (d * radius * 0.6f) + (n * radius * 0.6f);
            var b = center - (d * radius * 0.6f) - (n * radius * 0.6f);
            dl.AddTriangleFilled(tip, a, b, body);
            dl.AddTriangle(tip, a, b, outline, 1f);
        }

        ImGui.Dummy(new Vector2(radius * 2, ImGui.GetTextLineHeight()));
    }

    /// <summary>一個目標的圖示：外框＋進度環（從正上方順時針，長度＝剩餘比例）＋實心點；淡色＝預告或推估中。</summary>
    private static void DrawObjectiveMarker(ImDrawListPtr dl, Vector2 s, float radius, FrontlineObjectiveView v, uint outline)
    {
        var alpha = v.Confirmed ? 1f : PossibleAlpha;
        var col = ImGui.GetColorU32(WithAlpha(PhaseColor(v), alpha));
        dl.AddCircle(s, radius + 1f, outline, 0, 3f);
        if (v.Phase == FrontlineObjectivePhase.Unknown)
        {
            dl.AddCircle(s, radius, ImGui.GetColorU32(UnknownColor), 0, 1.5f);
            return;
        }

        dl.AddCircle(s, radius, ImGui.GetColorU32(WithAlpha(EndedColor, 0.5f)), 0, 2f);
        var f = v.Fraction ?? 1f;
        if (f > 0.01f)
        {
            dl.PathArcTo(s, radius, -MathF.PI / 2, -MathF.PI / 2 + (MathF.Tau * Math.Clamp(f, 0f, 1f)), 24);
            dl.PathStroke(col, ImDrawFlags.None, 2.5f);
        }

        dl.AddCircleFilled(s, radius * 0.45f, col);
    }

    private static Vector4 PhaseColor(FrontlineObjectiveView v)
    {
        if (v.Owner is >= 0 and <= 2)
            return TeamColors[v.Owner];
        return v.Phase switch
        {
            FrontlineObjectivePhase.Upcoming => UpcomingColor,
            FrontlineObjectivePhase.Available => AvailableColor,
            FrontlineObjectivePhase.Active => ActiveColor,
            FrontlineObjectivePhase.Ended => EndedColor,
            FrontlineObjectivePhase.Idle => EndedColor,
            _ => UnknownColor,
        };
    }

    private static Vector4 WithAlpha(Vector4 c, float a) => new(c.X, c.Y, c.Z, c.W * a);

    private static void UiHelperTooltip(string text)
    {
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            TcUi.Tooltip(text);
    }
}
