using System;
using Dalamud.Bindings.ImGui;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using TCToolbox.Core;

namespace TCToolbox.Modules;

/// <summary>地圖旁：「飛到旗標」（送 <c>/vnav flyflag</c>，和使用者自己打的那一行相同）。</summary>
/// <remarks>
/// 🔴 機甲行動零自動化：機甲訊號成立就不畫這顆；在宇宙探索區域裡讀不到機甲事件狀態也不畫。
/// vnavmesh 只讀旗標的 X／Y、不看旗標在哪個區域，所以旗標在別的區域時這裡擋下（否則會飛向目前區域裡同座標的點）。
/// 旗標、區域、vnavmesh 狀態都在 Update 讀；按下後到下一次 Update 再全部重讀一次才送。
/// </remarks>
public sealed unsafe partial class NativeShortcutDock
{
    private static readonly string[] VnavVerbs = ["/vnav"];

    private const string FlyToFlagCommand = "/vnav flyflag";

    private const string VnavInternalName = "vnavmesh";

    private const string CosmicHudAddon = "WKSHud";

    private bool? vnavLoaded;

    private bool? vnavNavReady;

    private FlagPlace flagPlace;

    /// <summary>起始＝藏（還沒判斷過＝不給按）。</summary>
    private bool flyToFlagHiddenForMecha = true;

    private bool flyToFlagHideAnnounced;

    private void ResetFlyToFlag()
    {
        vnavLoaded = null;
        vnavNavReady = null;
        flagPlace = FlagPlace.Unknown;
        flyToFlagHiddenForMecha = true;
        flyToFlagHideAnnounced = false;
    }

    private void DrawMapButtons()
    {
        DrawTreasureButtons();

        if (!Config.AreaMapFlyToFlag || flyToFlagHiddenForMecha) return;

        ImGui.SameLine();
        var blocker = NativeShortcutRules.FlyToFlagBlocker(vnavLoaded, vnavNavReady, flagPlace);
        if (blocker == null)
        {
            var check = NativeShortcutRules.CheckCommand(FlyToFlagCommand, VnavVerbs, isVerbRegistered ??= IsVerbRegisteredCached, out _);
            if (check != ShortcutCommandCheck.Ok) blocker = BlockerText(check, VnavVerbs[0]);
        }

        if (DockButton("飛到旗標", blocker,
                       "請 vnavmesh 飛到地圖上的旗標（等同 /vnav flyflag）。只在旗標和你同一個區域時能按；\n" +
                       "途中自己動一下方向鍵就會停（看 vnavmesh 的設定），也可以按「全停」。"))
            Press(DockWindow.AreaMap, "飛到旗標", DockAction.FlyToFlag, FlyToFlagCommand, VnavVerbs);
    }

    private void PollFlyToFlag()
    {
        if (!Config.AreaMapFlyToFlag) return;

        UpdateFlyToFlagMechaVisibility();

        vnavLoaded = PluginPresence.IsLoaded(VnavInternalName);
        vnavNavReady = vnavLoaded == true ? ExternalNav.IsVnavmeshReady() : null;
        flagPlace = ReadFlagPlace();
    }

    private void UpdateFlyToFlagMechaVisibility()
    {
        var hide = NativeShortcutRules.ShouldHideMovementForMecha(ReadMechaSignals(), IsInCosmicExploration(), out var reason);
        if (hide == flyToFlagHiddenForMecha && flyToFlagHideAnnounced) return;

        flyToFlagHiddenForMecha = hide;
        flyToFlagHideAnnounced = true;

        // 要使用者回報的診斷：「飛到旗標為什麼不見了」只能從這一行回推。
        Svc.Log.Information(hide
            ? $"[{InternalName}] 地圖「飛到旗標」不顯示：{reason}"
            : $"[{InternalName}] 地圖「飛到旗標」顯示（沒有偵測到機甲行動）");
    }

    private static bool IsInCosmicExploration() => UiHelper.GetAddon(CosmicHudAddon) != null;

    /// <summary>只在框架執行緒呼叫；同一次呼叫內讀完就丟，不留 AgentMap 指標。</summary>
    private static FlagPlace ReadFlagPlace()
    {
        try
        {
            var map = AgentMap.Instance();
            if (map == null) return FlagPlace.Unknown;

            var count = map->FlagMarkerCount;
            var territory = count > 0 ? map->FlagMapMarkers[0].TerritoryId : 0;
            return NativeShortcutRules.ClassifyFlag(count, territory, Svc.ClientState.TerritoryType);
        }
        catch (InvalidOperationException)
        {
            // CS 解不出位址時擲這個（不是 AVE）；當成不知道。
            return FlagPlace.Unknown;
        }
    }

    private void ExecuteFlyToFlag(PendingPress press)
    {
        var action = $"送出 {FlyToFlagCommand}";

        if (NativeShortcutRules.ShouldHideMovementForMecha(ReadMechaSignals(), IsInCosmicExploration(), out var mecha))
        {
            Fail(press, action, $"機甲行動期間不提供（{mecha}）");
            return;
        }

        var loaded = PluginPresence.IsLoaded(VnavInternalName);
        var place = ReadFlagPlace();
        var blocker = NativeShortcutRules.FlyToFlagBlocker(
            loaded ?? false, loaded == true ? ExternalNav.IsVnavmeshReady() : null, place);
        if (blocker != null)
        {
            Fail(press, action, blocker);
            return;
        }

        if (place == FlagPlace.Unknown) Log(press, action, "讀不到旗標，照樣送出，由 vnavmesh 自己判斷");
        ExecuteCommand(press);
    }
}
