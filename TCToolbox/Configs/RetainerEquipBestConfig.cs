namespace TCToolbox;

/// <summary>「僱員裝備：最高品級建議與套用」的設定。</summary>
public sealed class RetainerEquipBestConfig
{
    /// <summary>套裝裡登錄的裝備也拿來給僱員（預設不拿：拿走會讓那套缺件）。</summary>
    public bool IncludeGearsetItems { get; set; }

    /// <summary>面板貼在裝備視窗右側（預設左側）。</summary>
    public bool PanelOnRight { get; set; }
}
