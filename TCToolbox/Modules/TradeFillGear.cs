using System;
using System.Collections.Generic;
using System.Text;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Keys;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using Lumina.Excel.Sheets;
using TCToolbox.Core;
using TcUiKit;

namespace TCToolbox.Modules;

/// <summary>
/// 交易視窗上多一顆按鈕：把背包裡符合條件的裝備依序放進交易欄的空格。
/// </summary>
/// <remarks>
/// 契約：每按一次放一輪（放滿 5 格或沒有可放的就停）；放法＝替那一格開背包右鍵選單、選「交易」，
/// 和 <see cref="QuickTrade"/> 走同一條遊戲路徑，所以遊戲自己的可交易檢查照跑。
/// 每一件都等交易欄多一格才放下一件；原生指標只在當幀用，跨幀只存容器＋格號＋道具 id。
/// 刻意不做：不按任何確認框或交易按鈕（YesAlready 也會按那些）；跳出確認框就等使用者自己處理。
/// </remarks>
public sealed unsafe class TradeFillGear : TcModule
{
    public override string InternalName => "TradeFillGear";
    public override string DisplayName => "交易視窗：一鍵放入裝備";

    public override string Description =>
        "和別人交易時，交易視窗上方多一顆「放入裝備」按鈕：按一次就把背包裡符合條件的裝備依序放進交易欄的空格（最多 5 格）。" +
        "預設只挑能繳稀有品籌備的裝備，可改成所有可交易的裝備。" +
        "不能交易的（不可交易、有精煉度、耐久度不滿、有武具投影）、登錄在套裝裡的、在 AutoRetainer 保護清單裡的一律跳過。" +
        "只負責放道具，確認交易仍由你自己按。";

    public override ModuleCategory Category => ModuleCategory.Inventory;

    /// <summary>開著不按按鈕的話，什麼都不會被放進交易欄。</summary>
    public override bool IsManualTrigger => true;

    public override bool HasConfigUI => true;

    /// <summary>台服 <c>Addon#95</c>＝「交易」（同 <see cref="QuickTrade"/>）。</summary>
    private const uint TradeAddonRow = 95;

    private const string TradeAddon = "Trade";
    private const string ContextMenuAddon = "ContextMenu";

    /// <summary>開了右鍵選單之後，等它就緒並選到「交易」的上限。</summary>
    private const long MenuTimeoutMs = 1_500;

    /// <summary>選了「交易」之後，等交易欄多一格的上限（沒有確認框時）。</summary>
    private const long PlaceTimeoutMs = 3_000;

    /// <summary>跳出確認框時最多等使用者多久。</summary>
    private const long DialogWaitMaxMs = 60_000;

    /// <summary>確認框收起後，交易欄還沒多一格就當成使用者按了否的寬限。</summary>
    private const long DialogGraceMs = 1_000;

    private const int StepGapMs = 150;
    private const int ScanIntervalMs = 500;

    private static readonly InventoryType[] Bags =
        [InventoryType.Inventory1, InventoryType.Inventory2, InventoryType.Inventory3, InventoryType.Inventory4];

    private TradeFillGearConfig Config => Plugin.Instance.Config.TradeFillGear;

    private readonly record struct SlotKey(InventoryType Container, int Slot, uint ItemId);

    private readonly record struct ItemFacts(bool Known, uint UiCategory, byte Rarity, uint Desynth, bool Untradable);

    private enum Phase
    {
        /// <summary>零值＝沒在跑，忘了指派不會被當成正在等什麼。</summary>
        Idle = 0,
        OpenMenu = 1,
        FireEntry = 2,
        WaitPlaced = 3,
    }

    // ── 這一場交易的記憶（交易視窗關掉就清） ──
    private bool sessionActive;
    private readonly HashSet<SlotKey> placedThisTrade = [];
    private readonly Dictionary<SlotKey, string> refusedThisTrade = [];
    private readonly Dictionary<uint, bool> protectCache = [];
    private bool dialogNoticeShown;

    /// <summary>上一次印到聊天欄的略過摘要；內容一樣就不再印（一天幾百場交易）。</summary>
    private string lastSkipNotice = string.Empty;

