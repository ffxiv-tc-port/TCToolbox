using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Excel.Sheets;
using TCToolbox.Core;
using static TCToolbox.Core.CollectableScripBudget;

namespace TCToolbox.Modules;

/// <summary>
/// 收藏品一鍵全交：在「收藏品交易」視窗開著時，連續按遊戲自己的「交易」鈕，
/// 把目前分頁裡所有可交易的收藏品一次交完。
/// </summary>
/// <remarks>
/// 🔴 <b>純手動觸發</b>：開著模組但不去按按鈕，遊戲行為完全不變。刻意<b>不</b>做成
/// 「開啟視窗就自動交易」——收藏品交易是不可逆的道具消耗，必須由使用者當下按下才開始。
/// 🔴 <b>不自動確認任何對話框。</b>流程中只要出現 <c>SelectYesno</c> 就立刻停下並提示使用者，
/// 絕不代按「是」——收藏品交易一旦有確認框，那個框問的內容我們無法離線證明。
/// 工票上限：每按一下前用 <see cref="CollectableScripBudget"/> 判斷，會超過就停；讀不到額度就照舊交並提示一次。
/// </remarks>
public sealed unsafe class TradeAllCollectables : TcModule
{
    public override string InternalName => "TradeAllCollectables";

    public override string DisplayName => "收藏品一鍵全交";

    public override string Description =>
        "手動按鈕：「收藏品交易」視窗開著時，連續按遊戲自己的「交易」鈕，把目前分頁裡的收藏品全部交完。" +
        "一次交一件、可隨時停止；跳出確認框就會停下來讓你自己看；交下去會超過工票持有上限時也會先停下。不會自動執行。";

    public override ModuleCategory Category => ModuleCategory.Inventory;

    /// <inheritdoc/>
    /// <remarks>開著不按按鈕＝遊戲行為完全不變，所以是手動觸發。</remarks>
    public override bool IsManualTrigger => true;

    public override bool HasConfigUI => true;

    private const string ShopAddon = "CollectablesShop";

    /// <summary>「交易」按鈕的 node id（取不到元件就中止；按到的不是交易鈕則由 <see cref="StuckAbortThreshold"/> 收場）。</summary>
    private const uint TradeButtonNodeId = 51;

    /// <summary>診斷用：職業分頁按鈕的 node id 範圍（參考來源是國際服版面，台服待實機確認）。</summary>
    private const uint FirstTabNodeId = 3, LastTabNodeId = 13;

    /// <summary>診斷用：清單元件可能的 node id（兩個參考來源說法不同，兩個都記）。</summary>
    private static readonly uint[] ListNodeIds = [28, 31];

    /// <summary>診斷用清單版面：筆數在第 20 格、第 i 筆道具在 34+11i（同 <see cref="ShopDisplayRealItemIcon"/> 的假設）。</summary>
    private const int ListingCountIndex = 20, ListingFirstIndex = 34, ListingStride = 11, ListingMaxEntries = 500;

    /// <summary>
    /// 一次執行最多交幾件。
    /// </summary>
    /// <remarks>
    /// 🔴 這是<b>失控保險絲</b>不是業務規則：背包四頁總共 140 格，全部塞滿收藏品也只有 140 件。
    /// 真的撞到上限代表「按了但狀態沒變」我們沒偵測到，寧可停下讓使用者再按一次。
    /// </remarks>
    private const int MaxTradesPerRun = 200;

    /// <summary>連續幾次「按了但背包裡的收藏品數量沒變」就中止。</summary>
    /// <remarks>
    /// 🔑 這是本模組唯一不依賴 node id 的判準：交易成功一定會讓背包裡少一件收藏品。
    /// 完全沒變代表那一下按不動（或按到的根本不是交易鈕），再按下去只是空轉。
    /// </remarks>
    private const int StuckAbortThreshold = 3;

    /// <summary>上一件的工票還沒入帳、而剩餘額度又只放得下一件時，最多等多久。</summary>
    private const long PendingTimeoutMs = 5_000;

    private static readonly InventoryType[] PlayerBags =
        [InventoryType.Inventory1, InventoryType.Inventory2, InventoryType.Inventory3, InventoryType.Inventory4];

    private TradeAllCollectablesConfig Config => Plugin.Instance.Config.TradeAllCollectables;

    private bool running;
    private int tradesDone;
    private int stuckCount;
    private int lastCollectableCount = -1;
    private long runStartTick;
    private string lastSummary = string.Empty;

