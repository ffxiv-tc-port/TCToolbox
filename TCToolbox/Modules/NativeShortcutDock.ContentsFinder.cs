using System.Collections.Generic;
using Dalamud.Bindings.ImGui;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using TCToolbox.Core;

namespace TCToolbox.Modules;

/// <summary>任務搜尋器下方：「AutoDuty：跑選中的副本」與「開 AutoDuty」。</summary>
/// <remarks>
/// 🔴 <c>AutoDuty.Run</c> 的輪數一律傳 0：AutoDuty 收到 0 就照使用者自己的 <c>LoopTimes</c> 跑、不寫設定；
/// 傳大於 0 的數字會被它寫回 <c>LoopTimes</c>。模式也不動（IPC 版 Run 不改 <c>DutyModeEnum</c>，指令版 <c>/autoduty run</c> 會改）。
/// 選中副本的讀法與 DailyDuty <c>CollectableController</c> 相同（<c>AgentContentsFinder.SelectedDuty</c>）；跨 repo grep <c>SelectedDuty</c> 同步。
/// </remarks>
public sealed unsafe partial class NativeShortcutDock
{
    private static readonly string[] AutoDutyVerbs = ["/autoduty"];

    /// <summary>模式與輪數多久問一次 AutoDuty（它用反射讀設定，問太勤沒有意義）。</summary>
    private const long AutoDutyConfigPollMs = 2_000;

    private const int MaxDutyNameChars = 18;

    // ── 選中的副本：Draw 每幀讀 agent 的純量欄位，名稱與區域照 CFC 列號快取 ──

    private uint selectedCfc;

    private uint cachedCfc;

    private string cachedDutyName = string.Empty;

    private uint cachedTerritory;

    // ── AutoDuty 輪詢快照（null＝問不到）──

    private bool? autoDutyLoaded;

    private bool? autoDutyStopped;

    private string autoDutyMode = string.Empty;

    private string autoDutyLoops = string.Empty;

    private long autoDutyConfigPolledAt;

    /// <summary>GetConfig 回過空字串（欄位名對不上）就這次啟用不再問：對方每次都會記一行 Error。</summary>
    private bool autoDutyConfigUnavailable;

    /// <summary>區域 → 有沒有路徑檔。路徑檔在執行中可能更新，所以每次換選取都重問。</summary>
    private readonly Dictionary<uint, bool> pathByTerritory = [];

    private void ResetContentsFinder()
    {
        selectedCfc = 0;
        cachedCfc = 0;
        cachedDutyName = string.Empty;
        cachedTerritory = 0;
        autoDutyLoaded = null;
        autoDutyStopped = null;
        autoDutyMode = string.Empty;
        autoDutyLoops = string.Empty;
        autoDutyConfigPolledAt = 0;
        autoDutyConfigUnavailable = false;
        pathByTerritory.Clear();
    }

    /// <summary>讀任務搜尋器目前選取的一般副本；隨機任務或沒選回 0。只讀結構欄位，不保存指標。</summary>
    private static uint ReadSelectedCfc()
    {
        var agent = AgentContentsFinder.Instance();
        if (agent == null) return 0;

        var selected = agent->SelectedDuty;
        return selected.ContentType == ContentsId.ContentsType.Regular ? selected.Id : 0;
    }

    private void DrawContentsFinderButtons()
    {
        var cfc = ReadSelectedCfc();
        if (cfc != selectedCfc)
        {
            selectedCfc = cfc;
            pathByTerritory.Clear();
        }

        if (cfc != cachedCfc)
        {
            cachedCfc = cfc;
            cachedDutyName = cfc == 0 ? string.Empty : DutySupportData.GetDutyName(cfc);
            cachedTerritory = cfc == 0 ? 0 : DutySupportData.GetTerritoryType(cfc);
        }

        var name = cachedDutyName.Length > 0 ? cachedDutyName : cfc == 0 ? string.Empty : $"副本 {cfc}";
        var label = cfc == 0 ? "AutoDuty：（沒選副本）" : $"AutoDuty：{Shorten(name)}";

        if (DockButton($"{label}###adRun", AutoDutyBlocker(cfc), AutoDutyTooltip(cfc, name)))
            Press(DockWindow.ContentsFinder, label, DockAction.AutoDutyRun, id: cfc);

        ImGui.SameLine();
        CommandButton(DockWindow.ContentsFinder, "開 AutoDuty", "/autoduty", AutoDutyVerbs, "開啟 AutoDuty 主視窗。");
    }

    private static string Shorten(string name) =>
        name.Length <= MaxDutyNameChars ? name : name[..(MaxDutyNameChars - 1)] + "…";

    /// <summary>現在不能按的原因；可以按回 <see langword="null"/>。</summary>
    private string? AutoDutyBlocker(uint cfc)
    {
        if (autoDutyLoaded == null) return "正在確認 AutoDuty 有沒有載入…";
        if (autoDutyLoaded == false) return "AutoDuty 沒有安裝或沒有載入";
        if (cfc == 0) return "先在任務搜尋器選一個副本（隨機任務不行）";
        if (cachedTerritory == 0) return "查不到這個副本在哪個區域";
        if (autoDutyStopped == null) return "問不到 AutoDuty 現在有沒有在跑";
        if (autoDutyStopped == false) return "AutoDuty 正在跑，先停下來";
        if (!pathByTerritory.TryGetValue(cachedTerritory, out var hasPath)) return "正在問 AutoDuty 有沒有這個副本的路徑…";
        return hasPath ? null : "AutoDuty 沒有這個副本的路徑檔";
    }

