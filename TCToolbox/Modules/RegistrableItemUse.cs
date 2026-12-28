using System;
using System.Collections.Generic;
using System.Linq;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;
using TCToolbox.Core;
using TcUiKit;

// IUnlockState 在我方釘住的 Dalamud（API13）標為評估中；艦隊的 Dalamud 由我們自己出，換版時隨建置一起驗。
#pragma warning disable Dalamud001

namespace TCToolbox.Modules;

/// <summary>
/// 把背包裡還沒登錄的登錄類道具（寵物、坐騎、樂譜、幻卡、秘笈…）一件一件用掉。
/// </summary>
/// <remarks>
/// 設計參考 Nexaii/Mogmail（AGPL-3.0）的 Pop，依台服重寫：分類只看 <c>ItemAction.Type</c>（遊戲表），
/// 「已登錄」問遊戲自己的解鎖狀態（Dalamud <c>IUnlockState</c>），不寫死道具名或道具編號。
/// 契約：只在使用者按「開始」後跑、狀態不存檔；前一件確定用掉（背包數量變少或已登錄）才排下一件；
/// 失敗退避重試、滿次跳過；有停止鈕並接全艦隊急停。刻意不做「收信後自動使用」：那是事件驅動的接手鏈。
/// </remarks>
public sealed unsafe class RegistrableItemUse : TcModule
{
    public override string InternalName => "RegistrableItemUse";

    public override string DisplayName => "登錄道具一鍵使用";

    public override string Description =>
        "列出背包裡還沒登錄的寵物、坐騎、管弦樂琴樂譜、九宮幻卡、製作秘笈等登錄類道具，按「開始」後一件一件使用。" +
        "已經登錄過的會跳過；每件都等前一件真的用掉才繼續，用不掉就重試幾次後跳過。";

    public override ModuleCategory Category => ModuleCategory.Inventory;

    public override bool IsManualTrigger => true;

    public override bool HasConfigUI => true;

    /// <summary>
    /// 處理的分類：<c>ItemAction.Type</c> → 顯示名。與 Dalamud <c>IUnlockState.IsItemUnlockable</c> 認得的 13 類相同；
    /// 名稱取自台服道具名的慣用字首。軍票兌換券（41120）不是登錄類，刻意不列。
    /// </summary>
    private static readonly (ushort Type, string Label)[] Categories =
    [
        (853, "寵物"),
        (1322, "坐騎"),
        (1013, "陸行鳥裝甲"),
        (25183, "管弦樂琴樂譜"),
        (3357, "九宮幻卡"),
        (2136, "製作秘笈"),
        (4107, "傳承錄"),
        (2633, "解鎖類（情感動作、髮型、詳細地圖等）"),
        (20086, "時尚配飾"),
        (37312, "臉部配件"),
        (29459, "肖像教材"),
        (43141, "調查記錄"),
        (43142, "靈魂碎晶"),
    ];

    /// <summary>每件最多嘗試幾次（每次失敗後退避 <see cref="BackoffMs"/>×次數）。</summary>
    private const int MaxAttempts = 3;

    private const int BackoffMs = 1_000;

    /// <summary>送出使用後，等「背包數量變少或已登錄」的上限；讀條與動畫鎖期間不計時。</summary>
    private const int ResultTimeoutMs = 10_000;

    /// <summary>遊戲說「現在不能用」（GetActionStatus≠0）時最多等多久就跳過這一件。</summary>
    private const int StatusWaitMs = 3_000;

    private RegistrableItemUseConfig Config => Plugin.Instance.Config.RegistrableItemUse;

    private IUnlockState? unlockState;

    private readonly YesAlreadyBotherLease confirmLease = new(UiHelper.SelectYesnoAddonName);

    private enum UnlockKnown { NotUnlocked, Unlocked, Unknown }

    private sealed record Candidate(uint ItemId, string Name, ushort Type, int Count, UnlockKnown State);

    /// <summary>上次掃描結果（只給畫面看；開始時一律重掃）。</summary>
    private List<Candidate> preview = [];

    private string previewNote = "尚未掃描。";

    /// <summary>跑完一輪後預覽已過時；下次畫設定頁時重掃（收尾含例外收尾，不在那裡重掃）。</summary>
    private bool previewStale;

