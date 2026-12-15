using Dalamud.Bindings.ImGui;
using TCToolbox.Core;

namespace TCToolbox.Modules;

/// <summary>傳送清單（Teleport）下方：「換 World」與「回自宅」。</summary>
/// <remarks>
/// 「換 World」直接開本插件「換 World 與副本區」的面板（同插件，不走指令）。
/// 🔴 「回自宅」走 Lifestream 的 <c>TeleportToHome</c> IPC，不送聊天指令（紅線：絕不用聊天指令呼叫 <c>/li</c>）。
/// </remarks>
public sealed partial class NativeShortcutDock
{
    private const string LifestreamInternalName = "Lifestream";

    /// <summary>上次輪詢時 Lifestream 有沒有載入；<see langword="null"/>＝還沒輪詢或列舉失敗（照樣讓按，按下去再判）。</summary>
    private bool? lifestreamLoaded;

    private void DrawTeleportButtons()
    {
        var travel = FindWorldTravelPanel();
        string? blocker = travel is { IsEnabled: true } ? null : "「換 World 與副本區」模組沒開（TC Toolbox 主視窗 #109）";

        if (DockButton("換 World", blocker, "開啟「換 World 與副本區」面板（跨界傳送、換副本區；透過 Lifestream 執行）。"))
            Press(DockWindow.Teleport, "換 World", DockAction.OpenWorldTravel);

        ImGui.SameLine();
        var homeBlocker = lifestreamLoaded == false ? "Lifestream 沒有載入" : null;
        if (DockButton("回自宅", homeBlocker,
                "請 Lifestream 帶你回個人房屋（插件間呼叫，不送聊天指令；人在別的 World 時 Lifestream 會先把你傳回原始 World）。"))
            Press(DockWindow.Teleport, "回自宅", DockAction.TeleportHome);
    }

    private void PollTeleport() => lifestreamLoaded = PluginPresence.IsLoaded(LifestreamInternalName);

    private void ExecuteTeleportHome(PendingPress press)
    {
        const string action = "請 Lifestream 回自宅（個人）";
        if (!LifestreamTravel.TryTeleportToPrivateHouse(out var accepted))
        {
            Fail(press, action, "Lifestream 沒有載入，或插件間呼叫失敗");
            return;
        }

        if (!accepted)
        {
            Fail(press, action, "Lifestream 正在忙，沒有接下這次請求");
            return;
        }

        Log(press, action, "Lifestream 已接受");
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
