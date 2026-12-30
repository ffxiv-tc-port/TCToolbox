using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;
using TCToolbox.Core;
using TcUiKit;

namespace TCToolbox.Modules;

/// <summary>
/// 僱員：批次取回 —— 把目前開著的僱員道具欄整批取回背包，可選一份 AllaganTools 清單當白名單。
/// </summary>
/// <remarks>
/// 🔴 <b>純手動觸發</b>：開著模組但不去按按鈕，遊戲行為完全不變。沒有任何事件驅動的接手鏈，
/// 也不會叫 AutoRetainer 走去傳喚鈴——本模組<b>只在使用者自己已經開著僱員道具欄時</b>才做事。
/// 🔴🔴 <b>送出不等於成功，本模組不拿回傳值當成果。</b>提供端只送指令、刻意不等結果；
/// 而台服對這類指令的拒絕是<b>完全靜默</b>的（不受理時那一格不會有任何變化，也不會有訊息）。
/// 所以每送一次就<b>盯著僱員容器裡那一款的存量有沒有真的下降</b>，只有下降了才計入「已確認」。
/// 逾時沒下降的一律記成「未確認」並跳過那一款，<b>絕不</b>混進成功數字裡。
/// </remarks>
public sealed unsafe partial class RetainerBatchRetrieve : TcModule
{
    public override string InternalName => "RetainerBatchRetrieve";

    public override string DisplayName => "僱員：批次取回";

    public override string Description =>
        "手動按鈕：把目前開著的僱員道具欄整批取回背包，省下逐格按修飾鍵右鍵。" +
        "可以選一份 AllaganTools 清單只取符合的道具，或改成只取「作用中的製作清單還缺、而且在僱員身上」的那幾款（取夠就停），" +
        "或只取能上市場的道具、最多取到所有僱員市場空位合計那麼多格。" +
        "需要 AutoRetainer 提供取回端點；" +
        "連續送出、每一件都確認真的到手，背包不夠時會停下來說停在哪。" +
        "另有「整輪取回」：按一次，請 AutoRetainer 在傳喚鈴前依序開每一位僱員的道具欄，一輪跑完才離開傳喚鈴。不會自動執行。";

    public override ModuleCategory Category => ModuleCategory.Inventory;

    /// <inheritdoc/>
    /// <remarks>開著不按按鈕＝遊戲行為完全不變，所以是手動觸發。</remarks>
    public override bool IsManualTrigger => true;

    public override bool HasConfigUI => true;

    /// <summary>僱員道具欄的兩個 addon 名（大視窗／小視窗）。</summary>
    private static readonly string[] RetainerInventoryAddons = ["InventoryRetainer", "InventoryRetainerLarge"];

    /// <summary>送出一次取回之後，等僱員存量下降的時間上限（毫秒）。</summary>
    /// <remarks>
    /// ⚠️ 逾時<b>不是</b>整輪失敗，而是「這一款當成沒取到、跳過」。提供端自己的在途追蹤是 10 秒，
    /// 這裡刻意比它短一點：對方 10 秒後才會重新提供同一格，我們沒必要陪著等滿。
    /// </remarks>
    private const int ConfirmTimeoutMs = 6_000;

    /// <summary>連續送出時兩發之間的間隔（毫秒）。</summary>
    /// <remarks>照 AutoRetainer 稀有品繳交循環取回同一支端點的間隔：伺服器約每 0.13 秒消化一格。</remarks>
    private const int PipelinedFireGapMs = 150;

    /// <summary>連續送出時同時在途的上限。</summary>
    /// <remarks>確認往返約 0.3 秒、每 0.15 秒一發，常態在途 2～3 發；上限只是卡住時的影響範圍。</remarks>
    private const int PipelinedMaxInFlight = 4;

    private const int MaxRunMs = 10 * 60 * 1_000;

    /// <summary>「退回逐件確認」的提示每次載入只講一次。</summary>
    private static bool serialFallbackNoticed;

    private RetainerBatchRetrieveConfig Config => Plugin.Instance.Config.RetainerBatchRetrieve;

    // ── 本輪狀態 ─────────────────────────────────────────────────────────────
    // 🔴 只存數值，不存 InventoryItem*／InventoryContainer*：每一步之間都會過一個
    //    framework tick，原生指標跨幀持有是艦隊紅線。要用的時候當場重查。

    /// <summary>這一輪的送出／確認帳本；<c>null</c>＝沒在跑。</summary>
    private RetainerRetrievePipeline? pipeline;

    private bool running;

    /// <summary>本輪開始時開著的是哪一位僱員。換人＝快照作廢，整輪停止。</summary>
    private ulong runRetainerId;

    private long runStartTick;

    // 開跑時建一次，每幀重用（不在每幀路徑上配置委派）。
    private Func<uint, int>? runReadQty;
    private Func<uint, (bool Ok, int Result)>? runFire;
    private static readonly Func<int> FreeSlotsReader = GetPlayerFreeSlots;

    private string lastSummary = string.Empty;

    // ── 篩選器快取 ───────────────────────────────────────────────────────────
    // 🔴 AllaganTools.GetFilterItems 在對方那側會跑一次 RefreshList（整份清單重算），
    //    所以<b>絕不</b>每幀（甚至每秒）呼叫：只在「換了清單」「按重新整理」「開始取回」
    //    這三個時刻各叫一次，其餘時間用這裡的快取。

    private readonly Dictionary<string, string> filterChoices = [];
    private bool filterChoicesKnown;
    private string filterChoicesReason = string.Empty;

    private HashSet<uint>? filterItems;
    private string filterItemsFor = string.Empty;
    private string filterItemsReason = string.Empty;
    private long filterItemsFetchedAt;

    // ── 作用中製作清單的缺料 ─────────────────────────────────────────────────

    /// <summary>面板用的快取：作用中製作清單要從僱員取回什麼。<c>null</c>＝還沒問到。</summary>
    /// <remarks>空字典是合法結果（沒有作用中清單，或缺的東西僱員身上沒有），與 <c>null</c> 不同義。</remarks>
    private Dictionary<uint, uint>? craftShortage;

    private string craftShortageReason = string.Empty;
    private long craftShortageFetchedAt;

    /// <summary>本輪的取回上限：道具編號 → 件數。<c>null</c>＝不設上限（清單白名單模式）。</summary>
    /// <remarks>
    /// 開跑那一刻抓的快照，而且跟 <see cref="craftShortage"/> 是<b>不同的物件</b>——
    /// 跑到一半有人按「重新整理缺料」也不會改到本輪的上限。
    /// </remarks>
    private Dictionary<uint, uint>? retrieveTargets;

    /// <summary>本輪最多取幾格；<c>null</c>＝不限（只有「可上市場」範圍會設）。整輪時是整輪剩下的額度。</summary>
    private int? runSlotCap;

    /// <summary>上限怎麼來的，寫進記錄與摘要。</summary>
    private string runCapSource = string.Empty;

    /// <summary>道具能不能上市場的查表快取。</summary>
    private readonly Dictionary<uint, bool> marketableCache = [];

    private Func<uint, bool>? marketableFilter;

    /// <summary>面板用的自動上限預估；<c>null</c>＝讀不到或沒在用自動（原因另存），不是 0。</summary>
    private int? previewAutoCap;

    private int previewAutoCapRetainers;
    private string previewAutoCapReason = string.Empty;

    /// <summary>面板用：符合範圍的格數。</summary>
    private int previewSlots;

    /// <summary>面板上的預估款數。⚠️ 算不出來時是 <c>null</c>（畫成「？」），不是 0。</summary>
    private int? previewCount;

    private string previewReason = string.Empty;

    /// <summary>上次算出來的背包空格數，給繪製路徑讀。</summary>
    private int cachedFreeSlots;

    // ── 繪製路徑 → framework tick 的請求 ──────────────────────────────────────
    // 契約：Draw（Present 掛鉤）與 Framework.Update 同在遊戲主執行緒，這些旗標不需要同步。
    // 按鈕一律只「登記一個請求」，真正的動作留到下一個 framework tick 做：
    // 流程只在 tick 裡推進，讀原生記憶體（背包／僱員容器）與打 IPC 也不放在 ImGui 幀中間。

    private bool startRequested;
    private bool stopRequested;

    /// <summary>要重新讀哪一份清單；null＝沒有請求。</summary>
    private string? filterRefreshRequest;

    private bool filterChoicesRequested;

    private bool craftShortageRequested;

    /// <summary>面板最後一次被畫出來的時間；只有「最近有人在看」才值得重算預估。</summary>
    private long previewWantedAt;

    // ── 生命週期 ─────────────────────────────────────────────────────────────

    protected override void OnEnable()
    {
        ResetRun();
        Svc.Framework.Update += OnFrameworkUpdate;
    }

    public override string? StopForFleetEmergency()
    {
        if (!IsRoundRunning) return null;

        // 只設旗標，下一個 framework tick 才真的收尾（那裡才適合打 IPC 解市場鎖）。
        var at = RoundProgressText;
        RequestRoundStop();
        return $"僱員整輪取回（已要求中止於{at}）";
    }

    protected override void OnDisable()
    {
        // 🔴 排在最前面：整輪期間掛著的市場停止鎖沒解開，Marketbuddy 會永遠不動作，
        //    而使用者看到的現象是「重新上架突然沒反應」，和本模組毫無關聯。
        //    notify: false —— 關模組與插件卸載都走這裡，不在聊天欄報。這裡與 framework tick 同一條執行緒，直接收尾是安全的。
        if (roundActive) FinishRound("模組已關閉", notify: false);

        Svc.Framework.Update -= OnFrameworkUpdate;
        ResetRun();
        lastSummary = string.Empty;
        previewCount = null;
        previewReason = string.Empty;
        filterChoices.Clear();
        filterChoicesKnown = false;
        filterItems = null;
        filterItemsFor = string.Empty;
        craftShortage = null;
        craftShortageReason = string.Empty;
    }

    private void ResetRun()
    {
        // 🔴 請求旗標一定要跟著清。使用者按下「開始取回」之後、framework tick 還沒接手之前
        //    就把模組關掉的話，旗標會留到下次啟用——那會變成「沒有人按按鈕卻自己開跑」，
        //    直接違反本模組「純手動觸發」的契約。
        startRequested = false;
        stopRequested = false;
        filterRefreshRequest = null;
        craftShortageRequested = false;

        running = false;
        pipeline = null;
        quota = null;
        quotaWorld = null;
        quotaTargets = null;
        runReadQty = null;
        runFire = null;
        runRetainerId = 0;
        runStartTick = 0;
        retrieveTargets = null;
        runSlotCap = null;
        runCapSource = string.Empty;
    }

