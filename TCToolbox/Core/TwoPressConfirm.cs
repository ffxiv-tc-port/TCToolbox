using System;

namespace TCToolbox.Core;

/// <summary>「按第一次只武裝、有效期內再按一次才送出」的按鈕狀態；同一時間只有一顆（以 key 區分）被武裝。</summary>
/// <remarks>
/// 📌 武裝狀態有有效期，過了自動解除 —— 誤觸之後不會留一顆隨時會出發的按鈕在那裡。
/// 只在主執行緒使用，不加鎖。
/// </remarks>
internal sealed class TwoPressConfirm(long windowMs)
{
    /// <summary>「按第一次」武裝起來的按鈕；空字串＝沒有。</summary>
    private string key = string.Empty;

    private long until;

    /// <summary>這一顆按鈕現在是「按第一次、等確認」的狀態嗎。</summary>
    public bool IsArmed(string buttonKey) => IsArmed(buttonKey, Environment.TickCount64);

    /// <inheritdoc cref="IsArmed(string)"/>
    public bool IsArmed(string buttonKey, long now) =>
        string.Equals(key, buttonKey, StringComparison.Ordinal) && now < until;

    public void Arm(string buttonKey) => Arm(buttonKey, Environment.TickCount64);

    public void Arm(string buttonKey, long now)
    {
        key = buttonKey;
        until = now + windowMs;
    }

    public void Disarm()
    {
        key = string.Empty;
        until = 0;
    }
}
