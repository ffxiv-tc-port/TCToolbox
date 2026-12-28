using System.Collections.Generic;

namespace TCToolbox;

/// <summary>「登錄道具一鍵使用」的設定。開始／停止、掃描結果與執行進度都不存檔（每次手動開始）。</summary>
public sealed class RegistrableItemUseConfig
{
    /// <summary>前一件使用完成後，到下一件之前的最短間隔（毫秒）。每一件都是真的送到伺服器的道具使用。</summary>
    public int StepIntervalMs = 500;

    /// <summary>
    /// 使用者取消勾選的分類（存 <c>ItemAction.Type</c>）。空＝全部分類都用；存「取消的」而不是「勾選的」，
    /// 這樣遊戲日後多出的分類不會因為舊設定檔沒有它而被靜默關掉。
    /// </summary>
    public HashSet<ushort> DisabledActionTypes { get; set; } = [];

    /// <summary>自動按掉使用途中出現、內容含該道具名稱的確認框（YesAlready 讓開才按）；關掉＝出現確認框就停下來。</summary>
    public bool AutoConfirm = true;

    /// <summary>結束時在聊天欄報告（記錄一律會寫）。</summary>
    public bool NotifyOnFinish = true;
}
