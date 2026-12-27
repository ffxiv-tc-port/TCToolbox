using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Plugin.Services;
using TCToolbox.Core;
using TcUiKit;

namespace TCToolbox.Modules;

/// <summary>
/// 原生視窗快捷列：在遊戲原生視窗外側貼一排 ImGui 小按鈕，把常用插件的開關與快捷動作放在手邊。
/// </summary>
/// <remarks>
/// 🔴 只畫 ImGui：不注入原生節點、不按原生按鈕、不送 callback、不 hook、不加特徵碼。
/// 🔴 原生視窗每幀依名稱重取、同一幀讀完座標就丟，不存指標。
/// 按鈕只記下按了什麼，指令與 IPC 在下一次 <c>Framework.Update</c> 才做（重新檢查一遍）；Draw 只讀輪詢快照。
/// 指令型按鈕只送白名單裡、而且有插件註冊的指令；<c>/li</c> 空參數一律擋下（見 <see cref="NativeShortcutRules"/>）。
/// </remarks>
public sealed unsafe partial class NativeShortcutDock : TcModule
{
    public override string InternalName => "NativeShortcutDock";

    public override string DisplayName => "原生視窗快捷列";

    public override string Description =>
        "在遊戲原生視窗外側貼一排快捷鈕：任務搜尋器下方「AutoDuty 跑選中的副本」與「開 AutoDuty」；" +
        "宇宙探索畫面旁「ICE 開始／停止」與自訂的「執行腳本」（機甲行動期間整條不出現）；" +
        "製作筆記下方「Artisan」，製作清單跑著時多一顆「停止清單」；" +
        "市場布告板旁「巡檢」（只開關 Marketbuddy 巡檢視窗，不會自動開始）與「Marketbuddy」；" +
        "地圖旁「寶物地圖小幫手」與「飛到旗標」（vnavmesh；旗標要在目前區域，機甲行動期間不出現；地圖被 Mappy 接管時改貼在 Mappy 視窗旁）；" +
        "傳送清單旁「換 World」（開「換 World 與副本區」面板）與「回自宅」（請 Lifestream 帶你回個人房屋）。" +
        "每條尾端有「全停」（等同 /tcstopall）。每扇視窗可以各自關掉、改擺放位置；只送指令或插件間呼叫，不會替你按原生按鈕。";

    public override ModuleCategory Category => ModuleCategory.Misc;

    /// <summary>只畫按鈕；不去按，遊戲行為完全不變。</summary>
    public override bool IsManualTrigger => true;

    public override bool HasConfigUI => true;

    private const ImGuiWindowFlags DockFlags =
        ImGuiWindowFlags.NoDecoration | ImGuiWindowFlags.NoSavedSettings | ImGuiWindowFlags.NoFocusOnAppearing |
        ImGuiWindowFlags.NoNav | ImGuiWindowFlags.AlwaysAutoResize;

    /// <summary>狀態輪詢間隔（毫秒）。只問「上一幀有畫出來」的快捷列要用的東西。</summary>
    private const long PollIntervalMs = 250;

    private const float DimAlpha = 0.55f;

    private const string StopAllTooltip =
        "全停：等同 /tcstopall，把所有會自己動的插件一次叫停（AutoDuty、ICE、Artisan、AutoRetainer、vnavmesh……）。\n" +
        "結果照「全艦隊急停」模組的設定印在聊天欄。";

    private static readonly string[] PlacementLabels = ["下方", "上方", "右側", "左側"];

    private static NativeShortcutDockConfig Config => Plugin.Instance.Config.NativeShortcutDock;

    private enum DockWindow
    {
        ContentsFinder = 0,
        CosmicHud = 1,
        RecipeNote = 2,
        ItemSearch = 3,
        AreaMap = 4,
        Teleport = 5,
    }

    private const int WindowCount = 6;

