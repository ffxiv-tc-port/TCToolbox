using System.Collections.Generic;
using System.Text;

namespace TCToolbox.Core;

/// <summary><c>MoveItemSlot</c> 回傳碼翻成給使用者看的話；純邏輯、只用 BCL（離線探針直接編這個檔）。</summary>
/// <remarks>
/// 碼義取自台服取回／下架的實測，換裝不保證同義 ⇒ 只翻有把握的 25，其他碼照原樣附上。
/// 刻意不拿空格數當套用前的閘門：自己數的比遊戲的檢查弱，會假拒絕。
/// </remarks>
public static class MoveItemSlotCodes
{
    /// <summary>遊戲回報空間不足（遊戲自己也會印一則系統訊息）。</summary>
    public const int NoSpace = 25;

    /// <param name="Free">空格數；讀不到（容器沒載入）＝-1。</param>
    public readonly record struct Space(string Name, int Free);

    /// <summary>失敗原因（聊天與 log 共用）：25＝空間不足並列出已滿的地方，其他碼照原樣。</summary>
    public static string Describe(int code, IReadOnlyList<Space> spaces)
    {
        if (code != NoSpace) return $"MoveItemSlot 回傳 {code}";

        var full = new List<string>();
        var unknown = new List<string>();
        foreach (var s in spaces)
        {
            if (s.Free == 0) full.Add(s.Name);
            else if (s.Free < 0) unknown.Add(s.Name);
        }

        var sb = new StringBuilder($"遊戲回報空間不足（MoveItemSlot 回傳 {code}）");
        sb.Append(full.Count > 0 ? $"；已滿：{string.Join("、", full)}" : "；我們讀得到的地方都還有空位");
        if (unknown.Count > 0) sb.Append($"（讀不到：{string.Join("、", unknown)}）");
        return sb.ToString();
    }

    /// <summary>給 log 的一行：每處「名稱 空 n 格」，讀不到寫「?」。</summary>
    public static string DescribeSpaces(IReadOnlyList<Space> spaces)
    {
        var parts = new List<string>(spaces.Count);
        foreach (var s in spaces) parts.Add(s.Free < 0 ? $"{s.Name} ?" : $"{s.Name} 空 {s.Free} 格");
        return string.Join("、", parts);
    }
}
