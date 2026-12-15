using System;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Gui.Dtr;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Plugin.Services;
using TCToolbox.Core;

namespace TCToolbox.Modules;

/// <summary>
/// 伺服器資訊列的兩個開關：AutoHook 與 GatherBuddy Reborn 自動採集。左鍵開關、右鍵開關那個插件的視窗。
/// </summary>
/// <remarks>
/// AutoHook 走它自己的 <c>/ahon</c>／<c>/ahoff</c>：那兩支會清掉別的插件經 IPC 借走開關時留下的覆寫，使用者的意思重新成為權威。
/// 狀態讀 <c>AutoHook.GetPluginState</c>（使用者的開關）；和 <c>GetEffectivePluginState</c> 不同＝被別的插件暫停中。
/// GatherBuddy Reborn 沒有對應指令，開關走 IPC <c>SetAutoGatherEnabled</c>。
/// 右鍵照艦隊資訊列慣例開關「那個插件」的視窗。對方沒載入時整項不顯示。
/// </remarks>
public sealed class PluginToggleDtr : TcModule
{
    public override string InternalName => "PluginToggleDtr";

    public override string DisplayName => "資訊列：釣魚／自動採集開關";

    public override string Description =>
        "伺服器資訊列加兩個開關：AutoHook（自動釣魚）與 GatherBuddy Reborn 自動採集。" +
        "左鍵開啟／關閉，右鍵開啟／關閉那個插件的視窗；插件沒載入時那一項不顯示。";

    public override ModuleCategory Category => ModuleCategory.Company;

    /// <summary>只在資訊列上顯示狀態；不去點，遊戲行為完全不變。</summary>
    public override bool IsManualTrigger => true;

    public override bool HasConfigUI => true;

    private const long RefreshIntervalMs = 500;

    private const string AutoHookTitle = "TC Toolbox AutoHook 開關";

    private const string GatherTitle = "TC Toolbox 自動採集開關";

    private const string AutoHookName = "AutoHook";

    // feed 上的 InternalName 是小寫 b（GatherbuddyReborn）；PluginPresence 比對不分大小寫。
    private const string GatherBuddyName = "GatherbuddyReborn";

    private static readonly string[] AutoHookVerbs = ["/ahon", "/ahoff", "/autohook"];

    private static readonly string[] GatherBuddyVerbs = ["/gatherbuddy"];

    private static PluginToggleDtrConfig Config => Plugin.Instance.Config.PluginToggleDtr;

    private IDtrBarEntry? autoHookEntry;

    private IDtrBarEntry? gatherEntry;

    private long lastRefreshAt;

    /// <summary>上一輪讀到的使用者開關；<see langword="null"/>＝問不到（左鍵不知道要開還是關，就不送）。</summary>
    private bool? autoHookOn;

    private bool? gatherOn;

    private string lastAutoHookText = string.Empty;

    private string lastGatherText = string.Empty;

    protected override void OnEnable()
    {
        autoHookEntry = Svc.DtrBar.Get(AutoHookTitle);
        autoHookEntry.Shown = false;
        autoHookEntry.OnClick = OnAutoHookClick;

        gatherEntry = Svc.DtrBar.Get(GatherTitle);
        gatherEntry.Shown = false;
        gatherEntry.OnClick = OnGatherClick;

        ResetState();
        Svc.Framework.Update += OnUpdate;
    }

    protected override void OnDisable()
    {
        Svc.Framework.Update -= OnUpdate;
        TcDtr.Remove(ref autoHookEntry);
        TcDtr.Remove(ref gatherEntry);
        ResetState();
    }

    private void ResetState()
    {
        lastRefreshAt = 0;
        autoHookOn = null;
        gatherOn = null;
        lastAutoHookText = string.Empty;
        lastGatherText = string.Empty;
    }

    private void OnUpdate(IFramework framework)
    {
        var now = Environment.TickCount64;
        if (lastRefreshAt != 0 && now - lastRefreshAt < RefreshIntervalMs) return;
        lastRefreshAt = now;

        try
        {
            RefreshAutoHook();
            RefreshGather();
        }
        catch (Exception ex)
        {
            if (Throttle.Pass($"{InternalName}-Refresh", 60_000))
                Svc.Log.Error(ex, $"[{InternalName}] 更新資訊列時發生例外（60 秒內只報一次）");
        }
    }

    private void RefreshAutoHook()
    {
        if (autoHookEntry == null) return;

        var loaded = PluginPresence.IsLoaded(AutoHookName);
        if (!Config.AutoHook || loaded == false)
        {
            autoHookEntry.Shown = false;
            autoHookOn = null;
            return;
        }

        autoHookOn = loaded == true && NativeShortcutIpc.TryAutoHookState(out var on) ? on : null;
        bool? effective = autoHookOn != null && NativeShortcutIpc.TryAutoHookEffectiveState(out var eff) ? eff : null;
        var paused = autoHookOn == true && effective == false;

        var state = autoHookOn switch { true => paused ? "開（暫停中）" : "開", false => "關", _ => "?" };
        SetText(autoHookEntry, ref lastAutoHookText, BitmapFontIcon.Fisher, $"AutoHook {state}");
        autoHookEntry.Tooltip =
            $"AutoHook（自動釣魚）：{(autoHookOn == null ? "問不到現在的開關" : autoHookOn == true ? "開" : "關")}"
            + (paused ? "\n你的開關是開的，但現在被其他插件暫停中（例：宇宙探索、跑任務時）。" : string.Empty)
            + "\n左鍵：開啟／關閉 AutoHook"
            + "\n右鍵：開啟／關閉 AutoHook 視窗";
        autoHookEntry.Shown = true;
    }