    /// <summary>
    /// 每幀推進一步。
    /// </summary>
    /// <remarks>
    /// 🔴 整段包 <c>try</c> 是因為 <c>RetainerManager.Instance()</c> 這類
    /// <c>[StaticAddress]</c> 產生器方法<b>不會回 null</b>——特徵碼解析失敗時擲的是
    /// <c>InvalidOperationException</c>。要防的是「擲例外」而不是「回 null」。
    /// </remarks>
    private void OnFrameworkUpdate(IFramework framework)
    {
        try
        {
            // 停止優先於一切：使用者按下去就是要它停。
            if (stopRequested)
            {
                stopRequested = false;
                startRequested = false;
                roundStartRequested = false;
                if (running) FinishRun("已由使用者停止");
                if (roundActive) FinishRound(WithWhere("已由使用者停止"), kind: RoundEnd.UserStopped);
                return;
            }

            if (filterChoicesRequested)
            {
                filterChoicesRequested = false;
                RefreshFilterChoices();
            }

            if (craftShortageRequested)
            {
                craftShortageRequested = false;
                RefreshCraftShortage();
                Throttle.Reset("RetainerBatchRetrieve-Preview");
            }

            if (filterRefreshRequest is { } wanted)
            {
                filterRefreshRequest = null;
                RefreshFilterItems(wanted);
                Throttle.Reset("RetainerBatchRetrieve-Preview");
            }

            if (roundCandidatesRequested)
            {
                roundCandidatesRequested = false;
                RefreshRoundCandidates();
            }

            if (roundStartRequested)
            {
                roundStartRequested = false;
                if (!roundActive && !running) StartRound();
                return;
            }

            // 🔴 這裡刻意不 return：整輪的狀態機可能剛把單僱員引擎啟動起來，
            //    那一位的第一步要在同一幀就走，否則每換一位都白白多等一幀。
            if (roundActive) RoundStep();

            if (startRequested)
            {
                startRequested = false;
                if (!running) StartRun();
                return;
            }

            if (running)
            {
                Step();
                return;
            }

            // 只有面板最近真的被畫出來過才重算預估——收起來就不必每秒掃容器。
            if (Environment.TickCount64 - previewWantedAt < 2_000 &&
                Throttle.Pass("RetainerBatchRetrieve-Preview", 1_000))
            {
                RefreshPreview();
                cachedFreeSlots = GetPlayerFreeSlots();
            }
        }
        catch (Exception ex)
        {
            Svc.Log.Error(ex, $"[{InternalName}] 取回流程擲出例外，已停止本輪。");
            // 收尾不再讀容器：剛剛擲例外的可能就是那裡。
            FinishRun("流程發生未預期的錯誤，已停止", readFinal: false);
            if (roundActive) FinishRound(WithWhere("已停止：流程發生未預期的錯誤"), kind: RoundEnd.Failed);
        }
    }

    // ── 取回流程 ─────────────────────────────────────────────────────────────

    private void Step()
    {
        var now = Environment.TickCount64;

        if (runStartTick != 0 && now - runStartTick > MaxRunMs)
        {
            FinishRun("達到單輪時間上限，已停止");
            return;
        }

        if (GetBlockedReason() is { } blocked)
        {
            FinishRun($"已停止：{blocked}");
            return;
        }

        // 🔴 換僱員＝本輪的帳本全部作廢（那是<b>上一位</b>身上的格子）。
        var retainerId = RetainerManager.Instance()->LastSelectedRetainerId;
        if (retainerId != runRetainerId)
        {
            FinishRun("僱員已切換，已停止（清單是針對上一位僱員算的）");
            return;
        }

        if (quota != null)
        {
            QuotaStep(now);
            return;
        }

        var stop = pipeline!.Step(now, runReadQty!, runFire!, FreeSlotsReader);
        if (stop != RetainerRetrievePipeline.StopKind.None) FinishRun(DescribeStop(stop, pipeline));
    }

    private string DescribeStop(RetainerRetrievePipeline.StopKind stop, RetainerRetrievePipeline p) => stop switch
    {
        RetainerRetrievePipeline.StopKind.Done => "完成",
        RetainerRetrievePipeline.StopKind.CapReached => $"已取到上限 {runSlotCap} 格",
        // 🔴 停在看得見的地方：講清楚停在第幾款，也講清楚這是誰的門檻。
        RetainerRetrievePipeline.StopKind.InventoryFull =>
            $"背包空間不足，停在第 {Math.Max(1, p.StartedItems)}/{p.PlanCount} 款" +
            "（AutoRetainer 的背包保留格數擋下的，不一定是背包真的一格不剩；" +
            "可以到 AutoRetainer 設定裡調那個保留值，或先清一些背包再按一次）",
        RetainerRetrievePipeline.StopKind.Unavailable => "一直讀不到僱員道具欄（視窗沒開好或還在載入），已停止",
        RetainerRetrievePipeline.StopKind.ProviderGone => "AutoRetainer 不再回應取回端點，已停止",
        RetainerRetrievePipeline.StopKind.CommandLimit => $"達到單輪指令上限（{RetainerRetrievePipeline.MaxCommandsPerRun} 次），已停止",
        _ => "已停止",
    };

    // ── 讀容器 ───────────────────────────────────────────────────────────────

    /// <summary>只在真的能走訪時才回傳容器，否則回 <c>null</c>。</summary>
    /// <remarks>
    /// 🔴 判的是 <c>Items</c> 不是 <c>GetInventorySlot()</c> 的回傳值：<c>Items</c> 為 null 而
    /// <c>Size &gt; 0</c> 時，<c>GetInventorySlot(i)</c> 回的是「null＋偏移」這種<b>非 null 的假指標</b>，判空一定通過，解參考就是攔不到的 AVE。
    /// ⚠️ <b>刻意不檢查 <c>IsLoaded</c></b>，雖然本外掛別的地方有檢查：提供端
    /// （AutoRetainer <c>RetainerRetrieve.TryGetReadableContainer</c>）只判 <c>Items == null</c>，
    /// 這裡多加一層就會出現「它讀得到、我讀不到」的容器，那會讓下面的存量基準與它不一致，
    /// 表現成「明明取回了卻判成未確認」。<b>要跟提供端看到同一份資料</b>。
    /// </remarks>
    private static InventoryContainer* TryGetReadableContainer(InventoryManager* manager, InventoryType type)
    {
        return InventoryScan.TryGetIgnoringLoaded(manager, type, out var container) ? container : null;
    }

    /// <summary>
    /// 目前開著的僱員身上有幾個 <paramref name="itemId"/>。
    /// </summary>
    /// <returns>
    /// 總數；<b>任何一個</b>容器走不了就回 <c>-1</c>。
    /// ⚠️ -1 是「不知道」不是「沒有」——刻意不回傳部分加總，因為一個偏低的數字會讓呼叫端
    /// 提早收工並把東西留在僱員身上。
    /// </returns>
    private static int GetRetainerQuantity(uint itemId, bool includeCrystals)
    {
        if (itemId == 0) return 0;

        var manager = InventoryManager.Instance();

        var total = 0;

        foreach (var type in InventoryScan.RetainerPages)
        {
            var container = TryGetReadableContainer(manager, type);
            if (container == null) return -1;

            for (var i = 0; i < container->Size; i++)
            {
                var item = container->GetInventorySlot(i);
                if (item == null) return -1;
                if (item->ItemId == itemId) total += item->Quantity;
            }
        }

        if (includeCrystals)
        {
            var crystals = TryGetReadableContainer(manager, InventoryType.RetainerCrystals);
            if (crystals == null) return -1;

            for (var i = 0; i < crystals->Size; i++)
            {
                var item = crystals->GetInventorySlot(i);
                if (item == null) return -1;
                if (item->ItemId == itemId) total += item->Quantity;
            }
        }

        return total;
    }

    /// <summary>
    /// 僱員身上目前有哪些款，照格子順序、去重。
    /// </summary>
    /// <param name="allow">白名單；<c>null</c>＝不篩選。</param>
    /// <param name="slots">符合條件的<b>格子</b>數（不是款數），純粹拿來寫報告。</param>
    /// <param name="accept">另一道篩選（例如只取可上市場的）；<c>null</c>＝不篩。</param>
    /// <returns>讀不到任何一個容器時回 <c>null</c>——這與「僱員是空的」是不同的答案。</returns>
    private static List<uint>? BuildPlan(HashSet<uint>? allow, bool includeCrystals, out int slots, Func<uint, bool>? accept = null)
    {
        slots = 0;

        var manager = InventoryManager.Instance();

        // 頁的順序就是取回的順序。
        var types = new List<InventoryType>(InventoryScan.RetainerPages);
        if (includeCrystals) types.Add(InventoryType.RetainerCrystals);

        var seen = new HashSet<uint>();
        var result = new List<uint>();

        foreach (var type in types)
        {
            var container = TryGetReadableContainer(manager, type);
            if (container == null) return null;

            for (var i = 0; i < container->Size; i++)
            {
                var item = container->GetInventorySlot(i);
                if (item == null) return null;

                // 🔴 先確認這一格真的有東西，再拿 ItemId 去用。
                if (item->ItemId == 0 || item->Quantity <= 0) continue;

                var id = item->ItemId;
                if (allow != null && !allow.Contains(id)) continue;
                if (accept != null && !accept(id)) continue;

                slots++;
                if (seen.Add(id)) result.Add(id);
            }
        }

        return result;
    }

    /// <summary>玩家背包還有幾個空格。讀不到的容器一律跳過（只會少算，不會多算）。</summary>
    private static int GetPlayerFreeSlots()
    {
        var manager = InventoryManager.Instance();

        var free = 0;
        foreach (var type in InventoryScan.PlayerBags)
        {
            var container = TryGetReadableContainer(manager, type);
            if (container == null) continue;

            for (var i = 0; i < container->Size; i++)
            {
                var item = container->GetInventorySlot(i);
                if (item == null) continue;
                if (item->ItemId == 0) free++;
            }
        }

        return free;
    }

    /// <summary>這款道具能不能在市場布告板上架（查台服 Item 表；查不到列＝不能）。</summary>
    private bool IsMarketableItem(uint itemId)
    {
        if (marketableCache.TryGetValue(itemId, out var known)) return known;

        var row = Svc.Data.GetExcelSheet<Item>().GetRowOrDefault(itemId);
        var ok = row is { } r && RetainerMarketBudget.IsMarketable(r.ItemSearchCategory.RowId, r.IsUntradable);
        marketableCache[itemId] = ok;
        return ok;
    }