    private Dictionary<uint, Reward>? rewardTable;
    private bool rewardTableBuilt;
    private bool fallbackNotified;
    private bool yesnoLogged;
    private readonly HashSet<uint> bagCandidates = [];
    private readonly List<uint> listingScratch = [];
    private readonly Dictionary<byte, CurrencyState?> stepStates = [];

    // 已按下、還沒看到入帳的報酬（每種工票取候選最高），判斷時加進現有量。
    private readonly Dictionary<byte, uint> pendingRewards = [];
    private readonly Dictionary<byte, uint> pendingHeldBaseline = [];
    private readonly Dictionary<byte, uint> pendingRewardThisPress = [];
    private int pendingPresses;
    private int pendingBagBaseline = -1;
    private long pendingSinceTick;

    protected override void OnEnable()
    {
        ResetRun();
        Svc.Framework.Update += OnFrameworkUpdate;
    }

    protected override void OnDisable()
    {
        Svc.Framework.Update -= OnFrameworkUpdate;
        ResetRun();
        lastSummary = string.Empty;
    }

    private void ResetRun()
    {
        running = false;
        tradesDone = 0;
        stuckCount = 0;
        lastCollectableCount = -1;
        runStartTick = 0;
        fallbackNotified = false;
        yesnoLogged = false;
        ClearPending();
    }

    private void ClearPending()
    {
        pendingRewards.Clear();
        pendingHeldBaseline.Clear();
        pendingPresses = 0;
        pendingBagBaseline = -1;
        pendingSinceTick = 0;
    }

    private void OnFrameworkUpdate(IFramework framework)
    {
        if (!running) return;

        // 每一步之間留間隔：交易是真的送到伺服器的請求，太快沒有好處，
        // 使用者也需要來得及按「停止」。
        if (!Throttle.Pass("TradeAllCollectables-Step", Math.Max(100, Config.StepIntervalMs))) return;

        if (GetBlockedReason() is { } reason)
        {
            LogYesnoIfShown();
            FinishRun($"已中止：{reason}");
            return;
        }

        if (tradesDone >= MaxTradesPerRun)
        {
            FinishRun($"已達單次上限（{MaxTradesPerRun} 件）而停止，需要的話請再按一次。");
            return;
        }

        var addon = UiHelper.GetAddon(ShopAddon);
        if (!UiHelper.IsReady(addon))
        {
            FinishRun("已中止：「收藏品交易」視窗已關閉。");
            return;
        }

        var button = addon->GetComponentButtonById(TradeButtonNodeId);

        // 🔴 先確認 OwnerNode 非 null 再問 IsEnabled —— CS 的 IsEnabled 直接解參考
        //    AtkComponentBase.OwnerNode，沒有任何判空。順序寫反就是自找的存取違規。
        if (button == null || button->AtkComponentBase.OwnerNode == null)
        {
            FinishRun($"已中止：找不到「交易」按鈕（node id {TradeButtonNodeId}）。");
            Svc.Log.Information(
                $"[{InternalName}] CollectablesShop 上取不到 node id {TradeButtonNodeId} 的按鈕元件" +
                $"（button={(button == null ? "null" : "OwnerNode=null")}）——台服的 node id 可能與參考來源不同，請回報。");
            return;
        }

        if (!button->IsEnabled)
        {
            FinishRun(tradesDone == 0
                ? "目前沒有可以交易的收藏品（「交易」鈕是停用狀態）。"
                : $"完成：已交出 {tradesDone} 件。");
            return;
        }

        // 交易前先記下背包裡的收藏品件數，交易後拿它判斷這一下到底有沒有生效。
        var before = CountCollectables();

        if (!PassScripBudget(before)) return;

        switch (UiHelper.TryClickButton(addon, button))
        {
            case UiHelper.ButtonPressResult.Guarded:
                // 守衛擋下（CollectablesShop 是多次互動窗：同一實例的交易鈕 15 幀內剛按過）：
                // 等下一輪，不是中止。StepIntervalMs 拉到最低（100ms）時會落在這裡，實際節奏變成約 300ms 一件。
                return;
            case UiHelper.ButtonPressResult.Unavailable:
                FinishRun("已中止：「交易」按鈕目前按不動。");
                return;
        }

        tradesDone++;
        RecordPending(before);

        // ⚠️ 這裡不能馬上比對 before/after —— 交易是送給伺服器的請求，背包不會在同一幀更新。
        //    改成拿「上一輪按下之前的件數」跟「這一輪按下之前的件數」比：
        //    中間隔了一整個 StepIntervalMs，伺服器來得及回。
        if (lastCollectableCount >= 0 && before >= lastCollectableCount)
        {
            stuckCount++;
            Svc.Log.Information(
                $"[{InternalName}] 按下交易後背包收藏品件數沒有減少（第 {stuckCount} 次）：" +
                $"上一輪 {lastCollectableCount} → 這一輪 {before}。");

            if (stuckCount >= StuckAbortThreshold)
            {
                FinishRun($"已中止：連續 {StuckAbortThreshold} 次按下交易都沒有生效。");
                return;
            }
        }
        else
        {
            stuckCount = 0;
        }

        lastCollectableCount = before;
    }

