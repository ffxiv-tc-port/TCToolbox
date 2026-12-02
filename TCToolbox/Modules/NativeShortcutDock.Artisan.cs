using Dalamud.Bindings.ImGui;
using TCToolbox.Core;

namespace TCToolbox.Modules;

/// <summary>製作筆記下方：「Artisan」；製作清單跑著時多一顆「停止清單」。</summary>
/// <remarks>
/// 刻意不放暫停／繼續：Artisan 的清單處理視窗在清單跑著時一定開著（<c>DrawConditions</c>＝清單在跑），上面已有暫停／繼續與取消。
/// 「停止清單」送 <c>/artisan lists stop</c>（取消清單＋停止製作，進行中那一件照常做完），不用 <c>SetStopRequest</c>：
/// 那支只暫停、旗標會留著，之後別的插件送恢復請求會把清單叫回來。
/// </remarks>
public sealed partial class NativeShortcutDock
{
    private static readonly string[] ArtisanVerbs = ["/artisan"];

    private bool? artisanListRunning;

    private void DrawArtisanButtons()
    {
        CommandButton(DockWindow.RecipeNote, "Artisan", "/artisan", ArtisanVerbs, "開啟／關閉 Artisan 主視窗。");

        if (artisanListRunning != true) return;

        ImGui.SameLine();
        CommandButton(DockWindow.RecipeNote, "停止清單", "/artisan lists stop", ArtisanVerbs,
                      "停止正在跑的製作清單（進行中那一件會先做完，不損失材料）。要暫停請用 Artisan 的清單處理視窗。");
    }

    private void PollArtisan() =>
        artisanListRunning = PluginPresence.IsLoaded("Artisan") == true && NativeShortcutIpc.TryArtisanIsListRunning(out var running)
            ? running
            : null;
}