    // ── 掃描結果（OnUpdate 寫、Draw 讀） ──
    private readonly List<SlotKey> eligible = [];
    private readonly HashSet<(InventoryType, int)> inTradeSources = [];
    private readonly HashSet<uint> gearsetKeys = [];
    private readonly int[] refusalCounts = new int[4];
    private int inGearset, arProtected, alreadyInTrade, refusedByGame, outOfScope, occupiedSlots;
    private string arNote = string.Empty;
    private int? eligibleCount;
    private string? blockReason = "交易視窗沒有開著";
    private string statusLine = string.Empty;
    private string skipLine = string.Empty;
    private string detailTooltip = string.Empty;

    private readonly Dictionary<uint, ItemFacts> facts = [];

    // ── 執行中 ──
    private bool startRequested;
    private Phase phase;
    private SlotKey current;
    private string currentName = string.Empty;
    private long phaseStartedAt;
    private long gapUntil;
    private long dialogClosedAt;
    private bool sawDialog;
    private bool menuLogged;

    /// <summary>連續幾件開不出選單就整輪停下（多半是整條路不通，不是那幾件的問題）。</summary>
    private int menuTimeouts;
    private const int MaxMenuTimeouts = 2;
    private int baselineOccupied;
    private int placed;
    private long runStartedAt;
    private string progressText = string.Empty;
    private string lastSummary = string.Empty;
    private bool tradeShapeLogged;
    private bool missingAddonLogged;

    private bool Running => phase != Phase.Idle;

    protected override void OnEnable()
    {
        ResetSession();
        Svc.Framework.Update += OnUpdate;
        Svc.PluginInterface.UiBuilder.Draw += DrawOverlay;
    }

    protected override void OnDisable()
    {
        Svc.Framework.Update -= OnUpdate;
        Svc.PluginInterface.UiBuilder.Draw -= DrawOverlay;
        phase = Phase.Idle;
        startRequested = false;
        ResetSession();
        facts.Clear();
    }

    public override string? StopForFleetEmergency()
    {
        if (!Running) return null;
        Finish($"已由全艦隊急停停止（已放入 {placed} 件）。", abort: false);
        return $"{DisplayName}（已放入 {placed} 件）";
    }

    private void ResetSession()
    {
        sessionActive = false;
        placedThisTrade.Clear();
        refusedThisTrade.Clear();
        protectCache.Clear();
        dialogNoticeShown = false;
        eligible.Clear();
        eligibleCount = null;
        occupiedSlots = 0;
        blockReason = "交易視窗沒有開著";
        statusLine = "可放 ？（還沒掃描）";
        skipLine = string.Empty;
        detailTooltip = string.Empty;
        lastSummary = string.Empty;
    }

    private void OnUpdate(IFramework framework)
    {
        if (!Svc.Condition[ConditionFlag.TradeOpen])
        {
            if (Running) Finish($"交易視窗已關閉，已停止（已放入 {placed} 件）。", abort: true);
            if (sessionActive) ResetSession();
            startRequested = false;
            return;
        }

        sessionActive = true;
        var manager = InventoryManager.Instance();

        if (startRequested)
        {
            startRequested = false;
            Start(manager);
        }

        if (Running)
        {
            Step(manager);
            return;
        }

        if (Throttle.Pass("TradeFillGear-Scan", ScanIntervalMs)) Refresh(manager);
    }

    /// <summary>現在不能放的原因；<see langword="null"/>＝可以。</summary>
    private static string? GetBlockReason(InventoryManager* manager)
    {
        if (AutomationGate.GetManualBasicBlockedReason() is { } basic) return basic;
        if (manager == null) return "取不到背包資料";
        var state = manager->TradeLocalState;
        if (state != TradeState.SelectingTradeGoods)
        {
            return state is TradeState.LockedIn or TradeState.WaitingForConfirmation or TradeState.Confirmed
                ? "已經按下「提出條件」，不能再放道具"
                : $"交易還沒進入挑選物品的階段（{state}）";
        }

        if (!UiHelper.IsAddonReady(TradeAddon)) return "交易視窗還沒顯示";
        return null;
    }

