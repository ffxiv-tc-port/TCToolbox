namespace TCToolbox;

/// <summary>深層迷宮：手動高度偏移。</summary>
/// <remarks>「本次執行」旗標刻意<b>不</b>在這裡：不存檔＝載入／登入／進區都不可能自動開始。</remarks>
public sealed class DeepDungeonHeightOffsetConfig
{
    /// <summary>高度偏移（米，負值＝往下）；讀取端經 <c>PositionPacketAdjust.EffectiveOffset</c> 夾在 ±15。0＝不動作。</summary>
    public float OffsetMeters { get; set; }
}
