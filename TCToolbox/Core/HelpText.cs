using System.Collections.Generic;
using Dalamud.Bindings.ImGui;
using TcUiKit;

namespace TCToolbox.Core;

/// <summary>固定說明文字的收合顯示：平常收成灰色說明圖示，滑鼠移上看全文、點一下展開（外觀照 TC UI kit）。</summary>
/// <remarks>
/// 只給「不會變的說明」用。狀態、警告、「不知道」類的文字是要掃視的，照舊直接畫，不要包進來。
/// 主視窗頂端的「顯示全部說明」打開時一律展開（灰字、在可用寬度內換行）。
/// </remarks>
public static class HelpText
{
    // 單項展開只存記憶體：重開遊戲回到收起，常駐展開請用「顯示全部說明」。
    private static readonly HashSet<string> Expanded = new(System.StringComparer.Ordinal);

    /// <summary>使用者有沒有勾「顯示全部說明」。設定還沒載入時當作有勾（＝維持舊的全展開畫法）。</summary>
    public static bool ShowAll => Plugin.Instance?.Config.ShowAllDescriptions ?? true;

    /// <summary>畫一段可收合的固定說明。</summary>
    /// <param name="text">說明全文；同時當展開狀態的鍵（同一段字在兩處會一起展開）。</param>
    /// <param name="sameLine">收起時把說明圖示接在上一個元件同一行（給選項底下的補充說明用）；否則獨立一行「圖示＋說明」。</param>
    public static void Fold(string text, bool sameLine = false)
    {
        if (sameLine)
        {
            TcUi.FoldText(text, Expanded, ShowAll);
            return;
        }

        if (string.IsNullOrEmpty(text)) return;

        if (ShowAll)
        {
            Wrapped(text);
            return;
        }

        var open = Expanded.Contains(text);
        var hovered = TcUi.InfoMarker(sameLine: false, clickable: true);
        var clicked = ImGui.IsItemClicked();
        ImGui.SameLine();
        ImGui.TextDisabled(open ? "收起說明" : "說明");
        if (TcUi.Hovered())
        {
            hovered = true;
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        }
        clicked |= ImGui.IsItemClicked();

        if (hovered && !open) TcUi.Tooltip(text);

        if (clicked)
        {
            if (open) Expanded.Remove(text);
            else Expanded.Add(text);
            open = !open;
        }

        if (open) Wrapped(text);
    }

    /// <summary>灰字、在可用寬度內自動換行（說明展開時的畫法）。</summary>
    public static void Wrapped(string text) => TcUi.Wrapped(text);

    /// <summary>把說明畫成依字級換行、全亮的 tooltip；呼叫端自己判 hover。</summary>
    public static void Tooltip(string text) => TcUi.Tooltip(text);
}