    /// <summary>這個角色所有可用僱員的市場空位合計；讀不到回 <c>null</c>（原因在 <paramref name="reason"/>）。</summary>
    /// <remarks>
    /// 🔴 只在 framework tick 上叫：同一幀把純量抄完，不留任何原生指標。
    /// ⚠️ 上架數是僱員結構上的計數器，剛上架或剛賣掉時會落後；多取的留在背包，可以接受。
    /// </remarks>
    private static int? ReadMarketFreeSlots(out int counted, out string reason)
    {
        counted = 0;

        RetainerManager* manager;
        try
        {
            manager = RetainerManager.Instance();
        }
        catch (InvalidOperationException)
        {
            reason = "找不到僱員資料的位置";
            return null;
        }

        if (manager == null)
        {
            reason = "找不到僱員資料";
            return null;
        }

        var slots = new List<RetainerMarketBudget.RetainerMarketSlot>(10);
        var retainers = manager->Retainers;
        for (var i = 0; i < retainers.Length; i++)
        {
            var retainer = retainers[i];
            slots.Add(new(retainer.RetainerId, retainer.Available, retainer.MarketItemCount));
        }

        return RetainerMarketBudget.SumFreeSlots(manager->IsReady, slots, out counted, out reason);
    }

    /// <summary>決定「只取可上市場」這次的上限格數；自動讀不到就退回手動，並在聊天欄說一次。</summary>
    private int ResolveMarketCap(out string source)
    {
        var useAuto = Config.MarketableAutoCap;
        var counted = 0;
        var why = string.Empty;
        var auto = useAuto ? ReadMarketFreeSlots(out counted, out why) : null;
        var cap = RetainerMarketBudget.ResolveCap(useAuto, auto, Config.MarketableManualCap, out var fellBack);

        if (!useAuto)
        {
            source = "手動";
        }
        else if (!fellBack)
        {
            source = $"自動：{counted} 位僱員的市場空位合計";
        }
        else
        {
            source = $"手動（自動讀不到：{why}）";
            var text = $"讀不到僱員的市場上架數（{why}），這次改用手動上限 {cap} 格。";
            Svc.Log.Information($"[{InternalName}] {text}");
            Svc.Chat.Print($"[TC Toolbox] 僱員批次取回：{text}");
        }

        return cap;
    }

    /// <summary>現在不能取回的原因；<c>null</c>＝可以。</summary>
    private static string? GetBlockedReason()
    {
        if (AutomationGate.GetManualBasicBlockedReason() is { } basic)
            return basic;

        // 🔴 這是提供端唯一的前置條件：那兩個 addon 有沒有開好。誰開的都算數。
        if (!IsRetainerInventoryOpen())
            return "請先開啟僱員的道具欄視窗（傳喚鈴→選僱員→道具管理）。";

        return null;
    }

    /// <summary>僱員道具欄視窗現在開著嗎（大視窗與小視窗都算）。</summary>
    private static bool IsRetainerInventoryOpen() =>
        UiHelper.IsAddonReady(RetainerInventoryAddons[0]) ||
        UiHelper.IsAddonReady(RetainerInventoryAddons[1]);

    // ── 篩選器 ───────────────────────────────────────────────────────────────

    /// <summary>下拉裡那個「作用中的製作清單缺料」選項的字。標籤與選項要同一份字才對得起來。</summary>
    private const string CraftShortageLabel = "作用中的製作清單缺料";

    /// <summary>下拉裡「只取可上市場」那個選項的字。</summary>
    private const string MarketableLabel = "只取可上市場的道具（有上限）";

    /// <summary>白名單來源是不是「作用中的製作清單缺料」。</summary>
    private bool UsesCraftShortage => Config.Scope == RetainerBatchRetrieveScope.ActiveCraftShortage;

    private bool UsesMarketable => Config.Scope == RetainerBatchRetrieveScope.MarketableOnly;

    /// <summary>AllaganTools 清單（含「全部」）；認不得的列舉值也落在這裡，與加新範圍之前一樣。</summary>
    private bool UsesFilterList => !UsesCraftShortage && !UsesMarketable && !UsesQuota;

    /// <summary>目前實際生效的清單鍵／名稱；空字串＝不篩選（整批取回）。</summary>
    /// <remarks>缺料與可上市場範圍一律回空字串：那兩條路徑的白名單與這兩個設定欄位無關。</remarks>
    private string EffectiveFilter() =>
        !UsesFilterList
            ? string.Empty
            : Config.UseCustomFilterName ? Config.CustomFilterName.Trim() : Config.FilterKey;

    /// <summary>寫進記錄用的範圍描述。</summary>
    private string DescribeScope()
    {
        if (UsesCraftShortage) return CraftShortageLabel;
        if (UsesMarketable) return "只取可上市場的道具";
        if (UsesQuota) return QuotaLabel;

        var filter = EffectiveFilter();
        return filter.Length > 0 ? DescribeFilter(filter) : "全部";
    }

    /// <summary>重新問 AllaganTools 有哪些搜尋清單。</summary>
    /// <remarks>
    /// ⚠️ 「問得到但一個都沒有」與「問不到」是兩件事，畫面上要分開講：前者是使用者還沒建
    /// 搜尋清單（很常見），後者是 AllaganTools 沒裝。兩種都畫成空下拉會讓人一直找不到原因。
    /// </remarks>
    private void RefreshFilterChoices()
    {
        filterChoices.Clear();
        filterChoicesKnown = AllaganToolsIpc.TryGetSearchFilters(out var found, out filterChoicesReason);

        if (!filterChoicesKnown) return;

        foreach (var pair in found)
        {
            filterChoices[pair.Key] = pair.Value;
        }
    }

    /// <summary>重新問某份清單現在包含哪些道具。</summary>
    /// <remarks>🔴 對方那側會整份重算，只在使用者換清單／按重新整理／開始取回時叫。</remarks>
    private bool RefreshFilterItems(string keyOrName)
    {
        var ok = AllaganToolsIpc.TryGetFilterItems(keyOrName, out var items, out filterItemsReason);

        filterItems = ok ? items : null;
        filterItemsFor = ok ? keyOrName : string.Empty;
        filterItemsFetchedAt = ok ? Environment.TickCount64 : 0;
        return ok;
    }

    /// <summary>重新問 AllaganTools：作用中的製作清單現在要從僱員取回哪些東西。</summary>
    /// <remarks>
    /// 🔴 「問得到但空的」與「問不到」是兩件事：前者是這張清單真的不缺（或沒有作用中的清單），
    /// 後者是 AllaganTools 不在。畫成同一句話會讓人去建一張他根本不需要的清單。
    /// </remarks>
    private bool RefreshCraftShortage()
    {
        var ok = AllaganToolsIpc.TryGetRetrievalItems(out var items, out craftShortageReason);

        craftShortage = ok ? items : null;
        craftShortageFetchedAt = ok ? Environment.TickCount64 : 0;
        return ok;
    }

    // ── 開始／結束 ───────────────────────────────────────────────────────────

    /// <remarks>
    /// 🔴 只在 framework tick 上被叫（按鈕只登記請求）。整段包 try：失敗要收成一句看得見的摘要，不往外擲。
    /// </remarks>
    private void StartRun()
    {
        try
        {
            ResetRun();

            if (GetBlockedReason() is { } blocked)
            {
                lastSummary = blocked;
                return;
            }

            if (!AutoRetainerIpc.SupportsItemRetrieve(out _, out var unsupported))
            {
                lastSummary = unsupported;
                return;
            }

            // 🔴 AutoRetainer 正在跑它自己的任務鏈時不要插隊：它可能正要關視窗或換僱員，
            //    而那會讓我們算好的 plan 指到別人身上。
            //    ⚠️ 它逾時會回報「忙」（fail-safe 的那一邊），所以這裡偶爾會多擋一次——
            //    代價只是使用者再按一下，方向是對的。
            if (AutoRetainerIpc.TryGetIsBusy(out var busy) && busy)
            {
                lastSummary = "AutoRetainer 正在跑自己的作業，等它結束再按一次。";
                return;
            }

            if (UsesQuota)
            {
                StartQuotaRun();
                return;
            }

            HashSet<uint>? allow = null;
            var filter = EffectiveFilter();
            if (UsesCraftShortage)
            {
                // 開跑一定重問一次：面板上那份可能是幾分鐘前的，中間清單早就被做掉一截。
                if (!RefreshCraftShortage())
                {
                    lastSummary = craftShortageReason;
                    return;
                }

                var targets = craftShortage!;
                if (targets.Count == 0)
                {
                    lastSummary = "這張製作清單沒有要從僱員取回的東西。";
                    return;
                }

                retrieveTargets = targets;
                allow = [.. targets.Keys];
            }
            else if (filter.Length > 0)
            {
                if (!RefreshFilterItems(filter))
                {
                    lastSummary = filterItemsReason;
                    return;
                }

                allow = filterItems;
                if (allow is { Count: 0 })
                {
                    lastSummary = "這份清單目前一件道具都不包含，沒有東西可以取回。";
                    return;
                }
            }

            Func<uint, bool>? accept = null;
            if (UsesMarketable)
            {
                // 整輪時所有僱員共用開跑那一刻算的上限，這一位只拿剩下的額度。
                int cap;
                if (roundActive && roundSlotCap is { } roundCap)
                {
                    cap = RetainerMarketBudget.Remaining(roundCap, roundConfirmedSlots);
                    runCapSource = $"整輪剩下的額度，{roundCapSource}";
                }
                else
                {
                    cap = ResolveMarketCap(out runCapSource);
                }

                if (cap <= 0)
                {
                    lastSummary = $"上限是 0 格（{runCapSource}），沒有要取的。";
                    Svc.Log.Information($"[{InternalName}] 不開始批次取回：{lastSummary}");
                    return;
                }

                runSlotCap = cap;
                accept = marketableFilter ??= IsMarketableItem;
            }

            var built = BuildPlan(allow, Config.IncludeCrystals, out var slots, accept);
            if (built == null)
            {
                lastSummary = "讀不到僱員道具欄，請確認視窗已經開好再按一次。";
                return;
            }

            if (built.Count == 0)
            {
                lastSummary = UsesCraftShortage
                    ? "這位僱員身上沒有這張製作清單缺的東西。"
                    : UsesMarketable
                    ? "這位僱員身上沒有能上市場的道具。"
                    : filter.Length > 0
                        ? "僱員身上沒有符合這份清單的道具。"
                        : "僱員道具欄是空的。";
                return;
            }

            // 連續送出要扣掉在途件數再比 AutoRetainer 的背包保留格，問不到保留格就只能逐件確認。
            var pipelined = AutoRetainerIpc.TryGetRetrieveReserveSlots(out var reserve);
            if (!pipelined) NoticeSerialFallback();

            var includeCrystals = Config.IncludeCrystals;
            runReadQty = id => GetRetainerQuantity(id, includeCrystals);
            // hqOnly 一律 false：這是「整批取回」，優質與普通品都要。
            runFire = id => (AutoRetainerIpc.TryRetrieveSlotById(id, false, includeCrystals, out var r), r);
            pipeline = new RetainerRetrievePipeline(
                built,
                new RetainerRetrievePipeline.Options(
                    MaxInFlight: pipelined ? PipelinedMaxInFlight : 1,
                    FireGapMs: pipelined ? PipelinedFireGapMs : Math.Max(50, Config.StepIntervalMs),
                    ConfirmTimeoutMs: ConfirmTimeoutMs,
                    ReserveSlots: pipelined ? reserve : null,
                    SlotCap: runSlotCap,
                    Targets: retrieveTargets))
            {
                Log = text => Svc.Log.Information($"[{InternalName}] {text}"),
            };

            runRetainerId = RetainerManager.Instance()->LastSelectedRetainerId;
            runStartTick = Environment.TickCount64;
            lastSummary = string.Empty;
            running = true;

            // 讓提供端忘掉上一輪還記著的在途格子，被伺服器拒絕的那些才會立刻重新被提供，
            // 而不是等它自己的 10 秒逾時。
            AutoRetainerIpc.ResetRetrieveTracking();

            Svc.Log.Information(
                $"[{InternalName}] 開始批次取回：{built.Count} 款、{slots} 格，" +
                $"範圍＝{DescribeScope()}，" +
                (runSlotCap is { } startCap ? $"上限 {startCap} 格（{runCapSource}），" : string.Empty) +
                $"水晶頁{(includeCrystals ? "納入" : "不納入")}，" +
                (pipelined
                    ? $"連續送出（每 {PipelinedFireGapMs}ms 一發、最多 {PipelinedMaxInFlight} 發在途，AutoRetainer 背包保留 {reserve} 格），"
                    : $"逐件確認（間隔 {Config.StepIntervalMs}ms），") +
                $"背包空格 {GetPlayerFreeSlots()}。");
        }
        catch (Exception ex)
        {
            Svc.Log.Error(ex, $"[{InternalName}] 準備批次取回時擲出例外。");
            ResetRun();
            lastSummary = "準備取回時發生錯誤，詳見記錄。";
        }
    }