    /// <summary>這一步可以按交易鈕嗎？<c>false</c>＝已停下或這一步先等。</summary>
    /// <remarks>
    /// 下一件是哪一件讀不到，所以候選＝背包裡所有收藏品（必是真正那件的超集），每種工票取最高報酬。
    /// 讀不到額度＝退回原本「不檢查上限」的行為，聊天欄提示一次。
    /// </remarks>
    private bool PassScripBudget(int bagCount)
    {
        stepStates.Clear();
        ClearPendingIfLanded(bagCount);

        var check = CollectBagCandidates(bagCandidates)
            ? Evaluate(bagCandidates, GetRewardTable(), ReadScripCached, pendingRewards)
            : new ScripCheck(ScripVerdict.Unknown, 0, 0, 0, 0, 0, 0, "背包讀不到");

        switch (check.Verdict)
        {
            case ScripVerdict.Exceeds:
            {
                var text =
                    $"已停止：再交會超過工票持有上限。{ScripName(check.Currency)} 現有 {check.Held}／上限 {check.Cap}，" +
                    $"「{ItemName(check.ItemId)}」最多會給 {check.Reward} 個（只剩 {(check.Cap > check.Held ? check.Cap - check.Held : 0)} 個空間）。" +
                    "先把工票用掉一些再交。";
                FinishRun(text, forceChat: true);
                return false;
            }
            case ScripVerdict.WaitPending:
                if (Environment.TickCount64 - pendingSinceTick <= PendingTimeoutMs) return false;
                FinishRun(
                    $"已中止：上一件的{ScripName(check.Currency)}超過 {PendingTimeoutMs / 1000} 秒沒有入帳，" +
                    $"剩餘額度又只放得下一件（現有 {check.Held}／上限 {check.Cap}），為了不超過上限先停下。",
                    forceChat: true);
                return false;
            case ScripVerdict.Unknown:
                if (!fallbackNotified)
                {
                    fallbackNotified = true;
                    Svc.Log.Information($"[{InternalName}] 讀不到工票額度（{check.Reason}），退回不檢查上限、照常交易。");
                    Svc.Chat.Print(
                        $"[TC Toolbox] 收藏品一鍵全交：讀不到工票額度（{check.Reason}），這次改回不檢查持有上限、照常交易。" +
                        "超過上限的工票會直接消失，請自己留意。");
                }
                return true;
            default:
                return true;
        }
    }

    /// <summary>上一批按下的交易都已入帳（背包少了那麼多件，且至少一種工票有變）就清掉待入帳量。</summary>
    private void ClearPendingIfLanded(int bagCount)
    {
        if (pendingPresses == 0) return;
        if (bagCount < 0 || pendingBagBaseline - bagCount < pendingPresses) return;

        if (pendingHeldBaseline.Count == 0)
        {
            ClearPending();
            return;
        }

        foreach (var (currency, baseline) in pendingHeldBaseline)
        {
            if (ReadScripCached(currency) is { } s && s.Held != baseline)
            {
                ClearPending();
                return;
            }
        }
    }

    private void RecordPending(int bagCountBeforePress)
    {
        var rewards = GetRewardTable();
        if (rewards == null) return;

        foreach (var itemId in bagCandidates)
        {
            if (!rewards.TryGetValue(itemId, out var r) || r.Currency is 0 or AmbiguousCurrency || r.HighReward == 0) continue;
            if (ReadScripCached(r.Currency) is not { } s) continue;

            pendingHeldBaseline.TryAdd(r.Currency, s.Held);
            var max = Math.Max(r.HighReward, pendingRewardThisPress.GetValueOrDefault(r.Currency));
            pendingRewardThisPress[r.Currency] = max;
        }

        foreach (var (currency, reward) in pendingRewardThisPress)
            pendingRewards[currency] = pendingRewards.GetValueOrDefault(currency) + reward;
        pendingRewardThisPress.Clear();

        if (pendingPresses == 0)
        {
            pendingBagBaseline = bagCountBeforePress;
            pendingSinceTick = Environment.TickCount64;
        }

        pendingPresses++;
    }

