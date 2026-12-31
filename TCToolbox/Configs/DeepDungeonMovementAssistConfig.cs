using System.Collections.Generic;

namespace TCToolbox;

/// <summary>深層迷宮：移動輔助。</summary>
/// <remarks>
/// 「本次執行」旗標刻意<b>不在</b>這裡：不存檔＝載入／登入／進區都不可能自動開始，手改設定檔也打不開。
/// </remarks>
public sealed class DeepDungeonMovementAssistConfig
{
    /// <summary>卡住脫困微位移。預設關。</summary>
    public bool StuckNudge { get; set; }

    /// <summary>單次位移距離（米）；讀取端經 <c>DeepDungeonNudgeRules.EffectiveDistance</c> 夾在 0.3～3。</summary>
    public float NudgeDistance { get; set; } = 1.5f;

    /// <summary>允許的樓層區間；<b>空＝哪一層都不生效</b>。</summary>
    /// <remarks>初始式刻意留空：<c>GetPluginConfig()</c> 對集合欄位是併入，初始式放東西使用者就刪不掉。</remarks>
    public List<DeepDungeonFloorRange> FloorRanges { get; set; } = [];
}