    /// <summary>退回逐件確認時在聊天欄說一次（對象、退回成什麼、原因）。</summary>
    private void NoticeSerialFallback()
    {
        if (serialFallbackNoticed) return;
        serialFallbackNoticed = true;

        const string text =
            "問不到 AutoRetainer 的背包保留格數（版本較舊），這次退回逐件確認：每一件等到手才送下一件，比較慢。" +
            "更新 AutoRetainer 後就會改成連續送出。";
        Svc.Log.Information($"[{InternalName}] {text}");
        Svc.Chat.Print($"[TC Toolbox] 僱員批次取回：{text}");
    }

    /// <param name="readFinal">收尾前最後讀一次存量，確認還在途的那幾發；流程剛擲例外時傳 <c>false</c>。</param>
    private void FinishRun(string reason, bool readFinal = true)
    {
        if (quota != null)
        {
            FinishQuotaRun(reason, readFinal);
            return;
        }

        var now = Environment.TickCount64;
        var elapsed = runStartTick == 0 ? 0 : now - runStartTick;
        var p = pipeline;

        // 停止時還在途的：最後確認一次，剩下的記成未確認（絕不算成功）。
        var leftInFlight = 0;
        if (p is { InFlightCount: > 0 })
        {
            try
            {
                leftInFlight = p.Abandon(now, readFinal ? runReadQty! : static _ => -1);
            }
            catch (Exception ex)
            {
                Svc.Log.Error(ex, $"[{InternalName}] 收尾時最後一次讀僱員存量擲出例外，還在途的一律記成未確認。");
                leftInFlight = p.Abandon(now, static _ => -1);
            }
        }

        var stoppedAt = p is not { PlanCount: > 0 } ? string.Empty : $"（進度 {Math.Min(p.StartedItems, p.PlanCount)}/{p.PlanCount} 款）";
        var confirmedQuantity = p?.ConfirmedQuantity ?? 0;
        var confirmedCommands = p?.ConfirmedCommands ?? 0;
        var unconfirmed = p?.UnconfirmedCommands ?? 0;
        var skippedUnique = p?.SkippedUnique ?? 0;
        var skippedOther = p?.SkippedOther ?? 0;

        // 🔴 報告裡「已確認取回」與「送出的指令」是<b>兩個</b>數字，刻意不合併：
        //    送出不等於成功，把它們併成一個就等於在說謊。
        var summary =
            $"{reason}{stoppedAt}：已確認取回 {confirmedQuantity} 件／{confirmedCommands} 次，" +
            $"送出 {p?.CommandsFired ?? 0} 次（涵蓋 {p?.CommandedQuantity ?? 0} 件）" +
            (unconfirmed > 0
                ? $"，其中 {unconfirmed} 次沒能確認落地" + (leftInFlight > 0 ? $"（{leftInFlight} 次是停止時還在途）" : string.Empty)
                : string.Empty) +
            (skippedUnique > 0 ? $"，跳過 {skippedUnique} 款獨占道具（身上已有一個，遊戲永遠拒絕）" : string.Empty) +
            (skippedOther > 0 ? $"，另跳過 {skippedOther} 款" : string.Empty) +
            (runSlotCap is { } cap ? $"，可上市場上限 {cap} 格（{runCapSource}）已取 {confirmedCommands} 格" : string.Empty) +
            $"，耗時 {elapsed / 1000.0:0.0} 秒。";

        lastSummary = summary;
        Svc.Log.Information($"[{InternalName}] {summary}");

        // 整輪模式下逐位僱員各報一次會洗版，改成收在整輪結束時報一句。
        if (roundActive)
        {
            roundConfirmedQuantity += confirmedQuantity;
            roundConfirmedSlots += confirmedCommands;
            RecordRoundResult(summary);
        }
        else if (Config.NotifyOnFinish)
        {
            Svc.Chat.Print($"[TC Toolbox] 僱員批次取回：{summary}");
        }

        ResetRun();
        Throttle.Reset("RetainerBatchRetrieve-Preview");
    }

    private string DescribeFilter(string keyOrName) =>
        filterChoices.TryGetValue(keyOrName, out var name) ? $"清單「{name}」" : $"清單「{keyOrName}」";

    // ── 預估 ─────────────────────────────────────────────────────────────────

    /// <summary>
    /// 重算面板上的「這樣按下去會取回幾款」。
    /// </summary>
    /// <remarks>
    /// 📌 這裡<b>只走本地容器</b>，不打任何 IPC——用的是上次快取下來的清單白名單。
    /// 所以每秒重算是便宜的，而真正貴的那一步（問 AllaganTools 要清單內容）留給
    /// 「換清單／按重新整理／開始取回」。
    /// </remarks>
    private void RefreshPreview()
    {
        // 僱員資料不必開著道具欄也讀得到，所以放在「視窗沒開」的早退之前。
        if (UsesMarketable && Config.MarketableAutoCap)
        {
            previewAutoCap = ReadMarketFreeSlots(out previewAutoCapRetainers, out previewAutoCapReason);
        }
        else
        {
            previewAutoCap = null;
            previewAutoCapReason = string.Empty;
        }

        if (GetBlockedReason() is { } blocked)
        {
            previewCount = null;
            previewReason = blocked;
            return;
        }

        HashSet<uint>? allow = null;
        var filter = EffectiveFilter();
        if (UsesQuota)
        {
            allow = QuotaItemIds();
            if (allow.Count == 0)
            {
                previewCount = 0;
                previewReason = "指定數量清單裡沒有還要取的道具。";
                return;
            }
        }
        else if (UsesCraftShortage)
        {
            if (craftShortage == null)
            {
                previewCount = null;
                previewReason = craftShortageReason.Length > 0
                    ? craftShortageReason
                    : "還沒讀取製作清單的缺料，按一下「重新整理缺料」。";
                return;
            }

            if (craftShortage.Count == 0)
            {
                // 🔴 這是「問到了，答案是不缺」，不是錯誤：畫成 0 款＋原因，不要畫成「？」。
                previewCount = 0;
                previewReason = "這張製作清單沒有要從僱員取回的東西。";
                return;
            }

            allow = [.. craftShortage.Keys];
        }
        else if (filter.Length > 0)
        {
            if (filterItems == null || filterItemsFor != filter)
            {
                previewCount = null;
                previewReason = filterItemsReason.Length > 0
                    ? filterItemsReason
                    : "還沒讀取這份清單的內容，按一下「重新整理清單」。";
                return;
            }

            allow = filterItems;
        }

        Func<uint, bool>? accept = UsesMarketable ? (marketableFilter ??= IsMarketableItem) : null;
        var built = BuildPlan(allow, Config.IncludeCrystals, out var slots, accept);
        if (built == null)
        {
            previewCount = null;
            previewReason = "讀不到僱員道具欄";
            return;
        }

        previewReason = string.Empty;
        previewCount = built.Count;
        previewSlots = slots;
    }

    // ── UI ───────────────────────────────────────────────────────────────────

    public override void DrawConfig()
    {
        // 🔴 這裡只登記「有人在看」，真正的掃描在 framework tick 上做（見 OnFrameworkUpdate）。
        previewWantedAt = Environment.TickCount64;

        DrawScopePicker();
        ImGui.Separator();
        DrawRunControls();
        ImGui.Separator();
        DrawRoundControls();
        ImGui.Separator();
        DrawOptions();
    }