    private enum Phase { Ready, Waiting }

    private bool running;
    private Phase phase;
    private readonly Queue<Candidate> targets = new();
    private Candidate? current;
    private int total;
    private int attempt;
    private int countBefore;
    private long firedAtMs;
    private long lastUseMs;
    private long backoffUntilMs;
    private long statusWaitStartMs;
    private long busyWaitStartMs;
    private bool confirmPressed;
    private int yesnoSetups;
    private YesAlreadyIpc.BotherPause? yesnoPause;
    private int usedCount;
    private readonly List<string> skipped = [];
    private string lastSummary = string.Empty;

    protected override void OnEnable()
    {
        // 拿不到就讓這個模組啟用失敗（不影響插件載入），不退回「當作都沒登錄」。
        unlockState ??= Svc.PluginInterface.GetService(typeof(IUnlockState)) as IUnlockState
                        ?? throw new InvalidOperationException("取得不到 IUnlockState，無法判斷道具是否已登錄。");

        ResetRun();
        Svc.Framework.Update += OnFrameworkUpdate;
        Svc.AddonLifecycle.RegisterListener(AddonEvent.PreSetup, UiHelper.SelectYesnoAddonName, OnYesnoPreSetup);
    }

    protected override void OnDisable()
    {
        Svc.Framework.Update -= OnFrameworkUpdate;
        Svc.AddonLifecycle.UnregisterListener(AddonEvent.PreSetup, UiHelper.SelectYesnoAddonName, OnYesnoPreSetup);
        ResetRun();
        confirmLease.Reset();
    }

    public override string? StopForFleetEmergency()
    {
        if (!running) return null;

        var used = usedCount;
        FinishRun($"已由全艦隊急停停止（已使用 {used} 件）。");
        return $"{DisplayName}（已使用 {used} 件）";
    }

    private void ResetRun()
    {
        running = false;
        phase = Phase.Ready;
        targets.Clear();
        current = null;
        total = 0;
        attempt = 0;
        usedCount = 0;
        skipped.Clear();
        backoffUntilMs = 0;
        statusWaitStartMs = 0;
        busyWaitStartMs = 0;
        ResetAttemptState();
    }

    private void ResetAttemptState()
    {
        confirmPressed = false;
        yesnoSetups = 0;
        yesnoPause = null;
    }

    #region 掃描

    private static string? CategoryLabel(ushort type)
    {
        var i = CategoryOrder(type);
        return i >= 0 ? Categories[i].Label : null;
    }

    private static int CategoryOrder(ushort type)
    {
        for (var i = 0; i < Categories.Length; i++)
            if (Categories[i].Type == type) return i;
        return -1;
    }

    /// <summary>這一件現在是不是已登錄；角色資料還沒載入或遊戲函式解不出來＝不知道。</summary>
    private UnlockKnown QueryUnlocked(in Item row)
    {
        try
        {
            if (unlockState == null || !Svc.PlayerState.IsLoaded) return UnlockKnown.Unknown;
            if (!unlockState.IsItemUnlockable(row)) return UnlockKnown.Unknown;
            return unlockState.IsItemUnlocked(row) ? UnlockKnown.Unlocked : UnlockKnown.NotUnlocked;
        }
        catch (InvalidOperationException)
        {
            return UnlockKnown.Unknown;
        }
    }

    /// <summary>走訪背包四頁，同款合併成一筆（不留任何原生指標）。</summary>
    private List<Candidate> ScanBags()
    {
        var result = new List<Candidate>();
        var manager = InventoryManager.Instance();
        if (manager == null) return result;

        var counts = new Dictionary<uint, int>();
        foreach (var type in InventoryScan.PlayerBags)
        {
            if (!InventoryScan.TryGet(manager, type, out var container)) continue;

            for (var i = 0; i < container->Size; i++)
            {
                var slot = container->GetInventorySlot(i);
                if (slot == null || slot->ItemId == 0) continue;
                counts[slot->ItemId] = counts.GetValueOrDefault(slot->ItemId) + slot->Quantity;
            }
        }

        var sheet = Svc.Data.GetExcelSheet<Item>();
        foreach (var (itemId, count) in counts)
        {
            if (sheet.GetRowOrDefault(itemId) is not { } row) continue;
            if (row.ItemAction.RowId == 0) continue;

            var actionType = row.ItemAction.Value.Type;
            if (CategoryLabel(actionType) == null) continue;

            var name = row.Name.ExtractText();
            if (string.IsNullOrEmpty(name)) continue;

            result.Add(new Candidate(itemId, name, actionType, count, QueryUnlocked(row)));
        }

        result.Sort(static (a, b) =>
        {
            var byType = CategoryOrder(a.Type).CompareTo(CategoryOrder(b.Type));
            return byType != 0 ? byType : a.ItemId.CompareTo(b.ItemId);
        });

        return result;
    }