    /// <summary>按鈕按下去之後要做的事（下一次 Update 才做）。</summary>
    private enum DockAction
    {
        None = 0,
        Command = 1,
        StopAll = 2,
        AutoDutyRun = 3,
        IceStart = 4,
        IceStop = 5,
        OpenWorldTravel = 6,
        FlyToFlag = 7,
        TeleportHome = 8,
    }

    /// <param name="Window">哪一條快捷列。</param>
    /// <param name="Button">按鈕上的字（寫進紀錄）。</param>
    /// <param name="Action">要做什麼。</param>
    /// <param name="Command">指令型按鈕要送的整行指令。</param>
    /// <param name="AllowedVerbs">那顆按鈕允許的指令字（執行前用即時指令表再檢查一次）。</param>
    /// <param name="Id">動作自己的參數（AutoDuty＝按下時顯示的副本 CFC 列號）。</param>
    private readonly record struct PendingPress(
        DockWindow Window, string Button, DockAction Action, string Command, string[] AllowedVerbs, uint Id);

    // ── 以下欄位只在遊戲主執行緒讀寫（UiBuilder.Draw 與 Framework.Update）──

    private PendingPress? pending;

    private long lastPollAt;

    /// <summary>上一幀原生視窗開著（不論快捷列有沒有畫出來；被機甲藏起來時也要繼續輪詢才知道何時恢復）。</summary>
    private readonly bool[] anchorSeenLastFrame = new bool[WindowCount];

    private readonly bool[] hoveredLastFrame = new bool[WindowCount];

    private readonly Vector2[] lastDockSize = new Vector2[WindowCount];

    /// <summary>這次啟用之後已經寫過「第一次顯示」診斷的快捷列。</summary>
    private readonly bool[] announced = new bool[WindowCount];

    /// <summary>上一輪輪詢時有插件註冊的指令字（指令型按鈕在 Draw 裡查這份，不每幀複製 Dalamud 的指令表）。</summary>
    private readonly HashSet<string> registeredVerbs = new(StringComparer.Ordinal);

    private bool verbsPolled;

    /// <summary>方法群組轉委派每次都配置一個物件；指令型按鈕每幀都要傳，所以只建一次。</summary>
    private Func<string, bool>? isVerbRegistered;

    /// <summary>停用原因（只由檢查結果與指令決定）；同一組沿用同一個字串，不每幀重組。</summary>
    private readonly Dictionary<(ShortcutCommandCheck Check, string Command), string> blockerTexts = new();

    protected override void OnEnable()
    {
        ResetState();
        Svc.Framework.Update += OnUpdate;
        Svc.PluginInterface.UiBuilder.Draw += OnDraw;
    }

    protected override void OnDisable()
    {
        Svc.PluginInterface.UiBuilder.Draw -= OnDraw;
        Svc.Framework.Update -= OnUpdate;
        ResetState();
    }

    private void ResetState()
    {
        pending = null;
        lastPollAt = 0;
        Array.Clear(anchorSeenLastFrame);
        Array.Clear(hoveredLastFrame);
        Array.Clear(lastDockSize);
        Array.Clear(announced);
        registeredVerbs.Clear();
        verbsPolled = false;
        ResetContentsFinder();
        ResetIce();
        ResetFlyToFlag();
        artisanListRunning = null;
        mapAnchorKind = MapAnchorKind.Unknown;
    }

    private static string Title(DockWindow window) => window switch
    {
        DockWindow.ContentsFinder => "任務搜尋器",
        DockWindow.CosmicHud => "宇宙探索",
        DockWindow.RecipeNote => "製作筆記",
        DockWindow.ItemSearch => "市場布告板",
        DockWindow.AreaMap => "地圖",
        DockWindow.Teleport => "傳送",
        _ => "?",
    };

    private static string AddonName(DockWindow window) => window switch
    {
        DockWindow.ContentsFinder => "ContentsFinder",
        DockWindow.CosmicHud => "WKSHud",
        DockWindow.RecipeNote => "RecipeNote",
        DockWindow.ItemSearch => "ItemSearch",
        DockWindow.AreaMap => "AreaMap",
        DockWindow.Teleport => "Teleport",
        _ => string.Empty,
    };

