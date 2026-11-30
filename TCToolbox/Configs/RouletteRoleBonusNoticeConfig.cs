using System.Collections.Generic;

namespace TCToolbox;

/// <summary><see cref="Modules.RouletteRoleBonusNotice"/> 的設定。</summary>
public sealed class RouletteRoleBonusNoticeConfig
{
    /// <summary>要通知的隨機任務（ContentRoulette 列號）。空＝還沒選，什麼都不通知。</summary>
    public HashSet<uint> Roulettes { get; set; } = [];

    public bool Tank { get; set; } = true;
    public bool Healer { get; set; } = true;
    public bool Dps { get; set; } = true;
}