    private void Refresh(InventoryManager* manager)
    {
        blockReason = GetBlockReason(manager);
        if (manager == null)
        {
            eligibleCount = null;
            BuildTexts("取不到背包資料");
            return;
        }

        LogMissingAddonOnce();
        BuildTexts(Scan(manager, out var why) ? null : why);
    }

    private void LogMissingAddonOnce()
    {
        if (missingAddonLogged || UiHelper.IsAddonReady(TradeAddon)) return;
        missingAddonLogged = true;
        Svc.Log.Information($"[{InternalName}] 交易中但找不到就緒的「{TradeAddon}」視窗（{UiHelper.DescribeAddonInstances(TradeAddon)}），按鈕不會顯示。");
    }

    // ──────────────────────────── 掃描 ────────────────────────────

    /// <summary>掃背包，依序列出可放的格子並統計跳過的原因。回 false＝不知道（<paramref name="why"/>）。</summary>
    private bool Scan(InventoryManager* manager, out string why)
    {
        eligible.Clear();
        Array.Clear(refusalCounts);
        inGearset = arProtected = alreadyInTrade = refusedByGame = outOfScope = 0;
        arNote = string.Empty;
        eligibleCount = null;

        if (!TryReadGearsets(out why)) return false;
        ReadTradeSlots(manager);

        var scope = Config.Scope;
        foreach (var bag in Bags)
        {
            if (!InventoryScan.TryGet(manager, bag, out var container))
            {
                why = $"背包 {bag} 讀不到";
                return false;
            }

            for (var i = 0; i < container->Size; i++)
            {
                var item = container->GetInventorySlot(i);
                if (item == null || item->ItemId == 0) continue;

                var f = GetFacts(item->ItemId);
                if (!f.Known || !TradeGearRules.IsGearCategory(f.UiCategory)) continue;

                var refusal = TradeGearRules.OfSlot(
                    f.Untradable, item->SpiritbondOrCollectability, item->Condition, item->GlamourId);
                if (!TradeGearRules.InScope(scope, f.UiCategory, f.Rarity, f.Desynth))
                {
                    if (refusal == TradeRefusal.None) outOfScope++;
                    continue;
                }

                if (refusal != TradeRefusal.None)
                {
                    refusalCounts[RefusalIndex(TradeGearRules.Primary(refusal))]++;
                    continue;
                }

                var key = new SlotKey(bag, i, item->ItemId);
                if (placedThisTrade.Contains(key) || inTradeSources.Contains((bag, i)))
                {
                    alreadyInTrade++;
                    continue;
                }

                if (refusedThisTrade.ContainsKey(key))
                {
                    refusedByGame++;
                    continue;
                }

                var hq = (item->Flags & InventoryItem.ItemFlags.HighQuality) != 0;
                if (gearsetKeys.Contains(hq ? item->ItemId + 1_000_000 : item->ItemId))
                {
                    inGearset++;
                    continue;
                }

                if (IsArProtected(item->ItemId))
                {
                    arProtected++;
                    continue;
                }

                eligible.Add(key);
            }
        }

        eligibleCount = eligible.Count;
        why = string.Empty;
        return true;
    }

    private static int RefusalIndex(TradeRefusal r) => r switch
    {
        TradeRefusal.Untradable => 0,
        TradeRefusal.Spiritbond => 1,
        TradeRefusal.Damaged => 2,
        _ => 3,
    };

    private static readonly TradeRefusal[] RefusalOrder =
        [TradeRefusal.Untradable, TradeRefusal.Spiritbond, TradeRefusal.Damaged, TradeRefusal.Glamoured];