    /// <summary>重掃背包；失敗只記一行、清空預覽，不往外擲（畫面與收尾都會呼叫）。</summary>
    private void RefreshPreview()
    {
        previewStale = false;
        try
        {
            preview = ScanBags();
        }
        catch (Exception ex)
        {
            Svc.Log.Warning(ex, $"[{InternalName}] 掃描背包失敗");
            preview = [];
            previewNote = "掃描失敗（詳見記錄）。";
            return;
        }

        var todo = preview.Count(c => c.State == UnlockKnown.NotUnlocked && !Config.DisabledActionTypes.Contains(c.Type));
        var done = preview.Count(c => c.State == UnlockKnown.Unlocked);
        var unknown = preview.Count(c => c.State == UnlockKnown.Unknown);
        previewNote = $"可使用 {todo} 款；已登錄 {done} 款（跳過）" + (unknown > 0 ? $"；無法判斷 {unknown} 款（跳過）" : string.Empty);
    }

    #endregion

    #region 執行

    private void StartRun()
    {
        if (running) return;

        if (GetBlockedReason() is { } reason)
        {
            lastSummary = $"不能開始：{reason}";
            return;
        }

        RefreshPreview();
        ResetRun();
        lastSkipped = [];

        foreach (var c in preview)
            if (c.State == UnlockKnown.NotUnlocked && !Config.DisabledActionTypes.Contains(c.Type))
                targets.Enqueue(c);

        total = targets.Count;
        if (total == 0)
        {
            lastSummary = "沒有需要使用的道具。";
            return;
        }

        running = true;
        lastSummary = string.Empty;
        Svc.Log.Information($"[{InternalName}] 使用者手動開始：{total} 款待使用（{previewNote}）。");
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        if (!running) return;

        try
        {
            Step();
        }
        catch (Exception ex)
        {
            Svc.Log.Error(ex, $"[{InternalName}] 執行時發生例外");
            FinishRun("已停止：發生例外（詳見記錄）。");
        }
    }

    private void Step()
    {
        if (GetBlockedReason() is { } reason)
        {
            FinishRun($"已停止：{reason}");
            return;
        }

        var inventory = InventoryManager.Instance();
        var actionManager = ActionManager.Instance();
        if (inventory == null || actionManager == null)
        {
            FinishRun("已停止：讀不到遊戲狀態。");
            return;
        }

        if (phase == Phase.Waiting)
        {
            StepWaiting(inventory, actionManager);
            return;
        }

        if (current == null)
        {
            if (targets.Count == 0)
            {
                FinishRun($"完成：使用 {usedCount} 件" + (skipped.Count > 0 ? $"，跳過 {skipped.Count} 件" : string.Empty) + "。");
                return;
            }

            current = targets.Dequeue();
            attempt = 0;
            statusWaitStartMs = 0;
        }

        StepReady(current, inventory, actionManager);
    }

