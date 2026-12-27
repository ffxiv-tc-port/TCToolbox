namespace TCToolbox;

/// <summary>「僱員：跨僱員堆疊合併」的設定。開始／停止與掃描結果都不存檔（每次手動開始）。</summary>
public sealed class RetainerStackConsolidateConfig
{
    /// <summary>每一步（取回、存入、僱員內合併）之間的最短間隔（毫秒）。每一步都是真的送到伺服器的命令。</summary>
    public int StepIntervalMs = 300;

    /// <summary>背包裡同款的零散疊也一起存進目的地僱員。預設關：不動身上帶著的東西。</summary>
    public bool IncludePlayerBags;

    /// <summary>結束時在聊天欄報告（記錄一律會寫；失敗一律會報）。</summary>
    public bool NotifyOnFinish = true;
}