    /// <summary>套裝用到的道具（HQ 帶 +1,000,000，與套裝欄位同編碼）。讀不到＝整輪不放（分不出哪些在套裝裡）。</summary>
    /// <remarks>刻意不濾沒建立的套裝欄位：殘留資料只會多保護幾件（同 MoveGearsNotInSet）。</remarks>
    private bool TryReadGearsets(out string why)
    {
        gearsetKeys.Clear();
        why = string.Empty;
        RaptureGearsetModule* module;
        try
        {
            module = RaptureGearsetModule.Instance();
        }
        catch (InvalidOperationException)
        {
            why = "套裝資料的位址解不出來";
            return false;
        }

        if (module == null)
        {
            why = "取不到套裝資料";
            return false;
        }

        var entries = module->Entries;
        for (var i = 0; i < entries.Length; i++)
        {
            var items = entries[i].Items;
            for (var j = 0; j < items.Length; j++)
            {
                var id = items[j].ItemId;
                if (id != 0) gearsetKeys.Add(id);
            }
        }

        return true;
    }

    /// <summary>交易欄（不含 Gil 格）佔用格數，以及看得出來源的格子（符號連結或格內記的容器＋格號）。</summary>
    private void ReadTradeSlots(InventoryManager* manager)
    {
        inTradeSources.Clear();
        occupiedSlots = 0;

        var slots = manager->TradeItemsLocal;
        for (var i = 0; i < TradeGearRules.TradeItemSlots && i < slots.Length; i++)
        {
            ref readonly var s = ref slots[i];
            if (s.ItemId == 0) continue;
            occupiedSlots++;
            if (s.IsSymbolic)
                inTradeSources.Add(((InventoryType)s.LinkedInventoryType, s.LinkedItemSlot));
            else
                inTradeSources.Add((s.Container, s.Slot));
        }

        if (occupiedSlots > 0 && !tradeShapeLogged)
        {
            tradeShapeLogged = true;
            LogTradeShape(manager);
        }
    }

    /// <summary>交易欄格子的原樣（每次載入只寫一次）：確認「已在交易欄」的來源判法在台服成不成立。</summary>
    private void LogTradeShape(InventoryManager* manager)
    {
        var sb = new StringBuilder();
        var slots = manager->TradeItemsLocal;
        for (var i = 0; i < TradeGearRules.TradeItemSlots && i < slots.Length; i++)
        {
            ref readonly var s = ref slots[i];
            if (s.ItemId == 0) continue;
            sb.Append($" #{i}:符號={s.IsSymbolic} 容器={s.Container} 格={s.Slot} id={s.ItemId}");
            if (s.IsSymbolic) sb.Append($" 連到={s.LinkedInventoryType}/{s.LinkedItemSlot}");
        }

        Svc.Log.Information($"[{InternalName}] 交易欄格子形狀（每次載入只寫一次）：{sb}");
    }

    private static int CountOccupied(InventoryManager* manager)
    {
        var slots = manager->TradeItemsLocal;
        var n = 0;
        for (var i = 0; i < TradeGearRules.TradeItemSlots && i < slots.Length; i++)
        {
            if (slots[i].ItemId != 0) n++;
        }

        return n;
    }

    private ItemFacts GetFacts(uint itemId)
    {
        if (facts.TryGetValue(itemId, out var cached)) return cached;

        var row = Svc.Data.GetExcelSheet<Item>().GetRowOrDefault(itemId);
        var f = row is { } r
            ? new ItemFacts(true, r.ItemUICategory.RowId, r.Rarity, r.Desynth, r.IsUntradable)
            : default;
        facts[itemId] = f;
        return f;
    }

    /// <summary>每場交易每種道具只問一次 AutoRetainer（對方每次呼叫可能深層複製設定）。</summary>
    private bool IsArProtected(uint itemId)
    {
        if (protectCache.TryGetValue(itemId, out var cached)) return cached;

        var answer = AutoRetainerIpc.IsItemProtected(itemId, out var error);
        if (error.Length > 0)
        {
            arNote = $"問 AutoRetainer 保護清單失敗（{error}），當成受保護";
            Svc.Log.Information($"[{InternalName}] {arNote}：道具 {itemId}");
        }

        var result = answer ?? false;
        protectCache[itemId] = result;
        return result;
    }

