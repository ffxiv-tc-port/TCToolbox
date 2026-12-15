using TCToolbox.Core;

namespace TCToolbox;

/// <summary>一扇原生視窗旁的快捷列：開關與擺放位置。</summary>
public sealed class DockAnchorConfig
{
    /// <summary>這扇視窗要不要畫快捷列。預設開：開了模組就是要這些快捷鈕。</summary>
    public bool Enabled = true;

    public DockPlacement Placement = DockPlacement.Below;

    /// <summary>沿著貼住的那條邊移動多少像素（上下側＝往右、左右側＝往下；可負）。</summary>
    public float Shift;

    /// <summary>離原生視窗邊緣多少像素。</summary>
    public float Gap = 4f;
}

/// <summary>原生視窗快捷列。</summary>
public sealed class NativeShortcutDockConfig
{
    /// <summary>任務搜尋器下方：AutoDuty。上方是「任務搜尋器設定一鍵切換」、左側是「任務搜尋器常用副本面板」，所以預設放下方。</summary>
    public DockAnchorConfig ContentsFinder { get; set; } = new();

    /// <summary>宇宙探索畫面（WKSHud）下方：ICE。</summary>
    public DockAnchorConfig CosmicHud { get; set; } = new();

    /// <summary>ICE 那條的「執行腳本」要送的指令（例：<c>/snd run 腳本名</c>）；空字串＝不顯示那顆按鈕。</summary>
    public string IceScriptCommand { get; set; } = string.Empty;

    /// <summary>製作筆記下方：Artisan。右外側是 Artisan 自己的迷你選單，所以預設放下方。</summary>
    public DockAnchorConfig RecipeNote { get; set; } = new();

    /// <summary>市場布告板（ItemSearch）下方：Marketbuddy。Marketbuddy 自己的買入統計在另一扇 ItemSearchResult 旁。</summary>
    public DockAnchorConfig ItemSearch { get; set; } = new();

    /// <summary>地圖（AreaMap；被 Mappy 接管時是 Mappy 視窗）下方：寶物地圖小幫手、飛到旗標。</summary>
    public DockAnchorConfig AreaMap { get; set; } = new();

    /// <summary>地圖那條的「飛到旗標」（<c>/vnav flyflag</c>）。預設開，同各視窗的子開關。</summary>
    public bool AreaMapFlyToFlag { get; set; } = true;

    /// <summary>傳送清單（Teleport）下方：換 World、回自宅。Lifestream 的以太之光面板在另一扇 TelepotTown。</summary>
    public DockAnchorConfig Teleport { get; set; } = new();

    /// <summary>每條快捷列尾端的「全停」（等同 <c>/tcstopall</c>）。</summary>
    public bool ShowStopAll = true;

    /// <summary>滑鼠不在快捷列上時畫成半透明：快捷列會浮在蓋住原生視窗的其他視窗上面，淡一點比較不擋。</summary>
    public bool DimWhenNotHovered = true;
}
