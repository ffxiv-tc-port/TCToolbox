using System.Collections.Generic;
using TCToolbox.Core;

namespace TCToolbox;

/// <summary><see cref="Modules.PluginConfigBackup"/> 的設定。</summary>
public sealed class PluginConfigBackupConfig
{
    /// <summary>至少保留最新的幾份（值域 3～30，讀取時 Clamp）。</summary>
    public int KeepRecent { get; set; } = 5;

    /// <summary>最近幾天每天保留一份（值域 1～60，讀取時 Clamp）。</summary>
    public int KeepDays { get; set; } = 7;

    /// <summary>同時備份遊戲本體的使用者設定資料夾（只讀，備份另存、不寫回）。保留份數與插件設定共用上面兩個值。</summary>
    public bool BackupGameUserData { get; set; } = true;

    /// <summary>使用者說過「這是我自己改的」的檔：相對路徑 → 當時的大小與修改時間。檔案再變動就失效。</summary>
    public Dictionary<string, ConfigBackupAck> Acknowledged { get; set; } = [];
}
