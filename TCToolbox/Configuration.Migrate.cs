using System.Collections.Generic;

namespace TCToolbox;

public sealed partial class Configuration
{
    /// <summary>
    /// 一次性的設定結構遷移。<b>載入之後、模組建立之前</b>呼叫。
    /// </summary>
    /// <remarks>
    /// 🔴 改欄位名時舊鍵會變成孤兒被靜默丟掉、新鍵吃預設值；<b>改欄位語意卻沿用舊欄位名</b>更糟——舊值會被原封不動當成新語意用。
    /// 🔑 欄位語意改變時要<b>同時改欄位名</b>（例如 <c>EdgeOffsetX</c>／<c>CenterOffsetY</c>），讓舊鍵自然孤兒化去吃新預設。
    /// </remarks>
    public void Migrate()
    {
        if (Version >= CurrentVersion) return;

        var from = Version;

        // 播種只屬於 v3 → v4：之後的升級再播一次，會把使用者自己關掉的模組重新打開。
        var seeded = from < 4 ? SeedDefaultOnModules(DefaultOnModules) : [];
        if (from < 6) seeded.AddRange(SeedDefaultOnModules(DefaultOnModulesV6));
        if (from < 7) seeded.AddRange(SeedDefaultOnModules(DefaultOnModulesV7));
        if (from < 8) seeded.AddRange(SeedDefaultOnModules(DefaultOnModulesV8));

        Version = CurrentVersion;
        Save();

        // 使用者回報用：設定被動過就一定要留下痕跡。
        Svc.Log.Information(
            $"[TCToolbox] 設定結構升級 v{from} → v{CurrentVersion}"
            + (seeded.Count > 0 ? $"；預設啟用了 {string.Join("、", seeded)}" : "（沒有需要遷移的舊值）"));
    }

    /// <summary>v4 起「預設開著」的模組。🔴 只准放<b>純顯示</b>、不碰遊戲狀態的模組。</summary>
    private static readonly string[] DefaultOnModules =
    [
        Modules.PluginUpdateNotice.ModuleInternalName,
        Modules.WeeklyBingoAdvisor.ModuleInternalName,
    ];

    /// <summary>v6 起預設開著的模組（同一條規則：只准純顯示／只寫 log）。</summary>
    private static readonly string[] DefaultOnModulesV6 =
    [
        Modules.AppraisalDiagnostics.ModuleInternalName,
    ];

    /// <summary>v7 起預設開著的模組。不碰遊戲狀態，只讀插件設定檔、把備份寫到插件設定資料夾以外。</summary>
    private static readonly string[] DefaultOnModulesV7 =
    [
        Modules.PluginConfigBackup.ModuleInternalName,
    ];

    /// <summary>v8 起預設開著的模組（純顯示：商店開著時的備料提示，不買不按）。</summary>
    private static readonly string[] DefaultOnModulesV8 =
    [
        Modules.DarkMatterRestockHint.ModuleInternalName,
    ];

    /// <summary>把 <paramref name="names"/> 寫進 <see cref="EnabledModules"/>，回傳真的加進去的名字。</summary>
    /// <remarks>
    /// 契約：<b>只加不刪</b>，只在該鍵不在清單裡時加，清單裡其他東西一律不碰。
    /// ⚠️ 停用＝直接從清單移除（沒有 DisabledModules 也沒有旗標），所以「從沒開過」與
    /// 「開過又自己關掉」分不開；使用者已裁決按「缺鍵就加」處理。
    /// </remarks>
    private List<string> SeedDefaultOnModules(string[] names)
    {
        List<string> added = [];
        foreach (var name in names)
        {
            if (EnabledModules.Add(name)) added.Add(name);
        }

        return added;
    }
}