    private static DockAnchorConfig AnchorConfig(DockWindow window) => window switch
    {
        DockWindow.CosmicHud => Config.CosmicHud,
        DockWindow.RecipeNote => Config.RecipeNote,
        DockWindow.ItemSearch => Config.ItemSearch,
        DockWindow.AreaMap => Config.AreaMap,
        DockWindow.Teleport => Config.Teleport,
        _ => Config.ContentsFinder,
    };

    private static string WindowId(DockWindow window) => window switch
    {
        DockWindow.ContentsFinder => "###TCToolboxDock-ContentsFinder",
        DockWindow.CosmicHud => "###TCToolboxDock-CosmicHud",
        DockWindow.RecipeNote => "###TCToolboxDock-RecipeNote",
        DockWindow.ItemSearch => "###TCToolboxDock-ItemSearch",
        DockWindow.AreaMap => "###TCToolboxDock-AreaMap",
        DockWindow.Teleport => "###TCToolboxDock-Teleport",
        _ => "###TCToolboxDock-Unknown",
    };

    // ── 繪製 ─────────────────────────────────────────────────────────────

    private void OnDraw()
    {
        for (var i = 0; i < WindowCount; i++)
        {
            var window = (DockWindow)i;
            try
            {
                DrawDock(window);
            }
            catch (Exception ex)
            {
                anchorSeenLastFrame[i] = false;
                if (Throttle.Pass($"{InternalName}-Draw-{i}", 10_000))
                    Svc.Log.Error(ex, $"[{InternalName}] 畫「{Title(window)}」快捷列時發生例外");
            }
        }
    }

    private void DrawDock(DockWindow window)
    {
        var i = (int)window;
        anchorSeenLastFrame[i] = false;

        var cfg = AnchorConfig(window);
        if (!cfg.Enabled) return;
        if (!TryGetAnchor(window, out var anchorPos, out var anchorSize)) return;

        anchorSeenLastFrame[i] = true;
        if (!ShouldShow(window)) return;

        var display = ImGui.GetIO().DisplaySize;
        var dockPos = NativeShortcutRules.ComputeDockPosition(
            cfg.Placement, anchorPos, anchorSize, lastDockSize[i], cfg.Shift, cfg.Gap, display);

        ImGui.SetNextWindowPos(dockPos, ImGuiCond.Always);
        // 不用 ImRaii：每次都 new 一個物件；彈出與否看推入當下存的 dimmed，在 End 之後彈（與原本 using 的順序相同）。
        var dimmed = Config.DimWhenNotHovered && !hoveredLastFrame[i];
        if (dimmed) ImGui.PushStyleVar(ImGuiStyleVar.Alpha, DimAlpha);
        try
        {
            var began = ImGui.Begin(WindowId(window), DockFlags);
            try
            {
                if (!began) return;

                lastDockSize[i] = ImGui.GetWindowSize();
                hoveredLastFrame[i] = ImGui.IsWindowHovered(ImGuiHoveredFlags.ChildWindows);

                DrawButtons(window);

                if (Config.ShowStopAll)
                {
                    ImGui.SameLine();
                    DrawStopAll(window);
                }

                AnnounceFirstShow(window, cfg, anchorPos, anchorSize, dockPos);
            }
            finally
            {
                ImGui.End();
            }
        }
        finally
        {
            if (dimmed) ImGui.PopStyleVar();
        }
    }

