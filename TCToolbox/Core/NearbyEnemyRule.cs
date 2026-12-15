namespace TCToolbox.Core;

/// <summary>「周邊敵人」的敵我條件。純邏輯，不碰遊戲（離線探針直接編這個檔）。</summary>
/// <remarks>
/// 敵對旗標照舊是必要條件：野外多數怪不亮，只問遊戲的話會把整張地圖的怪都列出來。
/// 遊戲的判斷只用來從亮著旗標的裡面剔掉友方 NPC。
/// </remarks>
internal static class NearbyEnemyRule
{
    /// <summary>敵對旗標這一關；使用者勾了「也列出非敵對」就不看。</summary>
    internal static bool PassesFlag(bool includeNonHostile, bool hostileFlag) => includeNonHostile || hostileFlag;

    /// <summary>還要不要再問遊戲；false＝維持只看旗標（含函式解不到時的退路）。</summary>
    /// <remarks>首領部位沒驗過遊戲會怎麼判，不問，免得把可以打的部位藏掉。</remarks>
    internal static bool NeedsGameCheck(bool includeNonHostile, bool isPart, bool isPvp, bool gameCheckAvailable) =>
        !includeNonHostile && !isPart && !isPvp && gameCheckAvailable;
}