    /// <summary>這一步內同一種工票只讀一次，判斷與記錄用同一份數字。</summary>
    private CurrencyState? ReadScripCached(byte specialId)
    {
        if (stepStates.TryGetValue(specialId, out var cached)) return cached;

        var state = TryReadScrip(specialId, out var s, out _) ? s : (CurrencyState?)null;
        stepStates[specialId] = state;
        return state;
    }

    /// <summary>照 <see cref="CurrencyCapAlert"/> 的讀法：SpecialId→道具編號→現有量與上限。</summary>
    private static bool TryReadScrip(byte specialId, out CurrencyState state, out uint itemId)
    {
        state = default;
        itemId = 0;
        try
        {
            var manager = CurrencyManager.Instance();
            if (manager == null) return false;

            itemId = manager->GetItemIdBySpecialId(specialId);
            if (itemId == 0 || ItemName(itemId).Length == 0) return false;

            state = new CurrencyState(manager->GetItemCount(itemId), manager->GetItemMaxCount(itemId));
            return true;
        }
        catch (InvalidOperationException)
        {
            // CS 包裝在位址解不到時擲這個；當成讀不到。
            return false;
        }
    }

    private Dictionary<uint, Reward>? GetRewardTable()
    {
        if (rewardTableBuilt) return rewardTable;
        rewardTableBuilt = true;

        var rows = new List<(uint, byte, uint, uint, uint)>();
        foreach (var group in Svc.Data.GetSubrowExcelSheet<CollectablesShopItem>())
        {
            foreach (var row in group)
            {
                var itemId = row.Item.RowId;
                if (itemId == 0) continue;

                if (row.CollectablesShopRewardScrip.RowId == 0)
                {
                    rows.Add((itemId, 0, 0, 0, 0));
                    continue;
                }

                // 參照斷掉的列不放進表：那件道具會判成「不知道」，不會被當成不給工票。
                if (row.CollectablesShopRewardScrip.ValueNullable is not { } s) continue;
                rows.Add((itemId, (byte)s.Currency, s.LowReward, s.MidReward, s.HighReward));
            }
        }

        rewardTable = BuildRewardTable(rows);
        Svc.Log.Information(rewardTable == null
            ? $"[{InternalName}] 收藏品交易表內容不合理（{rows.Count} 列），工票上限檢查停用。"
            : $"[{InternalName}] 收藏品交易表載入 {rewardTable.Count} 種道具。");
        return rewardTable;
    }

    /// <summary>背包第 1～4 頁的收藏品道具編號；任何一頁讀不到回 <c>false</c>（候選不完整＝不能當超集用）。</summary>
    private static bool CollectBagCandidates(HashSet<uint> ids)
    {
        ids.Clear();
        var manager = InventoryManager.Instance();
        if (manager == null) return false;

        foreach (var bag in PlayerBags)
        {
            if (!InventoryScan.TryGet(manager, bag, out var container)) return false;

            for (var i = 0; i < container->Size; i++)
            {
                var item = container->GetInventorySlot(i);
                if (item == null || item->ItemId == 0) continue;
                if ((item->Flags & InventoryItem.ItemFlags.Collectable) != 0) ids.Add(item->ItemId % 500_000);
            }
        }

        return true;
    }

    private static string ItemName(uint itemId) =>
        Svc.Data.GetExcelSheet<Item>().GetRowOrDefault(itemId)?.Name.ExtractText() ?? string.Empty;

    private static string ScripName(byte specialId)
    {
        if (TryReadScrip(specialId, out _, out var itemId))
            return ItemName(itemId);
        return $"工票（SpecialId {specialId}）";
    }