    private void DrawScopePicker()
    {
        if (!filterChoicesKnown && Throttle.Pass("RetainerBatchRetrieve-Filters", 10_000))
            filterChoicesRequested = true;

        if (UsesCraftShortage && craftShortage == null &&
            Throttle.Pass("RetainerBatchRetrieve-CraftShortage", 10_000))
        {
            craftShortageRequested = true;
        }

        var useCustom = UsesFilterList && Config.UseCustomFilterName;

        var label = UsesCraftShortage
            ? CraftShortageLabel
            : UsesMarketable
            ? MarketableLabel
            : UsesQuota
            ? QuotaLabel
            : useCustom
                ? (Config.CustomFilterName.Trim().Length > 0 ? $"自訂：{Config.CustomFilterName.Trim()}" : "自訂：（還沒填名稱）")
                : Config.FilterKey.Length == 0
                    ? "全部（不篩選）"
                    : filterChoices.TryGetValue(Config.FilterKey, out var known)
                        ? known
                        : $"{Config.FilterKey}（這份清單目前不在 AllaganTools 的搜尋清單裡）";

        ImGui.SetNextItemWidth(UiScale.Px(320f));
        if (ImGui.BeginCombo("取回範圍##retainerBatchRetrieveScope", label))
        {
            if (ImGui.Selectable("全部（不篩選）", UsesFilterList && !useCustom && Config.FilterKey.Length == 0))
            {
                Config.Scope = RetainerBatchRetrieveScope.FilterList;
                Config.FilterKey = string.Empty;
                Config.UseCustomFilterName = false;
                Plugin.Instance.Config.Save();
                Throttle.Reset("RetainerBatchRetrieve-Preview");
            }

            if (ImGui.Selectable(CraftShortageLabel, UsesCraftShortage))
            {
                // 🔴 刻意不動 FilterKey／CustomFilterName：使用者切回去時那份選擇還在。
                Config.Scope = RetainerBatchRetrieveScope.ActiveCraftShortage;
                Config.UseCustomFilterName = false;
                Plugin.Instance.Config.Save();
                craftShortageRequested = true;
            }

            if (ImGui.Selectable(MarketableLabel, UsesMarketable))
            {
                Config.Scope = RetainerBatchRetrieveScope.MarketableOnly;
                Config.UseCustomFilterName = false;
                Plugin.Instance.Config.Save();
                Throttle.Reset("RetainerBatchRetrieve-Preview");
            }

            if (ImGui.Selectable(QuotaLabel, UsesQuota))
            {
                Config.Scope = RetainerBatchRetrieveScope.QuotaList;
                Config.UseCustomFilterName = false;
                Plugin.Instance.Config.Save();
                Throttle.Reset("RetainerBatchRetrieve-Preview");
            }

            foreach (var pair in filterChoices)
            {
                if (!ImGui.Selectable(pair.Value, UsesFilterList && !useCustom && Config.FilterKey == pair.Key))
                    continue;

                Config.Scope = RetainerBatchRetrieveScope.FilterList;
                Config.FilterKey = pair.Key;
                Config.UseCustomFilterName = false;
                Plugin.Instance.Config.Save();
                filterRefreshRequest = pair.Key;
            }

            if (ImGui.Selectable("自訂：直接輸入清單名稱…", useCustom))
            {
                Config.Scope = RetainerBatchRetrieveScope.FilterList;
                Config.UseCustomFilterName = true;
                Plugin.Instance.Config.Save();
                Throttle.Reset("RetainerBatchRetrieve-Preview");
            }

            ImGui.EndCombo();
        }

        if (UsesCraftShortage)
        {
            DrawCraftShortageStatus();
            return;
        }

        if (UsesMarketable)
        {
            DrawMarketableStatus();
            return;
        }

        if (UsesQuota)
        {
            DrawQuotaEditor();
            return;
        }

        // ⚠️ 「問得到但一個都沒有」與「問不到」要分開講，否則使用者看到空下拉會不知道要修什麼。
        if (!filterChoicesKnown)
        {
            ImGui.TextDisabled($"清單下拉是空的：{filterChoicesReason}沒有 AllaganTools 也能用，只是不能篩選。");
        }
        else if (filterChoices.Count == 0)
        {
            ImGui.TextDisabled("AllaganTools 有裝，但你目前沒有任何「搜尋清單」。");
            HelpText.Fold(
                "排序清單與遊戲道具清單不會出現在這個下拉裡（對方的端點只列搜尋清單），" +
                "那兩種請改用下面的「自訂」直接打名稱。", sameLine: true);
        }

        if (useCustom)
        {
            var custom = Config.CustomFilterName;
            ImGui.SetNextItemWidth(UiScale.Px(320f));
            if (ImGui.InputTextWithHint("##retainerBatchRetrieveCustom", "AllaganTools 清單名稱或 key…", ref custom, 128))
            {
                Config.CustomFilterName = custom;
                Plugin.Instance.Config.Save();
            }

            ImGui.SameLine();
            if (ImGui.Button("讀取這份清單##retainerBatchRetrieveLoadCustom"))
                filterRefreshRequest = Config.CustomFilterName.Trim();

            if (ImGui.IsItemHovered())
            {
                TcUi.Tooltip(
                    "AllaganTools 那支端點收「清單 key」也收「清單名稱」，\n" +
                    "所以排序清單／遊戲道具清單也可以用——只是它們不會出現在上面的下拉裡。");
            }
        }

        if (EffectiveFilter().Length > 0)
        {
            if (ImGui.Button("重新整理清單##retainerBatchRetrieveRefresh"))
                filterRefreshRequest = EffectiveFilter();

            if (ImGui.IsItemHovered())
            {
                TcUi.Tooltip(
                    "重新問 AllaganTools 這份清單現在包含哪些道具。\n" +
                    "刻意不自動重問：對方每問一次都要把整份清單重算一遍。");
            }

            ImGui.SameLine();
            if (filterItems != null && filterItemsFor == EffectiveFilter())
            {
                var age = (Environment.TickCount64 - filterItemsFetchedAt) / 1000;
                ImGui.TextDisabled($"清單含 {filterItems.Count} 款道具（{age} 秒前讀取）");
            }
            else
            {
                ImGui.TextDisabled($"？（{(filterItemsReason.Length > 0 ? filterItemsReason : "還沒讀取")}）");
            }
        }
    }

    /// <summary>缺料模式的狀態列：讀到幾款、多久前讀的，還是根本問不到。</summary>
    private void DrawCraftShortageStatus()
    {
        if (ImGui.Button("重新整理缺料##retainerBatchRetrieveCraftRefresh"))
            craftShortageRequested = true;

        if (ImGui.IsItemHovered())
        {
            TcUi.Tooltip(
                "重新問 AllaganTools：你現在「作用中」的那張製作清單還缺什麼、\n" +
                "其中多少打算從僱員身上拿回來。\n" +
                "換清單或剛做掉幾個之後按一下，開始取回時也會自動再問一次。");
        }

        ImGui.SameLine();
        if (craftShortage == null)
        {
            ImGui.TextDisabled($"？（{(craftShortageReason.Length > 0 ? craftShortageReason : "還沒讀取")}）");
        }
        else if (craftShortage.Count == 0)
        {
            ImGui.TextDisabled("這張清單沒有要取回的東西");
        }
        else
        {
            var age = (Environment.TickCount64 - craftShortageFetchedAt) / 1000;
            ImGui.TextDisabled($"清單要取回 {craftShortage.Count} 款（{age} 秒前讀取）");
        }

        ImGui.TextDisabled("只取這張清單還缺、而且這位僱員身上有的那幾款，取夠就停。");
        if (ImGui.IsItemHovered())
        {
            TcUi.Tooltip(
                "⚠ 取回是以「一整格」為單位送出的（AutoRetainer 的端點只能整格取），\n" +
                "所以湊到最後一格時會整格拿回來，可能比清單需要的多一些。\n" +
                "刻意不去拆格：拆格要另外開數量對話框，那是完全不同的一條路徑。\n" +
                "另外，這裡的數字是 AllaganTools 算出來「打算從外部來源拿」的量，\n" +
                "不是總缺量，而且不分優質／普通品。");
        }
    }

    /// <summary>「只取可上市場」的上限設定列。數字一律讀 framework tick 算好的快取。</summary>
    private void DrawMarketableStatus()
    {
        var auto = Config.MarketableAutoCap;
        if (ImGui.Checkbox("上限＝所有僱員的市場空位合計##retainerBatchRetrieveAutoCap", ref auto))
        {
            Config.MarketableAutoCap = auto;
            Plugin.Instance.Config.Save();
            Throttle.Reset("RetainerBatchRetrieve-Preview");
        }

        if (ImGui.IsItemHovered())
        {
            TcUi.Tooltip(
                "開始時讀這個角色每位僱員目前掛了幾件，用 20 減掉再加總。\n" +
                "這個數字是遊戲僱員資料上的計數器，剛上架或剛賣掉時可能還沒更新，\n" +
                "所以可能和實際差幾格——多取的留在背包，少取的再按一次就好。\n" +
                "讀不到時改用下面的手動上限，並在聊天欄說一次。");
        }

        if (auto)
        {
            ImGui.SameLine();
            if (previewAutoCap is { } free)
                ImGui.TextDisabled($"目前 {free} 格（{previewAutoCapRetainers} 位僱員）");
            else
                ImGui.TextDisabled($"？（{(previewAutoCapReason.Length > 0 ? previewAutoCapReason : "還沒讀取")}）");
        }

        var manual = Config.MarketableManualCap;
        ImGui.SetNextItemWidth(UiScale.Px(120f));
        if (ImGui.InputInt("手動上限（格）##retainerBatchRetrieveManualCap", ref manual))
        {
            Config.MarketableManualCap = RetainerMarketBudget.ClampManual(manual);
            Plugin.Instance.Config.Save();
        }

        if (ImGui.IsItemHovered())
        {
            TcUi.Tooltip(auto
                ? "自動讀不到僱員的上架數時才用這個值。"
                : $"最多取這麼多格就停（{RetainerMarketBudget.ManualCapMin}～{RetainerMarketBudget.ManualCapMax}）。");
        }

        ImGui.TextDisabled("只取能在市場布告板上架的道具（有市場分類、不是不可交易），取到上限格數就停。");
        if (ImGui.IsItemHovered())
        {
            TcUi.Tooltip(
                "上限以「格」計：同一款分成好幾疊就算好幾格。\n" +
                "整輪取回時，所有僱員共用開始那一刻算出來的同一個上限。\n" +
                "水晶頁照下面「連水晶頁一起取回」那一格決定。");
        }
    }

    private void DrawRunControls()
    {
        // 「不知道」要在列上看得見：算不出來時畫「？」與原因，不畫 0。
        ImGui.AlignTextToFramePadding();
        if (previewCount is not { } count)
            ImGui.TextDisabled($"可取回：？（{previewReason}）");
        else if (count == 0 && previewReason.Length > 0)
            ImGui.TextDisabled($"可取回：0 款（{previewReason}）");
        else if (UsesMarketable)
            ImGui.TextUnformatted($"可取回：{count} 款（{previewSlots} 格）");
        else
            ImGui.TextUnformatted($"可取回：{count} 款");

        ImGui.SameLine();
        var freeSlots = cachedFreeSlots;
        if (freeSlots == 0)
            ImGui.TextColored(TcUi.ToneColor(TcTone.Error), "　背包空格：0");
        else
            ImGui.TextDisabled($"　背包空格：{freeSlots}");

        ImGui.Spacing();

        if (running)
        {
            if (ImGui.Button("停止取回##retainerBatchRetrieveStop"))
                stopRequested = true;

            ImGui.SameLine();
            var p = pipeline;
            ImGui.TextColored(
                new Vector4(1f, 0.85f, 0.35f, 1f),
                quota is { } q
                    ? $"進行中（已確認取回 {q.ConfirmedQuantity} 件）"
                    : p == null
                    ? "進行中"
                    : $"進行中 {Math.Min(p.StartedItems, p.PlanCount)}/{p.PlanCount} 款" +
                      $"（已確認取回 {p.ConfirmedQuantity} 件" +
                      (runSlotCap is { } cap ? $"，{p.ConfirmedCommands}/{cap} 格）" : "）"));
            return;
        }

        if (startRequested)
        {
            ImGui.TextColored(new Vector4(1f, 0.85f, 0.35f, 1f), "準備中…");
            return;
        }

        var blocked = previewCount is null or 0;
        if (blocked) ImGui.BeginDisabled();

        var clicked = ImGui.Button("開始取回##retainerBatchRetrieveStart");

        if (blocked) ImGui.EndDisabled();

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            TcUi.Tooltip(previewCount is null
                ? previewReason
                : previewCount == 0
                    ? (previewReason.Length > 0 ? previewReason : "目前沒有符合條件的道具。")
                    : "把目前開著的僱員道具欄裡符合範圍的道具整批取回背包。\n" +
                      "連續送出、邊送邊確認，每一件都要真的離開僱員才算數，過程中可以隨時停止。\n" +
                      "需要 AutoRetainer 提供取回端點；背包不夠時會停下來並說停在第幾款。");
        }

