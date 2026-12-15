using TCToolbox.Core;

namespace TCToolbox;

/// <summary><see cref="Modules.TradeFillGear"/> 的設定。</summary>
public sealed class TradeFillGearConfig
{
    /// <summary>要挑哪些裝備；預設只挑能繳稀有品籌備的。</summary>
    public TradeGearScope Scope { get; set; } = TradeGearScope.ExpertDelivery;
}
