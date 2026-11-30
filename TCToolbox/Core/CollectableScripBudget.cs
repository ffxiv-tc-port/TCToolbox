using System;
using System.Collections.Generic;

namespace TCToolbox.Core;

/// <summary>
/// 收藏品交易前的工票額度判斷。純函式、不碰 Dalamud，可直接拿台服 EXD 離線測。
/// </summary>
/// <remarks>
/// 契約：任何一項讀不到都回 <see cref="ScripVerdict.Unknown"/>，絕不把「不知道」當成 0；
/// 剩餘＝上限−現有，報酬≤剩餘就放行（剛好填滿也放行），報酬＞剩餘才算會超過。
/// </remarks>
public static class CollectableScripBudget
{
    /// <summary>一個收藏品交出去最多換到的工票。<c>Currency</c>＝<c>CollectablesShopRewardScrip.Currency</c>（＝CurrencyManager 的 SpecialId），0＝不給工票。</summary>
    public readonly record struct Reward(byte Currency, uint HighReward);

    /// <summary>身上某種工票的現有數量與持有上限（上限 0＝讀不到）。</summary>
    public readonly record struct CurrencyState(uint Held, uint Cap);

    /// <summary>同一個道具在表裡對到不同工票：判斷不了，評估時當成不知道。</summary>
    public const byte AmbiguousCurrency = byte.MaxValue;

    /// <summary>CurrencyManager 已知的 SpecialId 上界（1～7）；表裡出現更大的值＝欄位讀錯，整張表不採信。</summary>
    public const byte MaxKnownSpecialId = 7;

    public enum ScripVerdict
    {
        /// <summary>讀不到額度（道具不在表裡、工票對不上、讀不到持有量）。</summary>
        Unknown = 0,
        /// <summary>每個候選交下去都不會超過上限。</summary>
        Fits,
        /// <summary>至少一個候選交下去會超過上限。</summary>
        Exceeds,
        /// <summary>現在的量放得下，但加上還沒入帳的上一件就放不下：先等入帳再判斷。</summary>
        WaitPending,
    }

    public readonly record struct ScripCheck(
        ScripVerdict Verdict, uint ItemId, byte Currency, uint Held, uint Cap, uint Reward, uint Pending, string? Reason);

    /// <summary>
    /// 從 <c>CollectablesShopItem</c>×<c>CollectablesShopRewardScrip</c> 組「道具→最高報酬」表。
    /// </summary>
    /// <returns><c>null</c>＝表的內容不合理（欄位對不上），呼叫端要當成讀不到。</returns>
    public static Dictionary<uint, Reward>? BuildRewardTable(
        IEnumerable<(uint ItemId, byte Currency, uint Low, uint Mid, uint High)> rows)
    {
        var table = new Dictionary<uint, Reward>();
        foreach (var (itemId, currency, low, mid, high) in rows)
        {
            if (itemId == 0) continue;

            // Sheet 欄位位移錯了只會靜默讀到別的數字；不合常理就整張不信。
            if (currency > MaxKnownSpecialId) return null;
            if (currency != 0 && !(low <= mid && mid <= high && high > 0)) return null;

            var reward = currency == 0 ? new Reward(0, 0) : new Reward(currency, high);
            if (!table.TryGetValue(itemId, out var existing))
            {
                table[itemId] = reward;
                continue;
            }

            if (existing.Currency == reward.Currency)
                table[itemId] = existing with { HighReward = Math.Max(existing.HighReward, reward.HighReward) };
            else
                table[itemId] = new Reward(AmbiguousCurrency, 0);
        }

        // 一個給工票的道具都沒有＝工票欄整欄讀錯。
        foreach (var r in table.Values)
            if (r.Currency is not (0 or AmbiguousCurrency)) return table;
        return null;
    }

    /// <summary>
    /// 判斷「下一件交出去」會不會讓工票超過上限。
    /// </summary>
    /// <param name="candidates">下一件可能是哪些道具；不知道是哪一件就全部給，每種工票取最高報酬。
    /// 不在表裡的道具這裡交不出去，略過；但一件都對不上＝表或背包讀錯，回不知道。</param>
    /// <param name="currencyState">讀不到回 <c>null</c>。</param>
    /// <param name="pending">已按下但還沒入帳的報酬（每種工票），可為 <c>null</c>。</param>
    public static ScripCheck Evaluate(
        IReadOnlyCollection<uint> candidates,
        IReadOnlyDictionary<uint, Reward>? rewards,
        Func<byte, CurrencyState?> currencyState,
        IReadOnlyDictionary<byte, uint>? pending = null)
    {
        if (rewards == null)
            return Unknown("收藏品交易表讀不到");
        if (candidates.Count == 0)
            return Unknown("背包裡沒有可判斷的收藏品");

        // 每種工票：最高報酬與給出它的道具。
        var worst = new SortedDictionary<byte, (uint ItemId, uint Reward)>();
        string? unknownReason = null;
        uint unknownItem = 0;
        var matched = 0;

        foreach (var itemId in candidates)
        {
            if (!rewards.TryGetValue(itemId, out var reward)) continue;
            matched++;

            if (reward.Currency == AmbiguousCurrency)
            {
                unknownReason ??= $"道具 {itemId} 在收藏品交易表裡對到不同工票";
                if (unknownItem == 0) unknownItem = itemId;
                continue;
            }

            if (reward.Currency == 0 || reward.HighReward == 0) continue;

            if (!worst.TryGetValue(reward.Currency, out var w) || reward.HighReward > w.Reward)
                worst[reward.Currency] = (itemId, reward.HighReward);
        }

        if (matched == 0)
            return Unknown("背包裡的收藏品都不在收藏品交易表裡");

        ScripCheck? waiting = null;
        foreach (var (currency, (itemId, high)) in worst)
        {
            var state = currencyState(currency);
            if (state is not { Cap: > 0 } s)
            {
                unknownReason ??= $"讀不到工票（SpecialId {currency}）的持有量或上限";
                if (unknownItem == 0) unknownItem = itemId;
                continue;
            }

            var remaining = s.Held >= s.Cap ? 0u : s.Cap - s.Held;
            var pend = pending != null && pending.TryGetValue(currency, out var p) ? p : 0u;

            if (high > remaining)
                return new ScripCheck(ScripVerdict.Exceeds, itemId, currency, s.Held, s.Cap, high, pend, null);

            if (pend > 0 && (ulong)high + pend > remaining)
                waiting ??= new ScripCheck(ScripVerdict.WaitPending, itemId, currency, s.Held, s.Cap, high, pend, null);
        }

        if (waiting is { } wait) return wait;
        if (unknownReason != null)
            return new ScripCheck(ScripVerdict.Unknown, unknownItem, 0, 0, 0, 0, 0, unknownReason);

        return new ScripCheck(ScripVerdict.Fits, 0, 0, 0, 0, 0, 0, null);

        static ScripCheck Unknown(string reason) => new(ScripVerdict.Unknown, 0, 0, 0, 0, 0, 0, reason);
    }
}
