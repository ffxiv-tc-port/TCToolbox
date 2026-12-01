namespace TCToolbox.Core;

// 本檔假設與契約：
// - 純邏輯，不碰任何 Dalamud 服務（離線探針直接連結本檔測）。
// - 只供畫面顯示；存檔、比對、匯出、log 一律照舊用英文簡稱或列號。

/// <summary>一個職業給畫面用的寫法。查不到的職業 <see cref="Full"/>／<see cref="Short"/> 都是「?列號」，讓「不知道」在列上看得見。</summary>
public readonly record struct JobNameText(int Id, string Full, string Short, string Abbr, bool Known)
{
    /// <summary>tooltip 用：「機工士（MCH）」。</summary>
    public string Tooltip =>
        !Known ? $"職業表裡查不到列號 {Id}" : Abbr.Length > 0 && Abbr != Full ? $"{Full}（{Abbr}）" : Full;

    /// <param name="shortName">台服 ClassJob 第 3 欄（Lumina 屬性名 <c>NameFemale</c>，台服內容是單字簡稱，例「機」）。</param>
    public static JobNameText Compose(int id, string name, string shortName, string abbr)
    {
        if (name.Length == 0 && abbr.Length == 0)
        {
            var unknown = $"?{id}";
            return new JobNameText(id, unknown, unknown, string.Empty, false);
        }

        var full = name.Length > 0 ? name : abbr;
        return new JobNameText(id, full, shortName.Length > 0 ? shortName : full, abbr, true);
    }
}