    private void BuildTexts(string? unknownWhy)
    {
        var scopeLabel = Config.Scope == TradeGearScope.AllTradable ? "可交易裝備" : "籌備裝備";
        var free = Math.Max(0, TradeGearRules.TradeItemSlots - occupiedSlots);

        statusLine = unknownWhy != null
            ? $"{scopeLabel}可放 ？（{unknownWhy}）"
            : $"{scopeLabel}可放 {eligibleCount} 件・交易欄空 {free} 格";

        var refused = 0;
        foreach (var c in refusalCounts) refused += c;
        var skipped = refused + inGearset + arProtected + refusedByGame;
        skipLine = skipped > 0 ? $"略過 {skipped} 件" : string.Empty;

        var sb = new StringBuilder();
        sb.Append("依背包順序把裝備放進交易欄的空格，放滿或沒有可放的就停。確認交易仍由你自己按。");
        if (refused > 0)
        {
            sb.Append($"\n\n{refused} 件不能交易（");
            var first = true;
            for (var i = 0; i < RefusalOrder.Length; i++)
            {
                if (refusalCounts[i] == 0) continue;
                if (!first) sb.Append('、');
                first = false;
                sb.Append($"{TradeGearRules.Describe(RefusalOrder[i])} {refusalCounts[i]}");
            }

            sb.Append('）');
        }

        if (inGearset > 0) sb.Append($"\n{inGearset} 件登錄在套裝裡，不放");
        if (arProtected > 0) sb.Append($"\n{arProtected} 件在 AutoRetainer 保護清單裡，不放");
        if (refusedByGame > 0) sb.Append($"\n{refusedByGame} 件這次交易放不進去（遊戲沒給「交易」或沒有確認），不再試");
        if (alreadyInTrade > 0) sb.Append($"\n{alreadyInTrade} 件已經在交易欄");
        if (outOfScope > 0) sb.Append($"\n另有 {outOfScope} 件可交易但不能繳籌備（設定改成「所有可交易裝備」才會放）");
        if (arNote.Length > 0) sb.Append($"\n{arNote}");
        detailTooltip = sb.ToString();
    }

    // ──────────────────────────── 流程 ────────────────────────────

    private void Start(InventoryManager* manager)
    {
        if (Running) return;
        if (GetBlockReason(manager) is { } why)
        {
            Svc.Chat.PrintError($"[TC Toolbox] 一鍵放入裝備：{why}。");
            return;
        }

        if (!Scan(manager, out var unknown))
        {
            BuildTexts(unknown);
            Svc.Chat.PrintError($"[TC Toolbox] 一鍵放入裝備：{unknown}，這次不放。");
            return;
        }

        BuildTexts(null);
        placed = 0;
        menuLogged = false;
        menuTimeouts = 0;
        runStartedAt = Environment.TickCount64;
        gapUntil = 0;
        lastSummary = string.Empty;
        phase = Phase.OpenMenu;
        UpdateProgress();

        Svc.Log.Information(
            $"[{InternalName}] 使用者手動開始：範圍={Config.Scope}，可放 {eligible.Count} 件，交易欄已佔 {occupiedSlots} 格；" +
            $"不能交易 {refusalCounts[0]}/{refusalCounts[1]}/{refusalCounts[2]}/{refusalCounts[3]}（不可交易/精煉度/耐久/投影），" +
            $"套裝 {inGearset}、保護清單 {arProtected}、已在交易欄 {alreadyInTrade}、這次被拒 {refusedByGame}。");

        if (skipLine.Length > 0 && skipLine != lastSkipNotice)
        {
            lastSkipNotice = skipLine;
            Svc.Chat.Print($"[TC Toolbox] 一鍵放入裝備：{skipLine}（滑鼠移到按鈕上看原因）。");
        }
    }

    private void Step(InventoryManager* manager)
    {
        if (GetBlockReason(manager) is { } why)
        {
            Finish($"已停止：{why}（已放入 {placed} 件）。", abort: true);
            return;
        }

        var now = Environment.TickCount64;
        switch (phase)
        {
            case Phase.OpenMenu:
                StepOpenMenu(manager, now);
                break;
            case Phase.FireEntry:
                StepFireEntry(manager, now);
                break;
            case Phase.WaitPlaced:
                StepWaitPlaced(manager, now);
                break;
        }
    }