    private void StepReady(Candidate target, InventoryManager* inventory, ActionManager* actionManager)
    {
        var now = Environment.TickCount64;
        if (now < backoffUntilMs) return;
        if (now - lastUseMs < Math.Max(200, Config.StepIntervalMs)) return;

        var count = inventory->GetInventoryItemCount(target.ItemId);
        if (count <= 0)
        {
            Skip("已不在背包");
            return;
        }

        if (Svc.Data.GetExcelSheet<Item>().GetRowOrDefault(target.ItemId) is not { } row)
        {
            Skip("道具表查不到");
            return;
        }

        switch (QueryUnlocked(row))
        {
            case UnlockKnown.Unlocked:
                Skip("已經登錄過");
                return;
            case UnlockKnown.Unknown:
                Skip("無法判斷是否已登錄");
                return;
        }

        // 前一件的讀條、動畫鎖：等，不算失敗。
        if (Svc.Condition[ConditionFlag.Casting] || actionManager->AnimationLock > 0f) return;

        // 互動中（信箱、商店）或別人的確認框還開著：等一下，久了就停，不靜默卡住。
        if (Svc.Condition[ConditionFlag.OccupiedInEvent] || UiHelper.IsAnyAddonReady(UiHelper.SelectYesnoAddonName))
        {
            if (busyWaitStartMs == 0) busyWaitStartMs = now;
            else if (now - busyWaitStartMs > StatusWaitMs)
                FinishRun("已停止：正在互動中或有確認框開著（例如信箱、商店），請先關掉再開始。");
            return;
        }

        busyWaitStartMs = 0;

        var status = actionManager->GetActionStatus(ActionType.Item, target.ItemId);
        if (status != 0)
        {
            if (statusWaitStartMs == 0)
            {
                statusWaitStartMs = now;
                Svc.Log.Information($"[{InternalName}] 「{target.Name}」（itemId={target.ItemId}）遊戲目前不允許使用（狀態碼 {status}），最多等 {StatusWaitMs} 毫秒。");
            }
            else if (now - statusWaitStartMs > StatusWaitMs)
            {
                Skip($"遊戲不允許使用（狀態碼 {status}）");
            }

            return;
        }

        statusWaitStartMs = 0;
        countBefore = count;
        ResetAttemptState();

        // 先進「等待」再送：確認框可能在 UseAction 呼叫當中就建立，PreSetup 要認得出這一件。
        phase = Phase.Waiting;
        firedAtMs = now;
        lastUseMs = now;
        attempt++;

        // extraParam 65535＝從背包挑一件，同 OpenAllCoffers。
        if (!actionManager->UseAction(ActionType.Item, target.ItemId, extraParam: 65535))
        {
            phase = Phase.Ready;
            Fail(target, "UseAction 回傳 false");
            return;
        }

        if (usedCount == 0 && attempt == 1)
            Svc.Log.Information($"[{InternalName}] 已送出第一件：「{target.Name}」（itemId={target.ItemId}，分類 {CategoryLabel(target.Type)}／{target.Type}，背包 {count} 個）。");
    }

    private void StepWaiting(InventoryManager* inventory, ActionManager* actionManager)
    {
        var target = current!;
        var now = Environment.TickCount64;

        var count = inventory->GetInventoryItemCount(target.ItemId);
        var row = Svc.Data.GetExcelSheet<Item>().GetRowOrDefault(target.ItemId);
        var unlocked = row is { } r && QueryUnlocked(r) == UnlockKnown.Unlocked;
        if (count < countBefore || unlocked)
        {
            usedCount++;
            Svc.Log.Information($"[{InternalName}] 已使用「{target.Name}」（{usedCount}/{total}；背包 {countBefore}→{count}、已登錄＝{unlocked}）。");
            phase = Phase.Ready;
            current = null;
            lastUseMs = now;
            return;
        }

        if (!HandleConfirm(target)) return;

        // 讀條、動畫鎖、確認框按下後還在收的期間不計時。
        if (Svc.Condition[ConditionFlag.Casting] || actionManager->AnimationLock > 0f || UiHelper.IsAnyAddonReady(UiHelper.SelectYesnoAddonName))
        {
            firedAtMs = now;
            return;
        }

        if (now - firedAtMs > ResultTimeoutMs)
        {
            phase = Phase.Ready;
            Fail(target, $"送出後 {ResultTimeoutMs / 1000} 秒內數量沒變少也沒登錄");
        }
    }

