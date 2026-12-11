namespace TCToolbox.Core;

/// <summary>大廳錯誤值的處理方式（<see cref="LobbyErrorDecision.Decide"/> 的結果）。</summary>
public enum LobbyErrorAction
{
    /// <summary>不歸本模組管（遊戲本來就不會因它結束）：原值交回、不記錄。</summary>
    Ignore = 0,

    /// <summary>換成遊戲中斷線的值交給遊戲（回標題、不結束）。</summary>
    Rewrite = 1,

    /// <summary>會讓遊戲結束、但不在改寫範圍：原值交回，只記一行。</summary>
    PassThrough = 2,

    /// <summary>是登入逾時，但連續改寫已達上限：原值交回（遊戲照原本結束）並通知使用者。</summary>
    PassThroughCapReached = 3,
}

/// <summary>「登入失敗不關遊戲」的判斷：大廳錯誤值 → 怎麼處理。純函式，不碰遊戲。</summary>
/// <remarks>
/// 錯誤值＝<c>(類別 &lt;&lt; 16) | Error 列</c>；遊戲對類別 ≥4 的值在按下確定後結束遊戲、&lt;4 不結束。
/// 只認完全相等的登入逾時值：遊戲中斷線（<see cref="InGameDisconnectValue"/>）也走同一個函式，不可被誤判。
/// </remarks>
public static class LobbyErrorDecision
{
    /// <summary>標題畫面登入階段的網路逾時（類別 6、Error 列 13001）。</summary>
    public const uint LoginTimeoutValue = 0x000632C9;

    /// <summary>遊戲自己的「遊戲中斷線」值（類別 1、Error 列 16000）：改寫時換成它。</summary>
    public const uint InGameDisconnectValue = 0x00013E80;

    /// <summary>中間沒有登入成功時最多連續改寫幾次；超過就照遊戲原本處理。</summary>
    public const int MaxConsecutiveRewrites = 5;

    /// <summary>類別達到這個值，遊戲按確定後就會結束。</summary>
    public const uint ExitCategoryMin = 4;

    public static uint Category(uint raw) => raw >> 16;

    public static uint Row(uint raw) => raw & 0xFFFF;

    /// <param name="raw">遊戲交來的錯誤值（AtkValue 型別為 UInt 時才有意義）。</param>
    /// <param name="consecutiveRewrites">上次登入成功之後已改寫的次數。</param>
    public static LobbyErrorAction Decide(uint raw, int consecutiveRewrites)
    {
        if (raw == LoginTimeoutValue)
        {
            return consecutiveRewrites < MaxConsecutiveRewrites
                       ? LobbyErrorAction.Rewrite
                       : LobbyErrorAction.PassThroughCapReached;
        }

        return Category(raw) >= ExitCategoryMin ? LobbyErrorAction.PassThrough : LobbyErrorAction.Ignore;
    }
}