    private void StepOpenMenu(InventoryManager* manager, long now)
    {
        if (now < gapUntil) return;

        if (!Scan(manager, out var unknown))
        {
            BuildTexts(unknown);
            Finish($"已停止：{unknown}（已放入 {placed} 件）。", abort: true);
            return;
        }

        BuildTexts(null);
        if (occupiedSlots >= TradeGearRules.TradeItemSlots)
        {
            Finish($"交易欄已滿：這次放入 {placed} 件。", abort: false);
            return;
        }

        if (eligible.Count == 0)
        {
            Finish(placed == 0 ? "沒有可以放的裝備。" : $"沒有其他可放的裝備了：這次放入 {placed} 件。", abort: false);
            return;
        }

        // 別的插件（AutoRetainer 快捷出售、Marketbuddy 快速上架、右鍵快速搬移）看修飾鍵接手同一支開選單函式。
        if (Svc.Keys[VirtualKey.SHIFT] || Svc.Keys[VirtualKey.CONTROL] || Svc.Keys[VirtualKey.MENU])
        {
            if (!progressText.StartsWith("請放開", StringComparison.Ordinal))
                progressText = $"請放開 Shift／Ctrl／Alt 才會繼續（已放 {placed} 件）";
            return;
        }

        var agentModule = AgentModule.Instance();
        var inventoryAgent = agentModule == null ? null : agentModule->GetAgentByInternalId(AgentId.Inventory);
        var context = AgentInventoryContext.Instance();
        if (inventoryAgent == null || context == null)
        {
            Finish("已停止：取不到背包視窗或右鍵選單。", abort: true);
            return;
        }

        if (inventoryAgent->AddonId == 0)
        {
            Finish("已停止：背包視窗沒有開著，請先打開背包再按一次。", abort: true);
            return;
        }

        if (AgentInventoryContext.Addresses.OpenForItemSlot.Value == 0)
        {
            Finish("已停止：找不到背包右鍵選單函式的位址。", abort: true);
            return;
        }

        current = eligible[0];
        var item = manager->GetInventorySlot(current.Container, current.Slot);
        currentName = item == null
            ? current.ItemId.ToString()
            : ItemNames.Get(current.ItemId, (item->Flags & InventoryItem.ItemFlags.HighQuality) != 0);

        context->OpenForItemSlot(current.Container, current.Slot, 0, inventoryAgent->AddonId);
        phase = Phase.FireEntry;
        phaseStartedAt = now;
        baselineOccupied = occupiedSlots;
        UpdateProgress();
    }

    private void StepFireEntry(InventoryManager* manager, long now)
    {
        var agent = AgentInventoryContext.Instance();
        var shape = TryFire(agent, manager, out var result);
        if (shape == null) return;

        switch (result)
        {
            case ContextMenuFireResult.Fired:
                menuTimeouts = 0;
                phase = Phase.WaitPlaced;
                phaseStartedAt = now;
                sawDialog = false;
                dialogClosedAt = 0;
                return;

            case ContextMenuFireResult.NotFound:
            case ContextMenuFireResult.Disabled:
            case ContextMenuFireResult.InSubmenu:
                if (!menuLogged)
                {
                    menuLogged = true;
                    InventoryContextMenu.TryFireEntry(agent, TradeAddonRow, InternalName, out _, logMenu: true);
                }

                CloseContextMenu(agent);
                Refuse($"選單裡沒有可用的「交易」（{result}）");
                return;

            case ContextMenuFireResult.LabelUnavailable:
                CloseContextMenu(agent);
                Finish("已停止：讀不到「交易」的選單文字。", abort: true);
                return;
        }

        if (now - phaseStartedAt <= MenuTimeoutMs) return;

        CloseContextMenu(agent);
        Refuse($"{MenuTimeoutMs} ms 內沒選到「交易」（{shape}）");
        if (++menuTimeouts >= MaxMenuTimeouts)
            Finish($"已停止：連續 {MaxMenuTimeouts} 件都沒能從右鍵選單選到「交易」（{shape}，已放入 {placed} 件）。", abort: true);
    }