    /// <summary>
    /// 使用途中的確認框。回 <see langword="false"/>＝整輪已經停下來。
    /// </summary>
    /// <remarks>
    /// 按「是」的條件全部要成立：自動確認開著、這扇窗 PreSetup 當下 YesAlready 已讓開且只出現一扇、
    /// 內容含這件道具的名稱、按之前照名字重找到的還是同一扇。任何一條不成立就停下整輪、窗留給使用者。
    /// </remarks>
    private bool HandleConfirm(Candidate target)
    {
        var yesno = UiHelper.FindReadyAddon(UiHelper.SelectYesnoAddonName);
        if (yesno == null || confirmPressed) return true;

        var text = UiHelper.GetSelectYesnoText(yesno);
        if (text.Length == 0 || AddonPrompt.LooksMidUpdate(text)) return true;
        var shown = text.ReplaceLineEndings(" ");

        if (!Config.AutoConfirm)
            return Stop($"出現確認框，自動確認已關閉：「{shown}」");
        if (yesnoSetups != 1)
            return Stop($"使用「{target.Name}」後出現 {yesnoSetups} 扇確認框（應為 1），不按：「{shown}」");
        if (yesnoPause is not { } pause || pause == YesAlreadyIpc.BotherPause.Failed || !confirmLease.IsExclusive)
            return Stop($"確認不了 YesAlready 已讓開（{yesnoPause?.ToString() ?? "沒看到這扇確認框的 PreSetup"}），不按：「{shown}」");
        if (!text.ReplaceLineEndings("").Contains(target.Name, StringComparison.Ordinal))
            return Stop($"確認框內容沒有「{target.Name}」，不按：「{shown}」");

        var again = UiHelper.FindReadyAddon(UiHelper.SelectYesnoAddonName);
        if (again != yesno) return true;
        if (!UiHelper.TryFireCallback(again, true, 0)) return true;

        confirmPressed = true;
        Svc.Log.Information($"[{InternalName}] 確認框與「{target.Name}」相符（YesAlready：{pause}），已按「是」：「{shown}」");
        return true;
    }

    private bool Stop(string reason)
    {
        FinishRun($"已停止：{reason}");
        return false;
    }

    /// <summary>確認框的 PreSetup：只有本模組剛送出使用、等結果時才請 YesAlready 讓開，並記下這一刻的答案。</summary>
    private void OnYesnoPreSetup(AddonEvent type, AddonArgs args)
    {
        if (!running || phase != Phase.Waiting || confirmPressed) return;

        yesnoSetups++;
        try
        {
            confirmLease.RenewNow();
            yesnoPause = confirmLease.Last;
        }
        catch (Exception ex)
        {
            yesnoPause = YesAlreadyIpc.BotherPause.Failed;
            Svc.Log.Information($"[{InternalName}] 確認框 PreSetup 時請 YesAlready 讓開失敗（{ex.Message}），這扇不按。");
            return;
        }

        Svc.Log.Information($"[{InternalName}] 確認框 PreSetup（第 {yesnoSetups} 扇）：請 YesAlready 暫停「{UiHelper.SelectYesnoAddonName}」→ {yesnoPause}。");
    }

    private void Fail(Candidate target, string reason)
    {
        Svc.Log.Information($"[{InternalName}] 「{target.Name}」第 {attempt}/{MaxAttempts} 次沒有成功：{reason}。");

        if (attempt >= MaxAttempts)
        {
            Skip(reason);
            return;
        }

        backoffUntilMs = Environment.TickCount64 + (long)BackoffMs * attempt;
    }

    private void Skip(string reason)
    {
        if (current is { } target)
        {
            skipped.Add($"{target.Name}：{reason}");
            Svc.Log.Information($"[{InternalName}] 跳過「{target.Name}」（itemId={target.ItemId}）：{reason}。");
        }

        current = null;
        phase = Phase.Ready;
        attempt = 0;
        statusWaitStartMs = 0;
    }

    /// <summary>現在不能繼續的原因；<c>null</c>＝可以。</summary>
    private static string? GetBlockedReason()
    {
        if (AutomationGate.GetManualBasicBlockedReason() is { } basic)
            return basic;

        if (Svc.Condition[ConditionFlag.InCombat])
            return "戰鬥中。";

        if (Svc.Condition[ConditionFlag.OccupiedInQuestEvent] || Svc.Condition[ConditionFlag.Occupied33])
            return "正在進行中的事件裡。";

        return null;
    }

    private void FinishRun(string summary)
    {
        lastSummary = summary;
        var skippedLines = skipped.Count > 0 ? "\n" + string.Join("\n", skipped) : string.Empty;
        Svc.Log.Information($"[{InternalName}] {summary}{skippedLines}");

        if (Config.NotifyOnFinish)
            Svc.Chat.Print($"[TC Toolbox] 登錄道具一鍵使用：{summary}");

        lastSkipped = [.. skipped];
        ResetRun();
        previewStale = true;
    }