    /// <summary>取原生視窗這一幀的螢幕位置與大小；沒開、沒載完或整個在畫面外（被別的插件移走）回 <see langword="false"/>。</summary>
    private bool TryGetAnchor(DockWindow window, out Vector2 pos, out Vector2 size)
    {
        pos = default;
        size = default;

        var addon = UiHelper.GetAddon(AddonName(window));
        if (!UiHelper.IsReady(addon)) return false;

        var root = addon->RootNode;
        if (root == null) return false;

        // 用根節點的位置而不是 addon->X：別的插件把視窗移到畫面外時改的是根節點。
        pos = new Vector2(root->X, root->Y);
        size = new Vector2(addon->GetScaledWidth(true), addon->GetScaledHeight(true));
        var onScreen = NativeShortcutRules.IsOnScreen(pos, size, ImGui.GetIO().DisplaySize);
        return window == DockWindow.AreaMap ? ResolveMapAnchor(onScreen, ref pos, ref size) : onScreen;
    }

    /// <summary>原生視窗開著之外，這條快捷列還要不要畫（例：機甲行動期間不畫 ICE 那條）。</summary>
    private bool ShouldShow(DockWindow window) => window switch
    {
        DockWindow.CosmicHud => !iceHiddenForMecha,
        _ => true,
    };

    private void DrawButtons(DockWindow window)
    {
        switch (window)
        {
            case DockWindow.ContentsFinder:
                DrawContentsFinderButtons();
                break;
            case DockWindow.CosmicHud:
                DrawIceButtons();
                break;
            case DockWindow.RecipeNote:
                DrawArtisanButtons();
                break;
            case DockWindow.ItemSearch:
                DrawMarketbuddyButtons();
                break;
            case DockWindow.AreaMap:
                DrawMapButtons();
                break;
            case DockWindow.Teleport:
                DrawTeleportButtons();
                break;
        }
    }

    private void DrawStopAll(DockWindow window)
    {
        // 不用 ImRaii.PushColor：每次都 new 一個物件。
        ImGui.PushStyleColor(ImGuiCol.Button, new Vector4(0.55f, 0.16f, 0.16f, 1f));
        ImGui.PushStyleColor(ImGuiCol.ButtonHovered, new Vector4(0.72f, 0.22f, 0.22f, 1f));
        try
        {
            if (ImGui.Button("全停"))
                Press(window, "全停", DockAction.StopAll);
        }
        finally
        {
            ImGui.PopStyleColor(2);
        }

        if (ImGui.IsItemHovered()) TcUi.Tooltip(StopAllTooltip);
    }

    /// <summary>畫一顆停用時也看得到原因的按鈕；回傳「這一幀被按下而且可以按」。</summary>
    /// <param name="command">非 null＝說明後面接「（送出 指令）」；滑鼠移上時才組字串。</param>
    private static bool DockButton(string label, string? blocker, string tooltip, string? command = null)
    {
        bool clicked;
        // 不用 ImRaii.Disabled：停用時每次配置一個結束物件；EndDisabled 與否看推入當下存的 disabled。
        var disabled = blocker != null;
        if (disabled) ImGui.BeginDisabled();
        try
        {
            clicked = ImGui.Button(label);
        }
        finally
        {
            if (disabled) ImGui.EndDisabled();
        }

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            var text = command == null ? tooltip : $"{tooltip}\n（送出 {command.Trim()}）";
            if (blocker != null) text = $"{text}\n現在不能按：{blocker}";
            if (text.Length > 0) TcUi.Tooltip(text);
        }