    /// <returns>這一幀的狀況（<see langword="null"/>＝已處理完、不必再判）；<paramref name="result"/> 只在送過選單時有意義。</returns>
    private string? TryFire(AgentInventoryContext* agent, InventoryManager* manager, out ContextMenuFireResult result)
    {
        result = ContextMenuFireResult.AddonUnavailable;
        if (agent == null) return "取不到右鍵選單";

        if (agent->TargetInventoryId != current.Container || agent->TargetInventorySlotId != current.Slot)
            return $"右鍵選單還是 {agent->TargetInventoryId}#{agent->TargetInventorySlotId}";

        var item = manager->GetInventorySlot(current.Container, current.Slot);
        if (item == null || item->ItemId != current.ItemId)
        {
            phase = Phase.OpenMenu;
            gapUntil = Environment.TickCount64 + StepGapMs;
            CloseContextMenu(agent);
            return null;
        }

        var addon = UiHelper.GetAddonById(agent->AgentInterface.GetAddonId());
        if (addon == null || UiHelper.ReadAddonName(addon) != ContextMenuAddon || !UiHelper.IsReady(addon))
            return "右鍵選單還沒顯示";

        result = InventoryContextMenu.TryFireEntry(agent, TradeAddonRow, InternalName, out _, logMenu: false);
        return result is ContextMenuFireResult.Guarded or ContextMenuFireResult.AddonUnavailable
            ? $"選單還沒能送（{result}）"
            : "已送出";
    }

    private void StepWaitPlaced(InventoryManager* manager, long now)
    {
        if (CountOccupied(manager) > baselineOccupied)
        {
            placed++;
            placedThisTrade.Add(current);
            phase = Phase.OpenMenu;
            gapUntil = now + StepGapMs;
            UpdateProgress();
            return;
        }

        if (UiHelper.IsAddonReady("SelectYesno") || UiHelper.IsAddonReady("InputNumeric"))
        {
            if (!sawDialog)
            {
                sawDialog = true;
                Svc.Log.Information($"[{InternalName}] 放「{currentName}」時跳出確認框，等使用者自己處理：「{UiHelper.GetSelectYesnoText()}」");
                if (!dialogNoticeShown)
                {
                    dialogNoticeShown = true;
                    Svc.Chat.Print($"[TC Toolbox] 一鍵放入裝備：「{currentName}」跳出確認框，請自己確認；確認後會繼續放下一件。");
                }

                UpdateProgress();
            }

            dialogClosedAt = 0;
            if (now - phaseStartedAt > DialogWaitMaxMs)
                Finish($"已停止：確認框超過 {DialogWaitMaxMs / 1000} 秒沒有處理（已放入 {placed} 件）。", abort: true);
            return;
        }

        if (sawDialog)
        {
            if (dialogClosedAt == 0) dialogClosedAt = now;
            if (now - dialogClosedAt > DialogGraceMs) Refuse("確認框收起後交易欄沒有變化（多半是按了否）");
            return;
        }

        if (now - phaseStartedAt <= PlaceTimeoutMs) return;

        refusedThisTrade[current] = "選了「交易」但交易欄沒有變化";
        Finish($"已停止：選了「交易」但 {PlaceTimeoutMs / 1000} 秒內交易欄沒有多出「{currentName}」（已放入 {placed} 件）。", abort: true);
    }

    /// <summary>這一格這場交易不再試，接著放下一件。</summary>
    private void Refuse(string why)
    {
        refusedThisTrade[current] = why;
        Svc.Log.Information($"[{InternalName}] 跳過 {current.Container}#{current.Slot}「{currentName}」：{why}");
        phase = Phase.OpenMenu;
        gapUntil = Environment.TickCount64 + StepGapMs;
    }

    /// <summary>只關本模組替那一格開的右鍵選單。</summary>
    private void CloseContextMenu(AgentInventoryContext* agent)
    {
        if (agent == null) return;
        if (agent->TargetInventoryId != current.Container || agent->TargetInventorySlotId != current.Slot) return;

        var addon = UiHelper.GetAddonById(agent->AgentInterface.GetAddonId());
        if (addon != null && UiHelper.ReadAddonName(addon) == ContextMenuAddon && UiHelper.IsReady(addon))
            addon->Close(true);
    }