    /// <summary>背包第 1～4 頁裡帶「收藏品」旗標的道具件數。</summary>
    /// <remarks>
    /// ⚠️ 這是<b>件數</b>不是堆疊數：收藏品每件各自帶收藏價值，遊戲本來就不讓它們疊在一起。
    /// 讀不到 <c>InventoryManager</c> 時回 <c>-1</c>（而不是 0）——
    /// 「不知道」跟「真的沒有」必須分得開，否則卡住判斷會誤觸發。
    /// </remarks>
    private static int CountCollectables()
    {
        var manager = InventoryManager.Instance();
        if (manager == null) return -1;

        var count = 0;
        foreach (var bag in PlayerBags)
        {
            if (!InventoryScan.TryGet(manager, bag, out var container)) continue;

            for (var i = 0; i < container->Size; i++)
            {
                var item = container->GetInventorySlot(i);
                if (item == null || item->ItemId == 0) continue;
                if ((item->Flags & InventoryItem.ItemFlags.Collectable) != 0) count++;
            }
        }

        return count;
    }

    /// <summary>現在不能交易的原因；<c>null</c>＝可以。</summary>
    private static string? GetBlockedReason()
    {
        if (AutomationGate.GetManualBasicBlockedReason() is { } basic)
            return basic;

        // 🔴 出現任何確認框就停手。我們無法離線證明那個框問的是什麼，
        //    而代按「是」的代價是不可逆的道具操作。
        if (UiHelper.IsAddonReady("SelectYesno"))
            return "跳出了確認框，請自行確認後再按一次。";

        if (!UiHelper.IsAddonReady(ShopAddon))
            return "請先開啟「收藏品交易」視窗。";

        return null;
    }

    /// <summary>確認框的原文：用來確認「超過上限」的提示是不是 SelectYesno。</summary>
    private void LogYesnoIfShown()
    {
        if (yesnoLogged || !UiHelper.IsAddonReady("SelectYesno")) return;
        yesnoLogged = true;
        Svc.Log.Information($"[{InternalName}] 交易中跳出確認框，內容：「{UiHelper.GetSelectYesnoText()}」（已交 {tradesDone} 件）");
    }

    /// <summary>
    /// 「收藏品交易」視窗的版面診斷（只讀）：AtkValues 格數與型別、清單、交易鈕與分頁按鈕的狀態。
    /// </summary>
    /// <remarks>給實機確認交易鈕、分頁按鈕與清單版面在台服的樣子；同一幀內取用，不保存任何指標。</remarks>
    private void LogShopLayout(bool full)
    {
        var addon = UiHelper.GetAddon(ShopAddon);
        if (!UiHelper.IsReady(addon))
        {
            Svc.Log.Information($"[{InternalName}] 版面診斷：「收藏品交易」視窗未就緒。");
            return;
        }

        var values = addon->AtkValues;
        int count = addon->AtkValuesCount;
        var listed = AtkValueDump.ReadListing(
            values, count, ListingCountIndex, ListingFirstIndex, ListingStride, ListingMaxEntries, listingScratch, out var complete);

        var nodes = new StringBuilder();
        nodes.Append("交易鈕 ").Append(DescribeNode(addon, TradeButtonNodeId));
        foreach (var id in ListNodeIds) nodes.Append("；清單 ").Append(DescribeNode(addon, id));

        Svc.Log.Information(
            $"[{InternalName}] 版面診斷（{(full ? "開始" : "結束")}）：AtkValues {count} 格{(values == null ? "（陣列 null）" : string.Empty)}；" +
            $"清單筆數（第 {ListingCountIndex} 格）{(listed < 0 ? "?" : listed.ToString())}{(listed >= 0 && !complete ? "（越界，不完整）" : string.Empty)}，" +
            $"道具 [{string.Join(",", listingScratch)}]；{nodes}");

        if (!full) return;

        var tabs = new StringBuilder();
        for (var id = FirstTabNodeId; id <= LastTabNodeId; id++)
        {
            if (id > FirstTabNodeId) tabs.Append("；");
            tabs.Append(DescribeNode(addon, id));
        }

        Svc.Log.Information($"[{InternalName}] 版面診斷：分頁按鈕 {tabs}");
        Svc.Log.Information($"[{InternalName}] 版面診斷：型別序列 {AtkValueDump.DescribeTypes(values, count)}");
        Svc.Log.Information($"[{InternalName}] 版面診斷：前 {ListingFirstIndex} 格 {AtkValueDump.DescribeValues(values, count, ListingFirstIndex)}");
    }