        if (clicked && !blocked) startRequested = true;

        if (lastSummary.Length > 0)
            ImGui.TextDisabled($"上次結果：{lastSummary}");
    }

    private void DrawOptions()
    {
        var interval = Config.StepIntervalMs;
        ImGui.SetNextItemWidth(UiScale.Px(240f));
        if (ImGui.SliderInt("逐件確認時每次取回的間隔（毫秒）##retainerBatchRetrieveInterval", ref interval, 100, 2_000))
        {
            Config.StepIntervalMs = interval;
            Plugin.Instance.Config.Save();
        }

        if (ImGui.IsItemHovered())
        {
            TcUi.Tooltip(
                "AutoRetainer 夠新時一律連續送出：每 0.15 秒一發、邊送邊確認，這個間隔不生效\n" +
                "（和 AutoRetainer 稀有品繳交循環取回的節奏一樣；伺服器大約每 0.13 秒消化一格）。\n" +
                "只有 AutoRetainer 版本較舊、退回逐件確認時才用這個間隔。");
        }

        var includeCrystals = Config.IncludeCrystals;
        if (ImGui.Checkbox("連水晶頁一起取回##retainerBatchRetrieveCrystals", ref includeCrystals))
        {
            Config.IncludeCrystals = includeCrystals;
            Plugin.Instance.Config.Save();
            Throttle.Reset("RetainerBatchRetrieve-Preview");
        }

        if (ImGui.IsItemHovered())
        {
            TcUi.Tooltip(
                "預設關閉。水晶是遊戲已知在「寄放」時一定會跳數量對話框的類別，\n" +
                "「取回」會不會也跳，在這個客戶端上還沒有驗證過——\n" +
                "真的跳了而沒有人回答，這一輪會停在那裡等到逾時。");
        }

        var notify = Config.NotifyOnFinish;
        if (ImGui.Checkbox("結束時在聊天欄報告##retainerBatchRetrieveNotify", ref notify))
        {
            Config.NotifyOnFinish = notify;
            Plugin.Instance.Config.Save();
        }

        ImGui.TextColored(
            TcUi.ToneColor(TcTone.Warning),
            "⚠ 上面的單一僱員取回需要你自己先開好僱員道具欄視窗，本模組不會叫 AutoRetainer 走去傳喚鈴；");
        HelpText.Fold("「整輪取回」才會，而且一樣是按了才會。兩者都要裝 AutoRetainer。", sameLine: true);
    }

    // ── 整輪取回（依序走完每一位僱員） ───────────────────────────────────────
    //
    // 🔴 純手動：按一次跑一輪。不訂閱 AutoRetainer 的任何事件、不用 RequestCharacterPostprocess。
    // 🔴 零市場動作：對 Marketbuddy 只掛／解停止鎖，不掛售、不改價、不下架。
    // 🔴 開跑前 AutoRetainer 忙就拒絕；跑到一半它自己動起來就整輪放棄（不排隊等它）。
    // 🔴 本插件不點任何原生視窗：選僱員、開道具欄、回清單、關鈴全由 AutoRetainer 做。
    // 狀態機本體在 Core/RetainerRoundFlow（純邏輯），這裡只負責觀察與執行它要的動作。

    /// <summary>整輪的時間上限（毫秒）。失控保險絲，不是業務規則。</summary>
    private const int MaxRoundMs = 45 * 60 * 1_000;

    /// <summary>整輪怎麼結束的；決定聊天欄要不要說、要不要描述畫面上還開著什麼。</summary>
    private enum RoundEnd
    {
        Completed = 0,
        UserStopped,
        Failed,
    }

    // ── 整輪狀態（只在 framework tick 與模組停用時改寫） ─────────────────────

    private bool roundActive;

    /// <summary>整輪狀態機；<c>null</c>＝沒在跑。</summary>
    private RetainerRoundFlow? roundFlow;

    private long roundStartTick;
    private bool roundMarketLockHeld;
    private int roundConfirmedQuantity;

    /// <summary>整輪已確認取回的格數，給「可上市場」的共用上限扣。</summary>
    private int roundConfirmedSlots;

    /// <summary>「可上市場」整輪共用的上限；<c>null</c>＝這一輪開始時不是這個範圍。</summary>
    private int? roundSlotCap;

    private string roundCapSource = string.Empty;
    private readonly List<string> roundResults = [];

    // ── 繪製路徑 ↔ framework tick ────────────────────────────────────────────
    // 兩邊同一條執行緒、不會同時跑。兩邊都要碰的東西仍然「整份換掉一個參考」，不共用可變集合：
    // 繪製端拿到的是一份不會在走訪中被改的快照。

    private bool roundStartRequested;

    /// <summary>繪製端按下開始時交過來的僱員名單；framework 端只讀。</summary>
    private string[]? roundRequestedQueue;

    /// <summary>可勾選的僱員名（framework 端整份換掉，繪製端只讀參考）。</summary>
    private string[] roundCandidatesView = [];

    private string roundCandidatesProblem = string.Empty;
    private bool roundCandidatesRequested;

    /// <summary>AutoRetainer 說有寄存計畫的僱員；<c>null</c>＝問不到（不是「一位都沒有」）。</summary>
    private HashSet<string>? roundEntrustPlanned;

    /// <summary>逐位結果的現成字串，給 tooltip 讀。<b>不要</b>讓繪製端去走訪 <see cref="roundResults"/>。</summary>
    private string roundResultsText = string.Empty;

    private string roundSummary = string.Empty;

    /// <summary>繪製端自己的勾選狀態（只有繪製路徑碰）。⚠️ 刻意不存檔：整輪是一次性的手動動作。</summary>
    private readonly HashSet<string> roundExcluded = [];

    /// <summary>整輪取回正在跑嗎。全艦隊急停要點名停它，所以這一格是公開的。</summary>
    public bool IsRoundRunning => roundActive;

    /// <summary>整輪現在走到哪（給急停的回報與停止訊息用）。</summary>
    public string RoundProgressText =>
        roundFlow is { } f
            ? $"第 {Math.Min(f.Index + 1, f.Count)}/{f.Count} 位・{DescribeCurrentRetainer()}・{f.DescribePhase()}"
            : "（沒有在跑）";

    /// <summary>全艦隊急停用：要求整輪停下來。</summary>
    /// <remarks>
    /// 🔴 <b>刻意只設旗標</b>，真正的收尾（含解開 Marketbuddy 停止鎖）留給下一個 framework tick，
    /// 與面板上的停止鈕走同一條路。急停可能從指令、熱鍵或按鈕進來，都在主執行緒，與執行緒無關。
    /// ⚠️ 共用閘門 <see cref="AutomationGate"/> 擋不住這一條：急停冷卻秒數可以設成 0。
    /// </remarks>
    public void RequestRoundStop()
    {
        if (roundActive) stopRequested = true;
    }

    /// <inheritdoc/>
    /// <remarks>整輪跑起來之後設定面板通常是收著的，所以進度要在模組列上看得見。</remarks>
    public override ModuleNotice? RowNotice =>
        roundActive && roundFlow is { } f
            ? new ModuleNotice(
                ModuleNoticeLevel.Warning,
                roundNoticeText.Get((Math.Min(f.Index + 1, f.Count), f.Count), static k => $"整輪取回中 {k.Item1}/{k.Item2}"),
                roundNoticeTooltip.Get((f.FlowMode, f.CurrentName, f.CurrentPhase, roundMarketLockHeld, roundResultsText),
                    this, static self => self.BuildRoundTooltip()))
            : null;

    private readonly TextCache<(int, int)> roundNoticeText = new();

    /// <summary>鍵＝<see cref="BuildRoundTooltip"/> 讀到的全部輸入。</summary>
    private readonly TextCache<(RetainerRoundFlow.Mode, string, RetainerRoundFlow.Phase, bool, string)> roundNoticeTooltip = new();

    // ── 整輪：開始 ───────────────────────────────────────────────────────────

    private void StartRound()
    {
        try
        {
            roundResults.Clear();
            roundResultsText = string.Empty;
            roundConfirmedQuantity = 0;
            roundConfirmedSlots = 0;
            roundSlotCap = null;
            roundCapSource = string.Empty;
            roundFlow = null;
            roundMarketLockHeld = false;
            roundSummary = string.Empty;

            var requested = roundRequestedQueue ?? [];
            roundRequestedQueue = null;
            if (requested.Length == 0)
            {
                roundSummary = "沒有勾選任何僱員。";
                return;
            }

            if (Svc.Objects.LocalPlayer == null)
            {
                roundSummary = "目前不在遊戲中。";
                return;
            }

            if (AutomationGate.TryGetEmergencyStopReason(out var stopReason))
            {
                roundSummary = stopReason;
                return;
            }

            if (!AutoRetainerIpc.SupportsItemRetrieve(out _, out var unsupported))
            {
                roundSummary = unsupported;
                return;
            }

            var bellSession = AutoRetainerIpc.SupportsBellRound(out var noBellRound);
            if (!bellSession && !AutoRetainerIpc.SupportsRetainerFlowControl(out var noFlow))
            {
                roundSummary = noFlow;
                return;
            }

            // 🔴 兩支 IsBusy 端點語意不同，兩支都要問（見 AutoRetainerIpc 那邊的說明）。
            if (AutoRetainerIpc.TryGetIsBusy(out var busy) && busy)
            {
                roundSummary = "AutoRetainer 正在跑自己的作業，等它結束再按一次。";
                return;
            }

            if (AutoRetainerIpc.TryGetSchedulerRunning(out var scheduled) && scheduled)
            {
                roundSummary =
                    "AutoRetainer 的排程或多角色模式開著。整輪取回會跟它搶同一個傳喚鈴，"
                    + "請先把它關掉再按一次。";
                return;
            }

            // 上限在開跑時算一次、整輪共用；放在掛市場鎖之前，拒絕時不必收鎖。
            if (UsesMarketable)
            {
                var cap = ResolveMarketCap(out roundCapSource);
                if (cap <= 0)
                {
                    roundSummary = $"上限是 0 格（{roundCapSource}），沒有要取的。";
                    Svc.Log.Information($"[{InternalName}] 不開始整輪取回：{roundSummary}");
                    return;
                }

                roundSlotCap = cap;
            }

            if (!TryTakeMarketLock(out var lockProblem))
            {
                roundSummary = lockProblem;
                return;
            }

            if (!bellSession)
            {
                // 退回要提示：對象、退回成什麼、原因。
                var text =
                    $"{noBellRound}，這次退回舊流程：每位僱員都離開傳喚鈴再重開（比較慢，AutoRetainer 也可能在中途順手處理探險）。" +
                    "更新 AutoRetainer 後就會整輪只開一次傳喚鈴。";
                Svc.Log.Information($"[{InternalName}] {text}");
                Svc.Chat.Print($"[TC Toolbox] 僱員整輪取回：{text}");
            }

            roundStartTick = Environment.TickCount64;
            roundFlow = new RetainerRoundFlow(
                bellSession ? RetainerRoundFlow.Mode.BellSession : RetainerRoundFlow.Mode.Legacy,
                ResolveRetainerIds(requested),
                roundStartTick);
            roundActive = true;

            Svc.Log.Information(
                $"[{InternalName}] 開始整輪取回：{requested.Length} 位僱員（{string.Join("、", requested)}），" +
                $"{(bellSession ? "只開一次傳喚鈴" : "舊流程：每位都開關傳喚鈴")}，" +
                $"範圍＝{DescribeScope()}，" +
                (roundSlotCap is { } startCap ? $"上限 {startCap} 格（{roundCapSource}），" : string.Empty) +
                $"市場停止鎖{(roundMarketLockHeld ? "已掛上" : "沒掛上（Marketbuddy 不在）")}。");
        }
        catch (Exception ex)
        {
            Svc.Log.Error(ex, $"[{InternalName}] 準備整輪取回時擲出例外。");
            ReleaseMarketLock();
            roundActive = false;
            roundFlow = null;
            roundSummary = "準備整輪取回時發生錯誤，詳見記錄。";
        }
    }

    /// <summary>名字 → 遊戲的僱員編號，用來核對開到的是不是這一位；查不到給 0（＝不核對）。</summary>
    private static (string Name, ulong Id)[] ResolveRetainerIds(string[] names)
    {
        var result = new (string Name, ulong Id)[names.Length];
        var byName = new Dictionary<string, ulong>();
        try
        {
            var manager = RetainerManager.Instance();
            if (manager != null && manager->IsReady)
            {
                var retainers = manager->Retainers;
                for (var i = 0; i < retainers.Length; i++)
                {
                    var retainer = retainers[i];
                    if (retainer.RetainerId == 0) continue;
                    var name = ReadRetainerName(ref retainer);
                    if (name.Length > 0) byName.TryAdd(name, retainer.RetainerId);
                }
            }
        }
        catch (InvalidOperationException)
        {
            // 找不到僱員資料的位置：一律不核對，行為與加核對之前相同。
        }

        for (var i = 0; i < names.Length; i++)
            result[i] = (names[i], byName.GetValueOrDefault(names[i]));
        return result;
    }

    /// <summary>
    /// 請 Marketbuddy 在這一輪期間停手。
    /// </summary>
    /// <remarks>
    /// 🔴 別人掛著的鎖<b>絕不</b>動它——那是別的外掛正在做事的憑證。
    /// 📌 但<b>自己</b>留下的殘鎖（上一輪沒能解開）要認得出來並接手，否則使用者會被永久擋住。
    /// </remarks>
    private bool TryTakeMarketLock(out string problem)
    {
        problem = string.Empty;
        roundMarketLockHeld = false;

        // 問不到＝Marketbuddy 不在，沒有市場動作要擋，直接放行。
        if (!MarketbuddyIpc.TryIsLocked(null, out var anyLock)) return true;

        if (anyLock && !(MarketbuddyIpc.TryIsLocked(MarketbuddyIpc.LockName, out var mine) && mine))
        {
            problem = "Marketbuddy 現在被別的東西鎖著（有插件正在動市場），等它結束再按一次。";
            return false;
        }

        roundMarketLockHeld = MarketbuddyIpc.TryLock();
        return true;
    }

    private void ReleaseMarketLock()
    {
        if (!roundMarketLockHeld) return;

        roundMarketLockHeld = false;
        MarketbuddyIpc.TryUnlock();
    }

    // ── 整輪：每幀推進一步 ───────────────────────────────────────────────────

    private void RoundStep()
    {
        var now = Environment.TickCount64;
        var flow = roundFlow;
        if (flow == null)
        {
            FinishRound("已停止：整輪狀態遺失", kind: RoundEnd.Failed);
            return;
        }

        if (AutomationGate.TryGetEmergencyStopReason(out var stopReason))
        {
            FinishRound(WithWhere($"已停止：{stopReason}"), kind: RoundEnd.Failed);
            return;
        }

        if (Svc.Objects.LocalPlayer == null)
        {
            FinishRound(WithWhere("已停止：目前不在遊戲中"), kind: RoundEnd.Failed);
            return;
        }

        if (now - roundStartTick > MaxRoundMs)
        {
            FinishRound(WithWhere("達到整輪時間上限，已停止"), kind: RoundEnd.Failed);
            return;
        }

        if (!AutoRetainerIpc.TryGetIsBusy(out var busy))
        {
            FinishRound(WithWhere("已停止：AutoRetainer 不再回應"), kind: RoundEnd.Failed);
            return;
        }

        var phase = flow.CurrentPhase;
        var schedulerOn = phase == RetainerRoundFlow.Phase.Opening &&
                          flow.FlowMode == RetainerRoundFlow.Mode.BellSession &&
                          AutoRetainerIpc.TryGetSchedulerRunning(out var s) && s;

        var observation = new RetainerRoundFlow.Observation(
            Now: now,
            ArBusy: busy,
            InventoryOpen: IsRetainerInventoryOpen(),
            OpenRetainerId: phase == RetainerRoundFlow.Phase.WaitingOpen ? ReadOpenRetainerId() : 0,
            BellOccupied: Svc.Condition[ConditionFlag.OccupiedSummoningBell],
            RunActive: running,
            SchedulerOn: schedulerOn,
            CapReached: (UsesMarketable && roundSlotCap is { } cap && roundConfirmedSlots >= cap) ||
                        (UsesQuota && !QuotaHasRemaining()));

        Execute(flow, flow.Next(observation), now);
    }

    private void Execute(RetainerRoundFlow flow, RetainerRoundFlow.Decision decision, long now)
    {
        switch (decision.Command)
        {
            case RetainerRoundFlow.Command.EnqueueOpen:
                ExecuteOpen(flow, now);
                break;

            case RetainerRoundFlow.Command.StartRun:
                if (decision.Text.Length > 0) Svc.Log.Information($"[{InternalName}] 整輪取回：{decision.Text}（{RoundProgressText}）");
                // 重用同一支單僱員引擎（含製作清單缺料那個範圍），這裡沒有第二份取回邏輯。
                StartRun();
                // 沒開跑（多半是「這位身上沒有符合範圍的東西」）是正常結果：先記這一位，狀態機再換下一位。
                if (!running) RecordRoundResult(lastSummary.Length > 0 ? lastSummary : "沒有可取回的東西");
                Execute(flow, flow.OnRunStarted(running, now), now);
                break;

            case RetainerRoundFlow.Command.EnqueueClose:
                ExecuteClose(flow, now);
                break;

            case RetainerRoundFlow.Command.Finish:
                FinishRound(decision.Text, kind: decision.Failed ? RoundEnd.Failed : RoundEnd.Completed);
                break;
        }
    }

    private void ExecuteOpen(RetainerRoundFlow flow, long now)
    {
        var name = flow.CurrentName;
        if (flow.FlowMode == RetainerRoundFlow.Mode.Legacy)
        {
            if (!AutoRetainerIpc.TryEnqueueOpenRetainerItemStorage(name, out var accepted))
            {
                FinishRound(WithWhere("已停止：AutoRetainer 不再回應「開啟僱員道具欄」的端點"), kind: RoundEnd.Failed);
                return;
            }

            Execute(flow, flow.OnLegacyOpenResult(accepted, now), now);
            return;
        }

        if (!AutoRetainerIpc.TryEnqueueOpenAtBell(name, out var code))
        {
            FinishRound(WithWhere("已停止：AutoRetainer 不再回應「在傳喚鈴前開啟僱員道具欄」的端點"), kind: RoundEnd.Failed);
            return;
        }

        var skippedBefore = flow.Skipped.Count;
        var decision = flow.OnOpenResult(code, now);
        if (flow.Skipped.Count > skippedBefore) RecordRoundResult(name, flow.Skipped[^1].Why);
        Execute(flow, decision, now);
    }

    private void ExecuteClose(RetainerRoundFlow flow, long now)
    {
        if (flow.FlowMode == RetainerRoundFlow.Mode.Legacy)
        {
            Execute(flow, flow.OnCloseResult(AutoRetainerIpc.TryEnqueueCloseRetainer() ? 1 : -1, now), now);
            return;
        }

        if (!AutoRetainerIpc.TryEnqueueCloseBell(out var code))
        {
            FinishRound(WithWhere("已停止：AutoRetainer 不再回應「關閉傳喚鈴」的端點"), kind: RoundEnd.Failed);
            return;
        }

        Execute(flow, flow.OnCloseResult(code, now), now);
    }

    /// <summary>目前開著的僱員編號；讀不到回 0。只在 framework tick 上叫，同一幀抄完純量。</summary>
    internal static ulong ReadOpenRetainerId()
    {
        try
        {
            var manager = RetainerManager.Instance();
            return manager == null ? 0 : manager->LastSelectedRetainerId;
        }
        catch (InvalidOperationException)
        {
            return 0;
        }
    }

    /// <summary>停止訊息補上「停在哪一位、哪一步」。</summary>
    private string WithWhere(string reason) =>
        roundFlow == null ? reason : $"{reason}（停在{RoundProgressText}）";

    /// <summary>畫面上還開著什麼（停在半路時講給使用者聽）；什麼都沒開回空字串。</summary>
    private static string DescribeOpenUi()
    {
        if (IsRetainerInventoryOpen()) return "僱員道具欄還開著";
        if (UiHelper.IsAddonReady("RetainerList")) return "僱員清單還開著";
        if (Svc.Condition[ConditionFlag.OccupiedSummoningBell]) return "還站在傳喚鈴前（僱員選單還開著）";
        return string.Empty;
    }

    /// <summary>整輪收尾。<b>唯一</b>會解開市場停止鎖的地方，所有結束路徑都必須走它。</summary>
    /// <param name="notify">要不要在聊天欄報一句。模組停用（含插件卸載）的路徑傳 <c>false</c>。</param>
    /// <param name="kind">失敗一律在聊天欄說（不看「結束時在聊天欄報告」）；停在半路時另外講畫面上還開著什麼。</param>
    private void FinishRound(string reason, bool notify = true, RoundEnd kind = RoundEnd.Completed)
    {
        // 這一位還在跑就先把它收掉（結果會被記進帳本，因為 roundActive 還是 true）。
        if (running) FinishRun("整輪取回已停止");

        ReleaseMarketLock();

        var flow = roundFlow;
        var elapsed = roundStartTick == 0 ? 0 : Environment.TickCount64 - roundStartTick;
        var done = flow == null ? 0 : Math.Min(flow.Index, flow.Count);
        var total = flow?.Count ?? 0;

        var leftOpen = string.Empty;
        if (kind != RoundEnd.Completed)
        {
            var open = DescribeOpenUi();
            var arBusy = AutoRetainerIpc.TryGetIsBusy(out var busy) && busy;
            if (open.Length > 0)
                leftOpen = $"畫面上{open}，可以自己按 Esc 關掉，或再按一次「開始整輪取回」。";
            if (arBusy)
                leftOpen += "AutoRetainer 手上那一步會自己做完或逾時結束。";
        }

        roundSummary =
            $"{reason}（{done}/{total} 位僱員）：整輪已確認取回 {roundConfirmedQuantity} 件，" +
            (roundSlotCap is { } cap ? $"可上市場上限 {cap} 格（{roundCapSource}）已取 {roundConfirmedSlots} 格，" : string.Empty) +
            $"耗時 {elapsed / 1000.0:0.0} 秒。" + leftOpen;

        Svc.Log.Information(
            $"[{InternalName}] 整輪取回結束：{roundSummary}" +
            (roundResults.Count > 0 ? $"\n逐位結果：\n{string.Join("\n", roundResults)}" : string.Empty));

        if (notify && (kind == RoundEnd.Failed || Config.NotifyOnFinish))
            Svc.Chat.Print($"[TC Toolbox] 僱員整輪取回：{roundSummary}");

        roundActive = false;
        roundFlow = null;
        roundStartRequested = false;
        roundSlotCap = null;
    }

    private void RecordRoundResult(string summary) => RecordRoundResult(DescribeCurrentRetainer(), summary);

    private void RecordRoundResult(string retainer, string summary)
    {
        roundResults.Add($"{retainer}：{summary}");
        roundResultsText = string.Join("\n", roundResults);
    }

    // ── 整輪：僱員清單 ───────────────────────────────────────────────────────

    /// <summary>
    /// 重讀「這個角色有哪幾位僱員」。
    /// </summary>
    /// <remarks>
    /// 🔴 真值取自遊戲自己的 <c>RetainerManager</c>，不是 AutoRetainer——它沒有「哪幾位身上有東西」
    /// 的端點，而我們需要的是<b>能傳給它的名字</b>。
    /// ⚠️ 名字只在這裡當字串抄走，不留任何原生指標。
    /// </remarks>
    private void RefreshRoundCandidates()
    {
        roundCandidatesProblem = string.Empty;

        if (Svc.Objects.LocalPlayer == null)
        {
            roundCandidatesView = [];
            roundCandidatesProblem = "目前不在遊戲中。";
            return;
        }

        var manager = RetainerManager.Instance();
        if (manager == null || !manager->IsReady)
        {
            roundCandidatesView = [];
            roundCandidatesProblem = "僱員資料還沒就緒——先開一次傳喚鈴，遊戲才會把清單載進來。";
            return;
        }

        var ordered = new List<(int Order, string Name)>();
        var retainers = manager->Retainers;
        for (var i = 0; i < retainers.Length; i++)
        {
            var retainer = retainers[i];
            if (retainer.RetainerId == 0) continue;

            var name = ReadRetainerName(ref retainer);
            if (name.Length == 0) continue;

            ordered.Add((manager->DisplayOrder.IndexOf((byte)i), name));
        }

        ordered.Sort((a, b) => a.Order.CompareTo(b.Order));

        var view = new string[ordered.Count];
        for (var i = 0; i < ordered.Count; i++) view[i] = ordered[i].Name;
        roundCandidatesView = view;

        if (view.Length == 0) roundCandidatesProblem = "這個角色目前沒有僱員。";

        // 只是畫面上的註記：問不到不影響整輪能不能跑。
        var planned = AutoRetainerIpc.GetRetainersWithEntrustPlan();
        roundEntrustPlanned = planned == null ? null : [.. planned];
    }

    /// <summary>讀僱員名。</summary>
    /// <remarks>
    /// ⚠️ 刻意不用產生器給的 <c>NameString</c>：那支是
    /// <c>MemoryMarshal.CreateReadOnlySpanFromNullTerminated</c>，欄位<b>剛好塞滿沒有結尾 0</b>
    /// 時會一路往後掃。這裡做<b>有界</b>讀取，找不到 0 就整段當名字用。
    /// </remarks>
    internal static string ReadRetainerName(ref RetainerManager.Retainer retainer)
    {
        var span = retainer.Name;
        var length = span.IndexOf((byte)0);
        if (length < 0) length = span.Length;
        return length == 0 ? string.Empty : Encoding.UTF8.GetString(span[..length]);
    }

    private string DescribeCurrentRetainer() =>
        roundFlow is { CurrentName.Length: > 0 } f ? f.CurrentName : "（未知僱員）";

    private string DescribeRoundPhase() => roundFlow?.DescribePhase() ?? "？";

    /// <summary>整輪的 tooltip 內容。⚠️ 在繪製路徑上被叫，只讀不可變的參考與純量。</summary>
    private string BuildRoundTooltip() =>
        (roundFlow?.FlowMode == RetainerRoundFlow.Mode.Legacy
            ? "整輪取回（舊流程）：請 AutoRetainer 每一位都開鈴、開道具欄、取回、關鈴。\n"
            : "整輪取回：只開一次傳喚鈴，請 AutoRetainer 依序從僱員清單選每一位、開道具欄，每一位都跑一次上面設定的取回範圍。\n")
        + $"目前：{DescribeCurrentRetainer()}・{DescribeRoundPhase()}\n"
        + (roundMarketLockHeld ? "已請 Marketbuddy 在這一輪期間停手（結束時自動解除）。\n" : string.Empty)
        + (roundResultsText.Length > 0 ? $"已完成：\n{roundResultsText}" : "還沒有完成的僱員。");

    // ── 整輪：UI ─────────────────────────────────────────────────────────────

    private void DrawRoundControls()
    {
        ImGui.TextUnformatted("整輪取回（依序走完每一位僱員）");

        if (roundActive)
        {
            DrawRoundProgress();
            return;
        }

        if (Throttle.Pass("RetainerBatchRetrieve-RoundCandidates", 3_000))
            roundCandidatesRequested = true;

        var candidates = roundCandidatesView;
        if (candidates.Length == 0)
        {
            ImGui.TextDisabled(
                roundCandidatesProblem.Length > 0 ? roundCandidatesProblem : "還沒讀到僱員清單。");
            return;
        }

        var planned = roundEntrustPlanned;
        var selected = new List<string>(candidates.Length);

        for (var i = 0; i < candidates.Length; i++)
        {
            var name = candidates[i];
            var include = !roundExcluded.Contains(name);

            if (ImGui.Checkbox($"{name}##retainerBatchRetrieveRound{i}", ref include))
            {
                if (include) roundExcluded.Remove(name);
                else roundExcluded.Add(name);
            }

            if (include) selected.Add(name);

            if (planned != null && planned.Contains(name))
            {
                ImGui.SameLine();
                ImGui.TextDisabled("（AutoRetainer 有寄存計畫）");
            }
        }

        ImGui.TextDisabled("勾選只記這一次，不會存檔。");
        if (ImGui.IsItemHovered())
        {
            TcUi.Tooltip(
                "清單來自遊戲自己的僱員資料，順序就是傳喚鈴上的順序。\n" +
                "「有寄存計畫」只是 AutoRetainer 的設定註記——它沒有「這位身上有沒有東西可取」\n" +
                "這種端點，那要開了道具欄才知道，所以不拿來當勾選依據。");
        }

        var blocked = selected.Count == 0;
        if (blocked) ImGui.BeginDisabled();

        var clicked = ImGui.Button("開始整輪取回##retainerBatchRetrieveRoundStart");

        if (blocked) ImGui.EndDisabled();

        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
        {
            TcUi.Tooltip(blocked
                ? "至少要勾一位僱員。"
                : "按一次跑一輪：請 AutoRetainer 開傳喚鈴（已經開著就直接用），依序從僱員清單選每一位、開道具欄，\n" +
                  "每一位都跑一次上面那個取回範圍，回到僱員清單換下一位，整輪結束才離開傳喚鈴。\n" +
                  "哪一步卡住超過上限就停下來，在聊天欄說停在哪一位、哪一步。\n" +
                  "整輪期間會請 Marketbuddy 停手（結束自動解除），過程中隨時可以停。\n" +
                  "⚠ AutoRetainer 正在跑自己的排程（或多角色模式開著）時會拒絕開始；\n" +
                  "跑到一半它自己動起來的話，這一輪會直接放棄而不是跟它搶。");
        }

        if (clicked && !blocked)
        {
            // 🔴 名單在這裡就交出去（整份換一個參考），framework 端不要去走訪繪製端的集合。
            roundRequestedQueue = [.. selected];
            roundStartRequested = true;
        }

        if (roundSummary.Length > 0)
            ImGui.TextDisabled($"上次整輪結果：{roundSummary}");
    }

    private void DrawRoundProgress()
    {
        if (ImGui.Button("停止整輪##retainerBatchRetrieveRoundStop"))
            stopRequested = true;

        ImGui.SameLine();
        ImGui.TextColored(
            new Vector4(1f, 0.85f, 0.35f, 1f),
            (roundFlow is { } f ? $"整輪進行中 {Math.Min(f.Index + 1, f.Count)}/{f.Count} 位" : "整輪進行中") +
            $"（{DescribeCurrentRetainer()}・{DescribeRoundPhase()}，已確認取回 {roundConfirmedQuantity} 件）");

        if (ImGui.IsItemHovered())
            TcUi.Tooltip(BuildRoundTooltip());
    }
}
