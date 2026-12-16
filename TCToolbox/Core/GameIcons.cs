using System;
using Dalamud.Interface.Utility.Raii;
using System.Collections.Generic;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;
using TcUiKit;

namespace TCToolbox.Core;

/// <summary>遊戲圖示／貼圖取得（只取當幀可用的 wrap，不跨幀保存——跨幀共享即時 wrap 會崩潰）。</summary>
public static class GameIcons
{
    /// <summary>取得遊戲圖示的當幀貼圖；尚未載入完成或遊戲裡沒有這個編號時回傳 null，不擲例外。</summary>
    /// <remarks><c>GetFromGameIcon</c> 查無編號會擲 <c>IconNotFoundException</c>，所以一律走 <c>TryGetFromGameIcon</c>。</remarks>
    public static IDalamudTextureWrap? TryGet(uint iconId)
    {
        if (iconId == 0) return null;
        return Svc.Textures.TryGetFromGameIcon(new GameIconLookup(iconId), out var tex)
               && tex.TryGetWrap(out var wrap, out _)
                   ? wrap
                   : null;
    }

    /// <summary>遊戲資料裡有沒有這個圖示編號（與 <see cref="TryGet"/> 用同一套路徑規則）。</summary>
    public static bool Exists(uint iconId) =>
        iconId != 0 && Svc.Textures.TryGetIconPath(new GameIconLookup(iconId), out _);

    /// <summary>
    /// 設定頁的圖示預覽：有貼圖就畫圖，遊戲裡沒有這個編號就畫灰字「無此圖示」，兩者後面都接 SameLine；
    /// 還在載入時什麼都不畫。
    /// </summary>
    public static void DrawIconPreview(uint iconId, float sizePx = 24f)
    {
        var wrap = TryGet(iconId);
        if (wrap != null)
        {
            ImGui.Image(wrap.Handle, UiScale.Px(sizePx, sizePx));
            ImGui.SameLine();
            return;
        }

        if (Exists(iconId)) return;

        ImGui.AlignTextToFramePadding();
        ImGui.TextDisabled("無此圖示");
        if (ImGui.IsItemHovered())
            TcUi.Tooltip($"遊戲資料裡找不到圖示編號 {iconId}。請換一個編號或按「預設」。");
        ImGui.SameLine();
    }

    /// <summary>取得遊戲檔案貼圖的當幀 wrap，尚未載入完成時回傳 null。</summary>
    public static IDalamudTextureWrap? TryGetFromPath(string gamePath)
    {
        if (string.IsNullOrEmpty(gamePath)) return null;
        return Svc.Textures.GetFromGame(gamePath).TryGetWrap(out var wrap, out _) ? wrap : null;
    }

    private static readonly Dictionary<uint, string?> LanguageIconPathCache = [];

    /// <summary>
    /// 取得「有語言子資料夾」的圖示（例如橫幅圖 120031）。
    /// <para>
    /// ⚠️ 台服的語言子資料夾代碼是 <c>tc</c>——不是 cht／chs，也不在 Dalamud 的 ClientLanguage
    /// 列舉裡，所以 <c>ITextureProvider.GetFromGameIcon(new GameIconLookup(id, language: …))</c>
    /// 對這類圖示永遠取不到，必須直接指定原始路徑。
    /// </para>
    /// </summary>
    public static IDalamudTextureWrap? TryGetLanguageIcon(uint iconId)
    {
        if (!LanguageIconPathCache.TryGetValue(iconId, out var path))
        {
            path = ResolveLanguageIconPath(iconId);
            LanguageIconPathCache[iconId] = path;
        }

        return path == null ? null : TryGetFromPath(path);
    }

    /// <summary>台服實測結果 <c>tc</c> 排第一；其餘留作改版後的保險，最後才試無語言路徑。</summary>
    private static readonly string[] LanguageFolders = ["tc", "cht", "chs", "ja", "en", "de", "fr", "ko"];

