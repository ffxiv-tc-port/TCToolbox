using Dalamud.Bindings.ImGui;

namespace TCToolbox.Modules;

/// <summary>傳送清單（Teleport）下方：「換 World」與「回自宅」。</summary>
/// <remarks>
/// 「換 World」直接開本插件「換 World 與副本區」的面板（同插件，不走指令）。
/// 🔴 「回自宅」固定送 <c>/li home</c>；<c>/li</c> 空參數＝跨世界傳送，送出前由 <see cref="Core.NativeShortcutRules.CheckCommand"/> 硬擋。
/// </remarks>
public sealed partial class NativeShortcutDock
{
    private static readonly string[] LifestreamHomeVerbs = ["/li"];

    private void DrawTeleportButtons()
    {
        var travel = FindWorldTravelPanel();
        string? blocker = travel is { IsEnabled: true } ? null : "「換 World 與副本區」模組沒開（TC Toolbox 主視窗 #109）";

        if (DockButton("換 World", blocker, "開啟「換 World 與副本區」面板（跨界傳送、換副本區；透過 Lifestream 執行）。"))
            Press(DockWindow.Teleport, "換 World", DockAction.OpenWorldTravel);

        ImGui.SameLine();
        CommandButton(DockWindow.Teleport, "回自宅", "/li home", LifestreamHomeVerbs, "請 Lifestream 帶你回個人房屋（Lifestream 的 /li home）。");
    }

    private static WorldTravelPanel? FindWorldTravelPanel()
    {
        foreach (var module in Plugin.Instance.Modules)
        {
            if (module is WorldTravelPanel panel) return panel;
        }

        return null;
    }

    private void ExecuteOpenWorldTravel(PendingPress press)
    {
        const string action = "開「換 World 與副本區」面板";
        if (FindWorldTravelPanel() is not { IsEnabled: true } panel || !panel.OpenPanel())
        {
            Fail(press, action, "「換 World 與副本區」模組沒開（TC Toolbox 主視窗 #109）");
            return;
        }

        Log(press, action, "已開啟");
    }
}