    private List<string> lastSkipped = [];

    #endregion

    public override void DrawConfig()
    {
        if (previewStale && !running) RefreshPreview();

        HelpText.Fold(
            "按「掃描背包」看有哪些還沒登錄的登錄類道具，取消勾選不想用的分類後按「開始」。" +
            "每件都等前一件真的用掉（數量變少或已登錄）才繼續；遊戲不允許使用、或重試 3 次仍用不掉的會跳過。" +
            "不會在收信、進區或登入時自己開始。");

        ImGui.Spacing();

        using (ImRaii.Disabled(running))
        {
            if (ImGui.Button("掃描背包"))
                RefreshPreview();

            ImGui.SameLine();
            if (ImGui.Button("開始"))
                StartRun();
        }

        ImGui.SameLine();
        using (ImRaii.Disabled(!running))
        {
            if (ImGui.Button("停止"))
                FinishRun($"已由使用者停止（已使用 {usedCount} 件）。");
        }

        if (running)
        {
            ImGui.SameLine();
            ImGui.TextColored(TcUi.ToneColor(TcTone.Caution),
                $"使用中…{(current is { } c ? $"「{c.Name}」" : string.Empty)}（{usedCount + skipped.Count}/{total}）");
        }

        ImGui.TextDisabled(previewNote);
        if (preview.Count > 0 && TcUi.Hovered())
        {
            var lines = preview.Select(c =>
                $"{CategoryLabel(c.Type)}｜{c.Name} ×{c.Count}｜" + c.State switch
                {
                    UnlockKnown.Unlocked => "已登錄",
                    UnlockKnown.NotUnlocked => Config.DisabledActionTypes.Contains(c.Type) ? "未登錄（分類已取消）" : "未登錄",
                    _ => "?（無法判斷）",
                });
            TcUi.Tooltip(string.Join("\n", lines));
        }

        if (lastSummary.Length > 0)
        {
            ImGui.TextDisabled($"上次結果：{lastSummary}");
            if (lastSkipped.Count > 0 && TcUi.Hovered())
                TcUi.Tooltip(string.Join("\n", lastSkipped));
        }

        ImGui.Separator();
        ImGui.TextUnformatted("使用的分類");

        using (ImRaii.Disabled(running))
        {
            for (var i = 0; i < Categories.Length; i++)
            {
                var (type, label) = Categories[i];
                var inBag = 0;
                foreach (var c in preview)
                    if (c.Type == type && c.State == UnlockKnown.NotUnlocked) inBag++;

                var enabled = !Config.DisabledActionTypes.Contains(type);
                if (i % 2 == 1) ImGui.SameLine(TcUi.Px(260f));
                if (ImGui.Checkbox($"{label}（{inBag}）##regItemType{type}", ref enabled))
                {
                    if (enabled) Config.DisabledActionTypes.Remove(type);
                    else Config.DisabledActionTypes.Add(type);
                    Plugin.Instance.Config.Save();
                }
            }
        }

        ImGui.Separator();

        ImGui.SetNextItemWidth(TcUi.Px(200f));
        var interval = Config.StepIntervalMs;
        if (ImGui.SliderInt("每件之間的間隔（毫秒）##regItemInterval", ref interval, 200, 3_000))
            Config.StepIntervalMs = Math.Clamp(interval, 200, 10_000);
        if (ImGui.IsItemDeactivatedAfterEdit())
            Plugin.Instance.Config.Save();

        var autoConfirm = Config.AutoConfirm;
        if (ImGui.Checkbox("自動按掉使用途中的確認框##regItemConfirm", ref autoConfirm))
        {
            Config.AutoConfirm = autoConfirm;
            Plugin.Instance.Config.Save();
        }
        if (TcUi.Hovered())
            TcUi.Tooltip(
                "只在本模組剛送出使用、等結果時才會按，而且確認框內容要含那件道具的名稱、YesAlready 要已讓開。\n" +
                "關掉的話，一出現確認框就停下來，窗留給你自己決定。");

        var notify = Config.NotifyOnFinish;
        if (ImGui.Checkbox("結束時在聊天欄報告##regItemNotify", ref notify))
        {
            Config.NotifyOnFinish = notify;
            Plugin.Instance.Config.Save();
        }
    }
}