    /// <summary>「id:節點型別/元件種類 顯示|隱藏 啟用|停用 [勾選] [清單長度/選中]」；只讀欄位，元件種類先驗 uld 再轉型。</summary>
    private static string DescribeNode(AtkUnitBase* addon, uint nodeId)
    {
        var node = addon->GetNodeById(nodeId);
        if (node == null) return $"{nodeId}:無";

        var flags = node->NodeFlags;
        var sb = new StringBuilder();
        sb.Append(nodeId).Append(':').Append((ushort)node->Type)
          .Append(flags.HasFlag(NodeFlags.Visible) ? " 顯示" : " 隱藏")
          .Append(flags.HasFlag(NodeFlags.Enabled) ? " 啟用" : " 停用");

        if ((ushort)node->Type < 1000) return sb.ToString();

        var component = ((AtkComponentNode*)node)->Component;
        if (component == null || component->UldManager.LoadedState != AtkLoadState.Loaded ||
            component->UldManager.BaseType != AtkUldManagerBaseType.Component ||
            component->UldManager.Objects == null)
            return sb.Append(" 元件未載入").ToString();

        var kind = ((AtkUldComponentInfo*)component->UldManager.Objects)->ComponentType;
        sb.Append(' ').Append(kind);
        switch (kind)
        {
            case ComponentType.Button or ComponentType.CheckBox or ComponentType.RadioButton:
                if (((AtkComponentButton*)component)->IsChecked) sb.Append(" 勾選");
                break;
            case ComponentType.List or ComponentType.TreeList:
                var list = (AtkComponentList*)component;
                sb.Append(" 長度 ").Append(list->ListLength).Append(" 選中 ").Append(list->SelectedItemIndex);
                break;
        }

        return sb.ToString();
    }

    public override void DrawConfig()
    {
        var blockedReason = GetBlockedReason();

        if (running)
        {
            if (ImGui.Button("停止交易##tradeAllCollectables"))
                FinishRun($"已由使用者停止（已交出 {tradesDone} 件）。");

            ImGui.SameLine();
            ImGui.TextColored(new Vector4(1f, 0.85f, 0.35f, 1f), $"交易中… 已交出 {tradesDone} 件");
        }
        else
        {
            var blocked = blockedReason != null;
            if (blocked) ImGui.BeginDisabled();

            var clicked = ImGui.Button("開始全部交易##tradeAllCollectables");

            if (blocked) ImGui.EndDisabled();

            // ⚠️ 停用中的項目預設不回報 hover，要 AllowWhenDisabled 才問得到，
            //    否則「按鈕灰掉又沒有說明」就是純粹的靜默失敗。
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            {
                ImGui.SetTooltip(blockedReason ??
                    "連續按下「收藏品交易」視窗自己的「交易」鈕，直到那顆鈕變成停用為止。\n" +
                    "只處理目前選中的職業分頁——換分頁請自己切，再按一次。\n" +
                    "每交一件前會檢查工票持有上限：背包裡任何一件交下去會超過上限就先停下。");
            }

            if (clicked && !blocked)
                StartRun();
        }

        ImGui.Separator();

        ManualStepUi.DrawStepSettings(ref Config.StepIntervalMs, ref Config.NotifyOnFinish,
            "每件之間的間隔（毫秒）##tradeAllCollectablesInterval", 200, 2_000,
            "結束時在聊天欄報告##tradeAllCollectablesNotify", lastSummary);

        ImGui.TextColored(new Vector4(1f, 0.8f, 0.35f, 1f),
                          "⚠ 只交出目前分頁（職業）的收藏品，而且會交完為止——確定分頁對了再按。");
    }

    private void StartRun()
    {
        ResetRun();
        running = true;
        runStartTick = Environment.TickCount64;
        lastSummary = string.Empty;

        // 讓第一步立刻執行，不必先等一個間隔。
        Throttle.Reset("TradeAllCollectables-Step");

        // 使用者回報用的定錨點：這一行是唯一能證明「這串交易是他自己按的」的證據。
        Svc.Log.Information(
            $"[{InternalName}] 使用者手動開始一鍵全交，背包目前收藏品 {CountCollectables()} 件。");
        LogShopLayout(full: true);
    }

    private void FinishRun(string summary, bool forceChat = false)
    {
        var elapsed = runStartTick == 0 ? 0 : Environment.TickCount64 - runStartTick;
        lastSummary = summary;

        Svc.Log.Information($"[{InternalName}] {summary} 共交出 {tradesDone} 件、耗時 {elapsed}ms");
        if (running) LogShopLayout(full: false);

        if (forceChat || Config.NotifyOnFinish)
            Svc.Chat.Print($"[TC Toolbox] 收藏品一鍵全交：{summary}");

        ResetRun();
    }
}
