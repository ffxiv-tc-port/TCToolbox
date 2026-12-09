using System;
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

    // 延遲取字版的展開狀態以委派為鍵：static lambda 每個呼叫點恆為同一實例，不必先組字才查得到。
    private static readonly HashSet<System.Delegate> ExpandedLazy = new();

    /// <summary>同 <see cref="Fold(string, bool)"/>，但只在「顯示全部說明」、滑鼠指著或已展開時才組字。</summary>
    /// <param name="text">一律傳 static lambda（同時當展開狀態的鍵）；組出來不可為空字串。</param>
    public static void Fold(System.Func<string> text, bool sameLine = false)
        => FoldLazy(text, text, static f => f(), sameLine);

    /// <summary>同 <see cref="Fold(System.Func{string}, bool)"/>，組字要用到呼叫端的狀態時用（state 傳進 static lambda，不捕獲）。</summary>
    public static void Fold<T>(T state, System.Func<T, string> text, bool sameLine = false)
        => FoldLazy(text, state, text, sameLine);

    // 兩條分支的畫法與判斷順序分別照抄 TcUi.FoldText 與上面的 Fold(string)，只把字串換成用到才組。
    private static void FoldLazy<T>(System.Delegate key, T state, System.Func<T, string> text, bool sameLine)
    {
        if (ShowAll)
        {
            Wrapped(text(state));
            return;
        }

        var open = ExpandedLazy.Contains(key);
        bool clicked;
        if (sameLine)
        {
            if (TcUi.InfoMarker(sameLine: true, clickable: true) && !open)
                TcUi.Tooltip(text(state));
            clicked = ImGui.IsItemClicked();
        }
        else
        {
            var hovered = TcUi.InfoMarker(sameLine: false, clickable: true);
            clicked = ImGui.IsItemClicked();
            ImGui.SameLine();
            ImGui.TextDisabled(open ? "收起說明" : "說明");
            if (TcUi.Hovered())
            {
                hovered = true;
                ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
            }
            clicked |= ImGui.IsItemClicked();

            if (hovered && !open) TcUi.Tooltip(text(state));
        }

        if (clicked)
        {
            if (!ExpandedLazy.Remove(key)) ExpandedLazy.Add(key);
            open = !open;
        }

        if (open) Wrapped(text(state));
    }

    /// <summary>灰字、在可用寬度內自動換行（說明展開時的畫法）。</summary>
    public static void Wrapped(string text) => TcUi.Wrapped(text);

    /// <summary>把說明畫成依字級換行、全亮的 tooltip；呼叫端自己判 hover。</summary>
    public static void Tooltip(string text) => TcUi.Tooltip(text);

    // 重要提醒的行首記號。emoji 在 16 位元 ImWchar 下畫不出來，這個預設字型畫得出來。
    private const string ImportantMark = "●";
    private const string ImportantMarkAfterNewline = "\n●";

    /// <summary>同 <see cref="Tooltip"/>，但行首的「●」畫成紅色（重要提醒）。</summary>
    public static void MarkedTooltip(string text)
    {
        using var tip = TcUi.BeginTooltip();
        MarkedLines(text, disabled: false);
    }

    /// <summary>同 <see cref="Wrapped"/>，但行首的「●」畫成紅色（重要提醒）。</summary>
    public static void MarkedWrapped(string text)
    {
        ImGui.PushTextWrapPos(0f);
        MarkedLines(text, disabled: true);
        ImGui.PopTextWrapPos();
    }

    // 沒有記號的連續行合成一段畫（行距同原本）；有記號的行單獨一段，折行對齊記號後的文字。每幀路徑：只切 span、不配置。
    private static void MarkedLines(string text, bool disabled)
    {
        var rest = text.AsSpan();
        while (rest.Length > 0)
        {
            if (rest.StartsWith(ImportantMark))
            {
                rest = rest[ImportantMark.Length..];
            }
            else
            {
                var mark = rest.IndexOf(ImportantMarkAfterNewline);
                if (mark < 0)
                {
                    DrawPlain(rest, disabled);
                    return;
                }

                // 連「\n」一起畫：結尾單一換行不增高，前一行是空行時才多一行（＝原本的空行保留）。
                DrawPlain(rest[..(mark + 1)], disabled);
                rest = rest[(mark + ImportantMarkAfterNewline.Length)..];
            }

            var end = rest.IndexOf('\n');
            ImGui.TextColored(TcUi.ToneColor(TcTone.Error), ImportantMark);
            ImGui.SameLine(0f, 0f);
            DrawPlain(end < 0 ? rest : rest[..end], disabled);
            if (end < 0)
                return;
            rest = rest[(end + 1)..];
        }
    }

    private static void DrawPlain(ReadOnlySpan<char> text, bool disabled)
    {
        if (disabled)
            ImGui.TextDisabled(text);
        else
            ImGui.TextUnformatted(text);
    }
}