        return clicked && blocker == null;
    }

    /// <summary>指令型按鈕：指令不合格或沒有插件註冊時停用並寫出原因。</summary>
    private void CommandButton(DockWindow window, string label, string command, string[] allowedVerbs, string tooltip)
    {
        var check = NativeShortcutRules.CheckCommand(command, allowedVerbs, isVerbRegistered ??= IsVerbRegisteredCached, out var normalized);

        string? blocker = check switch
        {
            ShortcutCommandCheck.Ok => null,
            ShortcutCommandCheck.NotRegistered when !verbsPolled => "正在確認插件有沒有載入…",
            _ => BlockerText(check, command),
        };

        if (DockButton(label, blocker, tooltip, command))
            Press(window, label, DockAction.Command, normalized, allowedVerbs);
    }

    /// <summary><see cref="NativeShortcutRules.Describe"/>（指令字取自 <paramref name="command"/> 去掉前後空白後的第一段），同一組只組一次。</summary>
    private string BlockerText(ShortcutCommandCheck check, string command)
    {
        if (blockerTexts.TryGetValue((check, command), out var text))
            return text;
        NativeShortcutRules.Split(command.Trim(), out var verb, out _);
        text = NativeShortcutRules.Describe(check, verb);
        blockerTexts[(check, command)] = text;
        return text;
    }

    private bool IsVerbRegisteredCached(string verb) => registeredVerbs.Contains(verb);

    private void Press(DockWindow window, string button, DockAction action, string command = "", string[]? allowedVerbs = null, uint id = 0) =>
        pending = new PendingPress(window, button, action, command, allowedVerbs ?? [], id);

    private void AnnounceFirstShow(DockWindow window, DockAnchorConfig cfg, Vector2 anchorPos, Vector2 anchorSize, Vector2 dockPos)
    {
        var i = (int)window;
        if (announced[i] || lastDockSize[i] == Vector2.Zero) return;
        announced[i] = true;

        // 要使用者回報的診斷：「快捷列擺在哪、有沒有疊到別的東西」只能從這一行回推。
        Svc.Log.Information(
            $"[{InternalName}] {Title(window)} 快捷列第一次顯示：原生視窗 ({anchorPos.X:0},{anchorPos.Y:0}) {anchorSize.X:0}×{anchorSize.Y:0}，"
            + $"快捷列 ({dockPos.X:0},{dockPos.Y:0}) {lastDockSize[i].X:0}×{lastDockSize[i].Y:0}，"
            + $"設定 {PlacementLabels[(int)cfg.Placement % PlacementLabels.Length]}／位移 {cfg.Shift:0}／間隔 {cfg.Gap:0}");
    }

    // ── Framework.Update：執行按下的動作、輪詢狀態 ───────────────────────────

    private void OnUpdate(IFramework framework)
    {
        if (pending is { } press)
        {
            pending = null;
            try
            {
                Execute(press);
            }
            catch (Exception ex)
            {
                Svc.Log.Error(ex, $"[{InternalName}] {Title(press.Window)} {press.Button} → 執行時發生例外");
                Svc.Chat.PrintError($"[TC Toolbox] 快捷列「{press.Button}」執行失敗：{ex.Message}");
            }
        }

        var now = Environment.TickCount64;
        if (lastPollAt != 0 && now - lastPollAt < PollIntervalMs) return;
        lastPollAt = now;

        try
        {
            Poll();
        }
        catch (Exception ex)
        {
            if (Throttle.Pass($"{InternalName}-Poll", 60_000))
                Svc.Log.Error(ex, $"[{InternalName}] 輪詢狀態時發生例外（60 秒內只報一次）");
        }
    }

    private void Poll()
    {
        var any = false;
        for (var i = 0; i < WindowCount; i++)
            any |= anchorSeenLastFrame[i];
        if (!any) return;

        RefreshRegisteredVerbs();

        if (anchorSeenLastFrame[(int)DockWindow.ContentsFinder]) PollContentsFinder();
        if (anchorSeenLastFrame[(int)DockWindow.CosmicHud]) PollIce();
        if (anchorSeenLastFrame[(int)DockWindow.RecipeNote]) PollArtisan();
        if (anchorSeenLastFrame[(int)DockWindow.AreaMap]) PollFlyToFlag();
        if (anchorSeenLastFrame[(int)DockWindow.Teleport]) PollTeleport();
    }

    private void RefreshRegisteredVerbs()
    {
        registeredVerbs.Clear();
        var commands = Svc.Commands.Commands;
        foreach (var verb in KnownVerbs)
        {
            if (commands.ContainsKey(verb)) registeredVerbs.Add(verb);
        }

        verbsPolled = true;
    }

    // 不可改回靜態欄位初始式：各 *Verbs 宣告在別的 partial 檔，跨檔初始式的執行順序＝編譯器收檔順序，
    // 先跑到這裡就讀到 null、整個型別初始化失敗。第一次輪詢時型別初始化早已完成，延後組才穩。
    private static string[]? knownVerbs;

    /// <summary>所有按鈕可能送的指令字（輪詢時只查這些）。</summary>
    private static string[] KnownVerbs => knownVerbs ??= BuildKnownVerbs();

    private static string[] BuildKnownVerbs()
    {
        var all = new HashSet<string>(StringComparer.Ordinal);
        all.UnionWith(AutoDutyVerbs);
        all.UnionWith(NativeShortcutRules.ScriptVerbs);
        all.UnionWith(ArtisanVerbs);
        all.UnionWith(MarketbuddyVerbs);
        all.UnionWith(TreasureVerbs);
        all.UnionWith(VnavVerbs);
        return [.. all];
    }

    private void Execute(PendingPress press)
    {
        switch (press.Action)
        {
            case DockAction.Command:
                ExecuteCommand(press);
                break;
            case DockAction.StopAll:
                ExecuteStopAll(press);
                break;
            case DockAction.AutoDutyRun:
                ExecuteAutoDutyRun(press);
                break;
            case DockAction.IceStart:
            case DockAction.IceStop:
                ExecuteIce(press);
                break;
            case DockAction.OpenWorldTravel:
                ExecuteOpenWorldTravel(press);
                break;
            case DockAction.FlyToFlag:
                ExecuteFlyToFlag(press);
                break;
            case DockAction.TeleportHome:
                ExecuteTeleportHome(press);
                break;
        }
    }

    private void ExecuteCommand(PendingPress press)
    {
        var check = NativeShortcutRules.CheckCommand(
            press.Command, press.AllowedVerbs, static verb => Svc.Commands.Commands.ContainsKey(verb), out var normalized);
        if (check != ShortcutCommandCheck.Ok)
        {
            NativeShortcutRules.Split(press.Command, out var verb, out _);
            Fail(press, $"送出 {press.Command}", NativeShortcutRules.Describe(check, verb));
            return;
        }

        if (!Svc.Commands.ProcessCommand(normalized))
        {
            Fail(press, $"送出 {normalized}", "沒有被任何插件接下（指令在送出的瞬間被登出了？）");
            return;
        }

        Log(press, $"送出 {normalized}", "已送出");
    }

    private void ExecuteStopAll(PendingPress press)
    {
        foreach (var module in Plugin.Instance.Modules)
        {
            if (module is not FleetEmergencyStop stop) continue;

            Log(press, "全艦隊急停", "交給全艦隊急停執行");
            stop.Execute($"原生視窗快捷列（{Title(press.Window)}）");
            return;
        }

        Fail(press, "全艦隊急停", "找不到全艦隊急停模組");
    }

    private void Log(PendingPress press, string action, string result) =>
        Svc.Log.Information($"[{InternalName}] {Title(press.Window)} {press.Button} → {action}：{result}");

    /// <summary>失敗：寫一行紀錄，聊天欄用繁中說一次（每按一次只說一次）。</summary>
    private void Fail(PendingPress press, string action, string reason)
    {
        Svc.Log.Information($"[{InternalName}] {Title(press.Window)} {press.Button} → {action}：沒有執行，{reason}");
        Svc.Chat.PrintError($"[TC Toolbox] 快捷列「{press.Button}」沒有執行：{reason}。");
    }

    // ── 設定 ─────────────────────────────────────────────────────────────

    public override void DrawConfig()
    {
        HelpText.Fold(
            "原生視窗打開時，在它外側貼一排小按鈕；視窗關掉就跟著消失。\n" +
            "按鈕只送指令或插件間呼叫，不會替你按原生按鈕；對應的插件沒裝或沒載入時按鈕變灰，滑鼠移上會寫原因。\n" +
            "快捷列會浮在蓋住原生視窗的其他視窗上面，覺得擋路可以把位置移開，或把那扇視窗的快捷列關掉。");

        DrawAnchorConfig("任務搜尋器：AutoDuty 跑選中的副本／開 AutoDuty", Config.ContentsFinder, "cf");
        DrawAnchorConfig("宇宙探索：ICE 開始／停止、執行腳本（機甲行動期間不出現）", Config.CosmicHud, "wks");
        if (Config.CosmicHud.Enabled) DrawIceScriptConfig();
        DrawAnchorConfig("製作筆記：Artisan、停止清單（清單跑著時）", Config.RecipeNote, "recipe");
        DrawAnchorConfig("市場布告板：Marketbuddy 巡檢視窗、Marketbuddy 設定", Config.ItemSearch, "market");
        DrawAnchorConfig("地圖：寶物地圖小幫手（XivTreasureParty）、飛到旗標（vnavmesh）", Config.AreaMap, "map");
        if (Config.AreaMap.Enabled) DrawFlyToFlagConfig();
        DrawAnchorConfig("傳送清單：換 World、回自宅", Config.Teleport, "teleport");

        ImGui.Separator();

        var stopAll = Config.ShowStopAll;
        if (ImGui.Checkbox("每條快捷列尾端加「全停」##dockStopAll", ref stopAll))
        {
            Config.ShowStopAll = stopAll;
            Plugin.Instance.Config.Save();
        }

        HelpText.Fold(StopAllTooltip, sameLine: true);

        var dim = Config.DimWhenNotHovered;
        if (ImGui.Checkbox("滑鼠不在快捷列上時畫成半透明##dockDim", ref dim))
        {
            Config.DimWhenNotHovered = dim;
            Plugin.Instance.Config.Save();
        }
    }

    private static void DrawFlyToFlagConfig()
    {
        using var indent = ImRaii.PushIndent();

        var fly = Config.AreaMapFlyToFlag;
        if (ImGui.Checkbox("地圖旁顯示「飛到旗標」##dockFlyFlag", ref fly))
        {
            Config.AreaMapFlyToFlag = fly;
            Plugin.Instance.Config.Save();
        }

        HelpText.Fold("送出 /vnav flyflag（需要 vnavmesh）。旗標在別的區域、地圖上沒插旗、導航網格還沒載完時按鈕變灰；機甲行動期間不出現。", sameLine: true);
    }

    private static void DrawAnchorConfig(string label, DockAnchorConfig cfg, string id)
    {
        using var pushId = ImRaii.PushId(id);

        var enabled = cfg.Enabled;
        if (ImGui.Checkbox(label, ref enabled))
        {
            cfg.Enabled = enabled;
            Plugin.Instance.Config.Save();
        }

        if (!cfg.Enabled) return;

        using var indent = ImRaii.PushIndent();

        var placement = Math.Clamp((int)cfg.Placement, 0, PlacementLabels.Length - 1);
        ImGui.SetNextItemWidth(UiScale.Px(80f));
        if (ImGui.Combo("##placement", ref placement, PlacementLabels, PlacementLabels.Length))
        {
            cfg.Placement = (DockPlacement)placement;
            Plugin.Instance.Config.Save();
        }

        ImGui.SameLine();
        var shift = cfg.Shift;
        ImGui.SetNextItemWidth(UiScale.Px(90f));
        if (ImGui.DragFloat("位移##shift", ref shift, 1f, -600f, 600f, "%.0f"))
            cfg.Shift = shift;
        if (ImGui.IsItemDeactivatedAfterEdit()) Plugin.Instance.Config.Save();

        ImGui.SameLine();
        var gap = cfg.Gap;
        ImGui.SetNextItemWidth(UiScale.Px(70f));
        if (ImGui.DragFloat("間隔##gap", ref gap, 0.5f, 0f, 200f, "%.0f"))
            cfg.Gap = gap;
        if (ImGui.IsItemDeactivatedAfterEdit()) Plugin.Instance.Config.Save();
    }
}