    private static string? ResolveLanguageIconPath(uint iconId)
    {
        var folder = iconId / 1000 * 1000;

        foreach (var lang in LanguageFolders)
        {
            var hiRes = $"ui/icon/{folder:D6}/{lang}/{iconId:D6}_hr1.tex";
            if (Svc.Data.FileExists(hiRes)) return hiRes;

            var normal = $"ui/icon/{folder:D6}/{lang}/{iconId:D6}.tex";
            if (Svc.Data.FileExists(normal)) return normal;
        }

        // 沒有語言子資料夾的情況
        var plainHiRes = $"ui/icon/{folder:D6}/{iconId:D6}_hr1.tex";
        if (Svc.Data.FileExists(plainHiRes)) return plainHiRes;

        var plain = $"ui/icon/{folder:D6}/{iconId:D6}.tex";
        return Svc.Data.FileExists(plain) ? plain : null;
    }

    /// <summary>Addon 表字串（台服自帶繁中）。</summary>
    public static string AddonText(uint rowId)
    {
        var row = Svc.Data.GetExcelSheet<Lumina.Excel.Sheets.Addon>().GetRowOrDefault(rowId);
        return row?.Text.ExtractText() ?? string.Empty;
    }

    /// <summary>畫一個圖示按鈕；貼圖還沒載入時退回文字按鈕。</summary>
    public static bool IconButton(uint iconId, string fallbackLabel, float size, bool dimmed)
    {
        var wrap = TryGet(iconId);
        if (wrap == null)
            return ImGui.Button($"{fallbackLabel}##icon{iconId}", new System.Numerics.Vector2(size, size));

        var tint = dimmed
                       ? new System.Numerics.Vector4(1f, 1f, 1f, 0.4f)
                       : new System.Numerics.Vector4(1f, 1f, 1f, 1f);

        return ImGui.ImageButton(wrap.Handle, new System.Numerics.Vector2(size, size),
                                 System.Numerics.Vector2.Zero, System.Numerics.Vector2.One, 0,
                                 new System.Numerics.Vector4(0f, 0f, 0f, 0f), tint);
    }

    /// <summary>
    /// 「圖示編號」設定控制項：畫出目前的圖示 ＋ 一個輸入框 ＋ 一顆「預設」。
    /// </summary>
    /// <param name="label">欄位標籤。</param>
    /// <param name="current">目前的設定值（<b>哨兵 0＝跟隨內建預設值</b>）。</param>
    /// <param name="defaultValue">內建預設值。</param>
    /// <param name="apply">寫回設定（傳 0 代表「跟隨內建預設值」）。</param>
    /// <param name="defaultNote">「預設」鈕說明裡接在預設編號後面、括號內的補充（例：「＝某某圖示」）。</param>
    /// <remarks>
    /// 🔴 <b>清空／輸入 0 一律寫回哨兵 0，不要寫具體常數。</b>寫具體常數等於把編號烙死：
    /// 日後修正內建預設值時，對<b>所有既有使用者靜默無效</b>，哨兵機制形同虛設。
    /// </remarks>
    public static void DrawIconIdSetting(string label, uint current, uint defaultValue, Action<uint> apply, string defaultNote = "")
    {
        using var id = ImRaii.PushId(label);

        // 哨兵 0 ＝ 跟隨內建預設值；畫圖與輸入框一律顯示「實際會用的編號」，不要讓使用者看到 0。
        var effective = current is 0 ? defaultValue : current;

        DrawIconPreview(effective);

        ImGui.SetNextItemWidth(UiScale.Px(120f));
        var value = (int)effective;
        if (ImGui.InputInt(label, ref value))
            apply(value <= 0 ? 0u : (uint)value);

        ImGui.SameLine();
        if (ImGui.SmallButton($"預設（目前 {defaultValue}）")) apply(0);

        if (ImGui.IsItemHovered())
        {
            TcUi.Tooltip(
                $"寫回「跟隨內建預設值」（目前是 {defaultValue}{defaultNote}）。" + Environment.NewLine
                + "跟隨的意思是：日後內建預設值若有修正，你會自動吃到。");
        }
    }
}
