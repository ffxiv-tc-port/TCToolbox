using System;

namespace TCToolbox.Core;

/// <summary>遊戲不讓這一格交易給其他玩家的原因（可同時多項）。</summary>
[Flags]
public enum TradeRefusal : byte
{
    None = 0,

    /// <summary>道具表標成不可交易。</summary>
    Untradable = 1,

    /// <summary>精煉度不是 0（LogMessage 31「該道具無法交易給其他玩家」）。</summary>
    Spiritbond = 2,

    /// <summary>耐久度不滿 100%（LogMessage 41）。</summary>
    Damaged = 4,

    /// <summary>有投影（LogMessage 4313「投影後的裝備無法交易給他人」）。</summary>
    Glamoured = 8,
}

/// <summary>一鍵放入交易欄要挑哪些裝備。零值＝預設（只挑能繳稀有品籌備的）。</summary>
public enum TradeGearScope
{
    ExpertDelivery = 0,
    AllTradable = 1,
}

/// <summary>交易視窗一鍵放入裝備的判斷（純函式，不碰 Dalamud）。</summary>
/// <remarks>
/// 契約：格子層級的三條＝遊戲交易檢查函式的條件（台服 7.3 執行檔離線讀出，與 Marketbuddy 的 MarketRefusalRules 同義）；
/// 籌備資格＝AutoRetainer 稀有品繳交的判定式（裝備類別＋綠／藍／粉稀有度＋可分解）。
/// </remarks>
public static class TradeGearRules
{
    /// <summary>交易欄可放道具的格數（第 6 格是 Gil）。</summary>
    public const int TradeItemSlots = 5;

    /// <summary>耐久度滿值（100%）；沒有耐久度的道具也是這個值。</summary>
    public const ushort FullCondition = 30000;

    public static TradeRefusal OfSlot(bool isUntradable, ushort spiritbondOrCollectability, ushort condition, uint glamourId)
    {
        var r = TradeRefusal.None;
        if (isUntradable) r |= TradeRefusal.Untradable;
        if (spiritbondOrCollectability != 0) r |= TradeRefusal.Spiritbond;
        if (condition < FullCondition) r |= TradeRefusal.Damaged;
        if (glamourId != 0) r |= TradeRefusal.Glamoured;
        return r;
    }

    /// <summary>武器、工具、防具、飾品的 ItemUICategory（與 AutoRetainer GearUICategories 同一組；39＝停止流通道具不算）。</summary>
    public static bool IsGearCategory(uint itemUiCategory) => itemUiCategory is
        (>= 1 and <= 38) or (>= 40 and <= 43) or 84 or (>= 87 and <= 89) or (>= 96 and <= 99) or (>= 105 and <= 111);

    /// <summary>能拿去繳稀有品籌備：裝備類別、稀有度綠（2）／藍（3）／粉（7）、可分解。</summary>
    public static bool IsExpertDeliveryGear(uint itemUiCategory, byte rarity, uint desynth) =>
        IsGearCategory(itemUiCategory) && rarity is (2 or 3 or 7) && desynth != 0;

    public static bool InScope(TradeGearScope scope, uint itemUiCategory, byte rarity, uint desynth) => scope switch
    {
        TradeGearScope.AllTradable => IsGearCategory(itemUiCategory),
        _ => IsExpertDeliveryGear(itemUiCategory, rarity, desynth),
    };

    /// <summary>給說明框用的原因（多項時取第一項，順序同 <see cref="TradeRefusal"/> 的位元順序）。</summary>
    public static string Describe(TradeRefusal r) =>
        (r & TradeRefusal.Untradable) != 0 ? "不可交易的道具"
        : (r & TradeRefusal.Spiritbond) != 0 ? "有精煉度"
        : (r & TradeRefusal.Damaged) != 0 ? "耐久度不滿 100%"
        : (r & TradeRefusal.Glamoured) != 0 ? "有武具投影"
        : "可以交易";

    /// <summary>單一原因（<see cref="Describe"/> 取的那一項），給分類計數用。</summary>
    public static TradeRefusal Primary(TradeRefusal r) =>
        (r & TradeRefusal.Untradable) != 0 ? TradeRefusal.Untradable
        : (r & TradeRefusal.Spiritbond) != 0 ? TradeRefusal.Spiritbond
        : (r & TradeRefusal.Damaged) != 0 ? TradeRefusal.Damaged
        : (r & TradeRefusal.Glamoured) != 0 ? TradeRefusal.Glamoured
        : TradeRefusal.None;
}