    private void UpdateProgress() =>
        progressText = sawDialog && phase == Phase.WaitPlaced
            ? $"等你處理確認框（已放 {placed} 件）"
            : $"放入中… 已放 {placed} 件";

    private void Finish(string summary, bool abort)
    {
        var elapsed = runStartedAt == 0 ? 0 : Environment.TickCount64 - runStartedAt;
        phase = Phase.Idle;
        sawDialog = false;
        lastSummary = summary;
        Svc.Log.Information($"[{InternalName}] {summary}（耗時 {elapsed} ms）");
        if (abort) Svc.Chat.PrintError($"[TC Toolbox] 一鍵放入裝備：{summary}");
        Throttle.Reset("TradeFillGear-Scan");
    }

    // ──────────────────────────── 介面 ────────────────────────────

    private void DrawOverlay()
    {
        if (!sessionActive) return;
        var addon = UiHelper.GetAddon(TradeAddon);
        if (!UiHelper.IsReady(addon)) return;

        if (UiHelper.BeginAboveAddon("###TCToolboxTradeFillGear", addon, UiHelper.AboveAddonFlags | ImGuiWindowFlags.NoScrollbar))
            DrawBody();
        ImGui.End();
    }

    private void DrawBody()
    {
        ImGui.AlignTextToFramePadding();

        if (Running)
        {
            if (ImGui.Button("停止##tradefillgear"))
                Finish($"已由使用者停止（已放入 {placed} 件）。", abort: false);
            ImGui.SameLine();
            ImGui.TextColored(TcUi.ToneColor(TcTone.Caution), progressText);
            return;
        }

        var reason = blockReason;
        var blocked = reason != null || eligibleCount is null or 0 ||
                      occupiedSlots >= TradeGearRules.TradeItemSlots;
        using (ImRaii.Disabled(blocked))
        {
            if (ImGui.Button("放入裝備##tradefillgear")) startRequested = true;
        }

        if (TcUi.Hovered())
            TcUi.Tooltip(reason != null ? $"{reason}。\n\n{detailTooltip}" : detailTooltip);

        ImGui.SameLine();
        if (eligibleCount is null)
            ImGui.TextDisabled(statusLine);
        else
            ImGui.TextUnformatted(statusLine);

        if (skipLine.Length > 0)
        {
            ImGui.SameLine();
            ImGui.TextColored(TcUi.ToneColor(TcTone.Warning), skipLine);
            if (TcUi.Hovered()) TcUi.Tooltip(detailTooltip);
        }

        if (lastSummary.Length > 0)
        {
            ImGui.SameLine();
            TcUi.InfoMarker(lastSummary);
        }
    }

    public override void DrawConfig()
    {
        HelpText.Fold("交易視窗上方會多一顆「放入裝備」按鈕，實際操作在那顆按鈕上。這裡只選要挑哪些裝備。");

        var scope = (int)Config.Scope;
        if (ImGui.RadioButton("只挑能繳稀有品籌備的裝備##tradefillgear-scope", ref scope, (int)TradeGearScope.ExpertDelivery))
        {
            Config.Scope = TradeGearScope.ExpertDelivery;
            Plugin.Instance.Config.Save();
        }

        TcUi.InfoMarker("和 AutoRetainer 的稀有品繳交同一套判斷：武器、工具、防具、飾品，稀有度綠／藍／粉，而且可以分解。");

        if (ImGui.RadioButton("所有可交易的裝備##tradefillgear-scope", ref scope, (int)TradeGearScope.AllTradable))
        {
            Config.Scope = TradeGearScope.AllTradable;
            Plugin.Instance.Config.Save();
        }

        ImGui.TextColored(TcUi.ToneColor(TcTone.Warning),
                          "⚠ 不可交易、有精煉度、耐久度不滿、有武具投影、登錄在套裝裡、在 AutoRetainer 保護清單裡的一律跳過。");
    }
}
