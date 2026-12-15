using Dalamud.Bindings.ImGui;

namespace TCToolbox.Modules;

/// <summary>市場布告板（ItemSearch）下方：「巡檢」與「Marketbuddy」。</summary>
/// <remarks>
/// 🔴 市場自動化紅線：「巡檢」只送 <c>/mbuddy survey</c>，Marketbuddy 那一支只切換巡檢視窗的顯示（<c>SurveyVisible</c>，不存檔），
/// 巡檢要使用者在巡檢視窗裡自己按開始；這裡沒有、也不要有任何事件觸發的接手。
/// </remarks>
public sealed partial class NativeShortcutDock
{
    private static readonly string[] MarketbuddyVerbs = ["/mbuddy"];

    private void DrawMarketbuddyButtons()
    {
        CommandButton(DockWindow.ItemSearch, "巡檢", "/mbuddy survey", MarketbuddyVerbs,
                      "開啟／關閉 Marketbuddy 的跨世界價格巡檢視窗。只開視窗，巡檢要你在視窗裡自己按開始。");
        ImGui.SameLine();
        CommandButton(DockWindow.ItemSearch, "Marketbuddy", "/mbuddy", MarketbuddyVerbs, "開啟／關閉 Marketbuddy 設定視窗。");
    }
}