    private string AutoDutyTooltip(uint cfc, string name)
    {
        var mode = autoDutyMode.Length > 0 ? DescribeAutoDutyMode(autoDutyMode) : "？（問不到）";
        var loops = autoDutyLoops.Length > 0 ? autoDutyLoops : "？";
        var text = (cfc == 0 ? "請 AutoDuty 跑任務搜尋器裡選中的副本。" : $"請 AutoDuty 跑「{name}」。")
                   + $"\nAutoDuty 目前模式：{mode}；輪數照你在 AutoDuty 設定的 {loops} 輪。"
                   + "\n按下不會改你的 AutoDuty 設定（模式、輪數都照原樣）。";

        if (cfc != 0 && autoDutyMode == "Support" && !DutySupportData.HasSupportMode(cfc))
            text += "\n⚠ 這個副本沒有劇情輔助器，AutoDuty 目前是劇情輔助器模式，可能會卡住；請先到 AutoDuty 換模式。";

        return text;
    }

    private static string DescribeAutoDutyMode(string mode) => mode switch
    {
        "Support" => "劇情輔助器",
        "Trust" => "親信戰友",
        "Squadron" => "冒險者分隊",
        "Regular" => "一般（排任務搜尋器）",
        "Trial" => "討伐殲滅戰",
        "Raid" => "大型任務",
        "Variant" => "多變迷宮",
        "None" => "還沒選模式",
        _ => mode,
    };

    private void PollContentsFinder()
    {
        autoDutyLoaded = PluginPresence.IsLoaded("AutoDuty");
        if (autoDutyLoaded != true)
        {
            autoDutyStopped = null;
            return;
        }

        autoDutyStopped = AutoDutyIpc.TryIsStopped(out var stopped) ? stopped : null;

        var territory = cachedTerritory;
        if (territory != 0 && !pathByTerritory.ContainsKey(territory)
            && AutoDutyIpc.TryContentHasPath(territory, out var hasPath))
            pathByTerritory[territory] = hasPath;

        var now = System.Environment.TickCount64;
        if (autoDutyConfigUnavailable || (autoDutyConfigPolledAt != 0 && now - autoDutyConfigPolledAt < AutoDutyConfigPollMs)) return;
        autoDutyConfigPolledAt = now;

        autoDutyMode = AutoDutyIpc.TryGetConfig("DutyModeEnum", out var mode) ? mode : string.Empty;
        autoDutyLoops = AutoDutyIpc.TryGetConfig("LoopTimes", out var loops) ? loops : string.Empty;
        if (autoDutyMode.Length == 0 && autoDutyLoops.Length == 0) autoDutyConfigUnavailable = true;
    }

    /// <summary>重新檢查一遍，都過了才請 AutoDuty 跑；輪數傳 0（＝照使用者的設定，不寫回）。</summary>
    private void ExecuteAutoDutyRun(PendingPress press)
    {
        const string action = "AutoDuty.Run";
        var cfc = press.Id;

        if (PluginPresence.IsLoaded("AutoDuty") != true)
        {
            Fail(press, action, "AutoDuty 沒有安裝或沒有載入");
            return;
        }

        if (ReadSelectedCfc() != cfc)
        {
            Fail(press, action, "任務搜尋器選的副本已經換了，請再按一次");
            return;
        }

        var territory = DutySupportData.GetTerritoryType(cfc);
        if (territory == 0)
        {
            Fail(press, action, $"查不到副本 {cfc} 的區域");
            return;
        }

        if (!AutoDutyIpc.TryIsStopped(out var stopped))
        {
            Fail(press, action, "問不到 AutoDuty 現在有沒有在跑");
            return;
        }

        if (!stopped)
        {
            Fail(press, action, "AutoDuty 正在跑，先停下來");
            return;
        }

        if (!AutoDutyIpc.TryContentHasPath(territory, out var hasPath) || !hasPath)
        {
            Fail(press, action, "AutoDuty 沒有這個副本的路徑檔");
            return;
        }

        var runOk = AutoDutyIpc.TryRun(territory, 0, false, out var runError);

        // AutoDuty 在框架執行緒上就地執行 Run：回來時還停著＝沒有開始。
        if (!AutoDutyIpc.TryIsStopped(out var stillStopped))
        {
            Log(press, $"{action}({territory}, 0, false)", "已交給 AutoDuty，但之後問不到它有沒有開跑");
            return;
        }

        if (stillStopped)
        {
            Fail(press, $"{action}({territory}, 0, false)",
                 runOk ? "AutoDuty 收下指令但沒有開跑（原因在 AutoDuty 的紀錄裡）" : $"AutoDuty 沒有開跑：{runError}");
            return;
        }

        Log(press, $"{action}({territory}, 0, false)",
            $"已開跑（CFC {cfc}，模式 {autoDutyMode}，輪數照設定 {autoDutyLoops}）{(runOk ? string.Empty : $"；對方回報例外：{runError}")}");
    }
}
