using System;
using System.Collections.Generic;

namespace TCToolbox.Core;

/// <summary>一位僱員的裝備快照：只存 ItemId／HQ／容器編號與格號這類值，不存任何原生指標。</summary>
public sealed class RetainerGearSnapshot
{
    public ulong RetainerId { get; set; }

    /// <summary>記下時的職業；和現在不同＝快照作廢（身上的裝備可能已經不一樣）。</summary>
    public int Job { get; set; }

    public DateTime CapturedUtc { get; set; }

    /// <summary>僱員身上（Container 不用，Slot＝裝備格號）。</summary>
    public List<RetainerGearSnapshotItem> Equipped { get; set; } = [];

    public bool BagKnown { get; set; }

    /// <summary>僱員背包裡的裝備（只存裝備類道具）。</summary>
    public List<RetainerGearSnapshotItem> Bag { get; set; } = [];

    /// <summary>出售列表有讀到；沒讀到＝珍稀物品判不出。</summary>
    public bool MarketKnown { get; set; }

    /// <summary>僱員身上、背包、出售列表的全部 ItemId（判珍稀）。</summary>
    public List<uint> Held { get; set; } = [];
}

public sealed class RetainerGearSnapshotItem
{
    /// <summary>原生容器編號（InventoryType 的整數值）。</summary>
    public int Container { get; set; }

    public int Slot { get; set; }

    public uint Id { get; set; }

    public bool Hq { get; set; }
}
