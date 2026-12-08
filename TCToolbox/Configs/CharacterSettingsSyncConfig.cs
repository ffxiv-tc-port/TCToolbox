using System.Collections.Generic;
using TCToolbox.Core;

namespace TCToolbox;

/// <summary><see cref="Modules.CharacterSettingsSync"/> 的設定。</summary>
/// <remarks>集合一律預設空的：Dalamud 讀設定時把 JSON 的元素加進既有集合，預設帶元素會越讀越多。</remarks>
public sealed class CharacterSettingsSyncConfig
{
    /// <summary>來源角色的 content id；0＝還沒選。</summary>
    public ulong SourceCid { get; set; }

    public List<CharacterSyncTargetConfig> Targets { get; set; } = [];

    /// <summary>登入過的角色：content id → 「名稱＠伺服器」。</summary>
    public Dictionary<ulong, string> KnownNames { get; set; } = [];

    /// <summary>每個目標保留幾份「同步前」快照（讀取時 Clamp 到 3～20）。</summary>
    public int KeepSnapshots { get; set; } = 5;

    /// <summary>登入其他角色後自動同步；關掉就只剩「立即同步」。</summary>
    public bool AutoSync { get; set; } = true;
}

public sealed class CharacterSyncTargetConfig
{
    public ulong Cid { get; set; }

    public List<CharacterSyncItem> Items { get; set; } = [];

    /// <summary>使用者看過「哪些檔會被蓋」的確認並按了確認。沒確認的目標一律不寫。</summary>
    public bool Confirmed { get; set; }

    /// <summary>最近一次真的跑到這個目標的時間（UTC ticks；0＝還沒有）。</summary>
    public long LastRunUtcTicks { get; set; }

    /// <summary>最近一次有檔被寫入的時間（UTC ticks；0＝還沒有）。</summary>
    public long LastWrittenUtcTicks { get; set; }

    /// <summary>最近一次整個目標沒做的原因（<c>null</c>＝有跑）。</summary>
    public string? LastProblem { get; set; }

    /// <summary>最近一次每個項目的結果（給列上與 tooltip 顯示）。</summary>
    public Dictionary<CharacterSyncItem, CharacterSyncItemState> LastItems { get; set; } = [];

    /// <summary>每個項目上次送達的來源內容雜湊。</summary>
    public Dictionary<CharacterSyncItem, string> DeliveredSha { get; set; } = [];
}

public sealed class CharacterSyncItemState
{
    public CharacterSyncOutcomeKind Kind { get; set; }
    public string Detail { get; set; } = string.Empty;
}
