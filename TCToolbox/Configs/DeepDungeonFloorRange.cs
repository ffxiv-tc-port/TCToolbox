namespace TCToolbox;

/// <summary>深層迷宮樓層區間（白名單的一筆）：哪一座的第幾層到第幾層。</summary>
/// <remarks>
/// 讀取端一律經 <c>DeepDungeonGate.FloorAllowed</c>：起迄寫反照樣算、超出 1～255 夾回，手改設定檔也夾得住。
/// 本檔不可依賴其他檔的型別（離線探針直接編譯本檔）。
/// </remarks>
public sealed class DeepDungeonFloorRange
{
    /// <summary><c>InstanceContentDeepDungeon.DeepDungeonId</c>（＝DeepDungeon 表列號：1 死者宮殿、2 天之御柱、3 正統優雷卡）。</summary>
    public byte DeepDungeonId { get; set; }

    public int FromFloor { get; set; } = 1;

    public int ToFloor { get; set; } = 1;
}