    private void RefreshGather()
    {
        if (gatherEntry == null) return;

        var loaded = PluginPresence.IsLoaded(GatherBuddyName);
        if (!Config.GatherBuddy || loaded == false)
        {
            gatherEntry.Shown = false;
            gatherOn = null;
            return;
        }

        gatherOn = loaded == true && NativeShortcutIpc.TryGbrIsAutoGatherEnabled(out var on) ? on : null;
        var status = gatherOn != null && NativeShortcutIpc.TryGbrStatusText(out var text) ? text : string.Empty;

        var state = gatherOn switch { true => "開", false => "關", _ => "?" };
        SetText(gatherEntry, ref lastGatherText, BitmapFontIcon.Gatherer, $"自動採集 {state}");
        gatherEntry.Tooltip =
            $"GatherBuddy Reborn 自動採集：{(gatherOn == null ? "問不到現在的開關" : gatherOn == true ? "開" : "關")}"
            + (status.Length > 0 ? $"\n{status}" : string.Empty)
            + "\n左鍵：開啟／關閉自動採集"
            + "\n右鍵：開啟／關閉 GatherBuddy 視窗";
        gatherEntry.Shown = true;
    }

    /// <summary>文字沒變就不重設（每次指派都會讓資訊列重畫）。</summary>
    private static void SetText(IDtrBarEntry entry, ref string last, BitmapFontIcon icon, string text)
    {
        if (text == last) return;
        last = text;
        entry.Text = TcDtr.IconText(icon, text);
    }

    private void OnAutoHookClick(DtrInteractionEvent ev)
    {
        if (ev.ClickType != MouseClickType.Left)
        {
            SendCommand("AutoHook", "右鍵", "/autohook", AutoHookVerbs);
            return;
        }

        if (autoHookOn is not { } on)
        {
            Fail("AutoHook", "左鍵", "切換開關", "問不到 AutoHook 現在是開還是關");
            return;
        }

        SendCommand("AutoHook", "左鍵", on ? "/ahoff" : "/ahon", AutoHookVerbs);
        lastRefreshAt = 0;
    }

    private void OnGatherClick(DtrInteractionEvent ev)
    {
        if (ev.ClickType != MouseClickType.Left)
        {
            SendCommand("自動採集", "右鍵", "/gatherbuddy", GatherBuddyVerbs);
            return;
        }

        if (gatherOn is not { } on)
        {
            Fail("自動採集", "左鍵", "切換開關", "問不到 GatherBuddy Reborn 自動採集現在是開還是關");
            return;
        }

        var action = $"GatherBuddyReborn.SetAutoGatherEnabled({!on})";
        if (PluginPresence.IsLoaded(GatherBuddyName) != true)
        {
            Fail("自動採集", "左鍵", action, "GatherBuddy Reborn 沒有安裝或沒有載入");
            return;
        }

        if (!NativeShortcutIpc.TryGbrSetAutoGatherEnabled(!on, out var error))
        {
            Fail("自動採集", "左鍵", action, error);
            return;
        }

        Svc.Log.Information($"[{InternalName}] 自動採集 左鍵 → {action}：已送出");
        lastRefreshAt = 0;
    }

    private void SendCommand(string item, string button, string command, string[] allowedVerbs)
    {
        var check = NativeShortcutRules.CheckCommand(
            command, allowedVerbs, static verb => Svc.Commands.Commands.ContainsKey(verb), out var normalized);
        if (check != ShortcutCommandCheck.Ok)
        {
            NativeShortcutRules.Split(command, out var verb, out _);
            Fail(item, button, $"送出 {command}", NativeShortcutRules.Describe(check, verb));
            return;
        }

        if (!Svc.Commands.ProcessCommand(normalized))
        {
            Fail(item, button, $"送出 {normalized}", "沒有被任何插件接下");
            return;
        }

        Svc.Log.Information($"[{InternalName}] {item} {button} → 送出 {normalized}：已送出");
    }

    private void Fail(string item, string button, string action, string reason)
    {
        Svc.Log.Information($"[{InternalName}] {item} {button} → {action}：沒有執行，{reason}");
        Svc.Chat.PrintError($"[TC Toolbox] 資訊列「{item}」沒有執行：{reason}。");
    }

    public override void DrawConfig()
    {
        var autoHook = Config.AutoHook;
        if (ImGui.Checkbox("AutoHook 開關##dtrAutoHook", ref autoHook))
        {
            Config.AutoHook = autoHook;
            Plugin.Instance.Config.Save();
            lastRefreshAt = 0;
        }

        var gather = Config.GatherBuddy;
        if (ImGui.Checkbox("GatherBuddy Reborn 自動採集開關##dtrGather", ref gather))
        {
            Config.GatherBuddy = gather;
            Plugin.Instance.Config.Save();
            lastRefreshAt = 0;
        }

        HelpText.Fold(
            "左鍵開啟／關閉，右鍵開啟／關閉那個插件的視窗；插件沒載入時那一項不顯示，問不到狀態時畫「?」。\n" +
            "AutoHook 用它自己的 /ahon、/ahoff（等於你親手下指令）；顯示「開（暫停中）」＝你的開關是開的，但別的插件正暫時壓著。");
    }
}
