namespace TCToolbox;

public sealed class AutoRetargetConfig
{
    /// <summary>搜尋敵人的最大距離（公尺）。</summary>
    public float MaxDistance = 30f;

    /// <summary>輪詢間隔（毫秒）。</summary>
    public int PollIntervalMs = 300;

    /// <summary>迷失者／迷失少女優先（會搶走既有目標）。</summary>
    public bool PrioritizeForlorn = true;

    /// <summary>只在戰鬥中生效。</summary>
    public bool OnlyInCombat;

    /// <summary>跳過 Bossmod Reborn 標成「不要打」（優先度 ≤ -4）的敵人；BMR 不在＝照舊不過濾。</summary>
    public bool SkipBmrForbidden = true;

    /// <summary>戰鬥中目前目標被 BMR 標成「不要打」時改選其他敵人（含手動選的）；讀不到清單或沒有別的敵人＝不換。</summary>
    public bool SwapOffBmrForbidden;
}
