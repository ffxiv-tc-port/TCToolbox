using System;
using System.Collections.Generic;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Ipc.Exceptions;
using Dalamud.Plugin.Services;
using Lumina.Excel.Sheets;
using TCToolbox.Core;
using TcUiKit;

namespace TCToolbox.Modules;

/// <summary>
/// 沒有選中目標時自動選最近的敵人；可選「迷失者／迷失少女優先」（即使已選中其他目標也搶過去）。
/// 機制：純 ObjectTable 枚舉 + ITargetManager 設定目標，零 hook、不寫記憶體；敵我問遊戲的 <c>ActionManager.ClassifyTarget</c>。
/// 名稱一律走 Lumina BNpcName 表（比對 NameId row 而非硬編中文字串）。
/// DR 原版閉源，依其設定檔形狀（MarkerTrack / PrioritizeForlorn）與描述自寫。
/// </summary>
public sealed class AutoRetarget : TcModule
{
    public override string InternalName => "AutoRetarget";
    public override string DisplayName => "自動選中目標";

    public override string Description
    {
        get
        {
            // 主視窗展開這一列時每幀都讀：稀有敵名稱沒換就沿用上次組好的字串。
            var name = ForlornDisplayName;
            if (!ReferenceEquals(name, descriptionForlornName))
            {
                description =
                    $"目前沒有選中目標時，自動選中範圍內最近的敵人。另可開啟「{name}優先」——" +
                    "這兩種 FATE 稀有敵出現時即使已選中其他目標也會自動切過去。" +
                    "AutoDuty 跑冒險者小隊小怪路段時（AutoDuty 要先下號令讓坦克接手），沒有目標也不自動選，交給 AutoDuty。" +
                    "Bossmod Reborn 標成「打了可能滅團」的敵人不會被選中。";
                descriptionForlornName = name;
            }

            return description!;
        }
    }

    private string? description;
    private string? descriptionForlornName;

    public override ModuleCategory Category => ModuleCategory.Combat;

    public override bool HasConfigUI => true;

    /// <summary>迷失少女 / 迷失者 的 BNpcName row。</summary>
    private const uint ForlornMaidenNameId = 6737;
    private const uint ForlornNameId = 6738;

    private static string forlornDisplayName = "迷失者";

    private static string ForlornDisplayName => forlornDisplayName;

    private AutoRetargetConfig Config => Plugin.Instance.Config.Retarget;

    private readonly TargetYieldGate yieldGate = new();
    private readonly BusySettleGate settleGate = new();

    /// <summary>遊戲的敵我判斷函式解得到嗎；解不到就判不出友方 NPC，PvP 以外不自動選（迷失者照常）。</summary>
    private static bool CanClassify => GameEnemyCheck.Available;

    public override ModuleNotice? RowNotice
        => CanClassify
            ? null
            : new ModuleNotice(ModuleNoticeLevel.Unknown, "? 判不出敵我，暫停自動選",
                "這個遊戲版本找不到判斷敵我的函式。為了不選到友方 NPC，PvP 以外暫時不自動選中目標。");

    /// <summary>建立 subscriber 是零成本的純本地物件；端點不在時 InvokeFunc 擲 IpcError。</summary>
    private static readonly Lazy<ICallGateSubscriber<bool>> AutoDutyOwnedGate =
        new(() => Svc.PluginInterface.GetIpcSubscriber<bool>("AutoDuty.SquadronTargetingOwned"));

    /// <summary>最近一次查詢失敗的例外型別名；成功就清掉。只給第一次失敗的 log 用。</summary>
    private static string? lastQueryError;

    /// <returns>null＝拿不到（AutoDuty 沒載入、舊版沒有這支端點、或任何其他例外）。</returns>
    /// <remarks>刻意攔所有例外：這是每幀的 Framework.Update 處理器，穿出去會讓本插件後面的處理器整幀被跳過、而且每拍重演。</remarks>
    private static bool? QueryAutoDutyOwned()
    {
        try
        {
            var owned = AutoDutyOwnedGate.Value.InvokeFunc();
            lastQueryError = null;
            return owned;
        }
        catch (Exception ex)
        {
            lastQueryError = ex.GetType().Name;
            return null;
        }
    }

    private readonly BmrForbiddenTargetGate forbiddenGate = new();

    private readonly RetargetStallTracker stallTracker = new();
    private readonly LogTally stallTally = new(3_600_000);

    // 只記錄、不影響選擇：副本裡自動選中「還沒進戰鬥」的敵人時記一行，每個目標每次進區最多一次，另每小時彙總。
    private readonly HashSet<uint> idleTargetsLogged = [];
    private uint idleLogTerritory;
    private readonly LogTally dutyPickTally = new(3_600_000);
    private const int MaxIdleTargetsRemembered = 256;

    // 只記錄、不影響選擇：PvP 區域裡每次自動選中都記一行（每次進區最多 MaxPvpPickLines 行），用來確認前線選中截擊系統是不是本模組做的。
    private const int MaxPvpPickLines = 30;
    private uint pvpLogTerritory;
    private int pvpPickLines;

    // 提供端 BossmodReborn IPCProvider：Register("Hints.ForbiddenTargets", ulong[]) 與 ("Hints.ForbiddenTargetPriorities", int[])，前綴 "BossMod."。
    private static readonly Lazy<ICallGateSubscriber<ulong[]>> BmrForbiddenIds =
        new(() => Svc.PluginInterface.GetIpcSubscriber<ulong[]>("BossMod.Hints.ForbiddenTargets"));

    private static readonly Lazy<ICallGateSubscriber<int[]>> BmrForbiddenPriorities =
        new(() => Svc.PluginInterface.GetIpcSubscriber<int[]>("BossMod.Hints.ForbiddenTargetPriorities"));

    /// <remarks>刻意攔所有例外：理由同 <see cref="QueryAutoDutyOwned"/>。兩支在同一拍、同一個處理器裡連讀，BMR 不會在中間重算。</remarks>
    private static BmrForbiddenTargetGate.Fetch FetchBmrForbidden()
    {
        try
        {
            var ids = BmrForbiddenIds.Value.InvokeFunc();
            if (ids is { Length: 0 })
                return new(BmrForbiddenTargetGate.FetchKind.Ok, ids, []);
            var priorities = BmrForbiddenPriorities.Value.InvokeFunc();
            return new(BmrForbiddenTargetGate.FetchKind.Ok, ids, priorities);
        }
        catch (IpcNotReadyError)
        {
            return new(BmrForbiddenTargetGate.FetchKind.NotReady, null, null);
        }
        catch (IpcTypeMismatchError ex)
        {
            return new(BmrForbiddenTargetGate.FetchKind.TypeMismatch, null, null, ex.GetType().Name);
        }
        catch (Exception ex)
        {
            return new(BmrForbiddenTargetGate.FetchKind.Error, null, null, ex.GetType().Name);
        }
    }

    private BmrForbiddenTargetGate.Snapshot ReadForbidden()
    {
        return Config.SkipBmrForbidden ? ReadForbiddenNow() : default;
    }

    private BmrForbiddenTargetGate.Snapshot ReadForbiddenNow()
    {
        var snapshot = forbiddenGate.Read(Environment.TickCount64, FetchBmrForbidden, out var log);
        if (log != null) Svc.Log.Information($"[AutoRetarget] {log}");
        return snapshot;
    }

    protected override void OnEnable()
    {
        // 遊戲字串走 Lumina sheet（台服自帶繁中）
        var sheet = Svc.Data.GetExcelSheet<BNpcName>();
        var maiden = sheet.GetRowOrDefault(ForlornMaidenNameId)?.Singular.ExtractText();
        var forlorn = sheet.GetRowOrDefault(ForlornNameId)?.Singular.ExtractText();
        if (!string.IsNullOrEmpty(forlorn) && !string.IsNullOrEmpty(maiden))
            forlornDisplayName = $"{forlorn}／{maiden}";

        settleGate.Reset();
        stallTracker.Reset();
        if (!CanClassify)
            Svc.Log.Information("[AutoRetarget] 找不到遊戲的敵我判斷函式（ActionManager.ClassifyTarget）：PvP 以外不自動選中目標");

        Svc.Framework.Update += OnUpdate;
    }

    protected override void OnDisable()
    {
        Svc.Framework.Update -= OnUpdate;
    }

    /// <summary>讀圖、過場或任務事件中。</summary>
    private static bool IsBusy() =>
        Svc.Condition[ConditionFlag.BetweenAreas] ||
        Svc.Condition[ConditionFlag.BetweenAreas51] ||
        Svc.Condition[ConditionFlag.OccupiedInCutSceneEvent] ||
        Svc.Condition[ConditionFlag.WatchingCutscene] ||
        Svc.Condition[ConditionFlag.OccupiedInQuestEvent] ||
        Svc.Condition[ConditionFlag.Occupied33];

    private void OnUpdate(IFramework framework)
    {
        // 一定要在輪詢節流之前：每幀看一次旗標才不會漏掉短暫亮起的那幾幀。
        var settled = settleGate.Observe(IsBusy(), Environment.TickCount64);
        if (!Throttle.Pass("AutoRetarget-Poll", Math.Max(100, Config.PollIntervalMs))) return;

        var now = Environment.TickCount64;
        if (dutyPickTally.TryFlush(now, out var tallyLine))
            Svc.Log.Information($"[AutoRetarget] 副本中自動選中目標（每小時彙總，只記錄）：{tallyLine}");
        if (stallTally.TryFlush(now, out var stallLine))
            Svc.Log.Information($"[AutoRetarget] 戰鬥中沒有目標滿 1 秒、未逐筆記錄的空窗（每小時彙總，只記錄）：{stallLine}");

        var forbidden = default(BmrForbiddenTargetGate.Snapshot);
        var forbiddenRead = false;
        var gate = Tick(settled, ref forbidden, ref forbiddenRead);
        ObserveStall(now, gate, forbidden, forbiddenRead);
    }

    /// <returns>這一拍停在哪裡；每個 return 各對應一個 <see cref="RetargetGate"/>，新增早退要一起加。</returns>
    private RetargetGate Tick(bool settled, ref BmrForbiddenTargetGate.Snapshot forbidden, ref bool forbiddenRead)
    {
        var localPlayer = Svc.Objects.LocalPlayer;
        if (localPlayer == null) return RetargetGate.NoPlayer;
        if (localPlayer.IsDead) return RetargetGate.SelfDead;

        // 迷失者分支也在這一關之後：任何選目標都要等忙碌旗標熄滅滿 1 秒。
        if (!settled) return RetargetGate.NotSettled;

        var inCombat = Svc.Condition[ConditionFlag.InCombat];
        yieldGate.NoteCombat(inCombat);
        forbiddenGate.NoteCombat(inCombat);
        if (Config.OnlyInCombat && !inCombat) return RetargetGate.OnlyInCombat;

        var current = Svc.Targets.Target;

        // 迷失者優先：即使已經有目標也搶過去
        if (Config.PrioritizeForlorn)
        {
            var forlorn = FindNearest(localPlayer.Position, onlyForlorn: true, ref forbidden, ref forbiddenRead);
            if (forlorn != null)
            {
                if (current == null || current.GameObjectId != forlorn.GameObjectId)
                {
                    Svc.Targets.Target = forlorn;
                    NoteDutyPick(forlorn, localPlayer.Position, inCombat);
                    NotePvpPick(forlorn, localPlayer.Position, current == null ? "原本沒有目標" : "迷失者優先搶過去");
                    return RetargetGate.ForlornPicked;
                }

                return RetargetGate.ForlornHeld;
            }
        }

        if (current != null && current.IsTargetable)
            return TrySwapOffForbidden(current, localPlayer.Position, inCombat, ref forbidden, ref forbiddenRead)
                ? RetargetGate.ForbiddenSwapped
                : RetargetGate.TargetHeld;

        // 冒險者小隊小怪路段 AutoDuty 要先下號令讓坦克接手再選目標；搶先選＝玩家先出手被圍。
        if (yieldGate.ShouldYield(Environment.TickCount64, QueryAutoDutyOwned, out var yieldLog))
        {
            if (yieldLog != null) Svc.Log.Information($"[AutoRetarget] {yieldLog}");
            return RetargetGate.AutoDutyYield;
        }
        if (yieldLog != null) Svc.Log.Information($"[AutoRetarget] {yieldLog}（{lastQueryError ?? "?"}）");

        var next = FindNearest(localPlayer.Position, onlyForlorn: false, ref forbidden, ref forbiddenRead);
        if (next == null) return RetargetGate.NoCandidate;

        Svc.Targets.Target = next;
        NoteDutyPick(next, localPlayer.Position, inCombat);
        NotePvpPick(next, localPlayer.Position, current == null ? "原本沒有目標" : "原本的目標不能選中");
        return RetargetGate.Picked;
    }

    private const long SwapLogIntervalMs = 10_000;
    private long lastSwapLogMs = ElapsedGate.Never;
    private int swapsSinceLog;

    /// <summary>
    /// 目前目標被 BMR 標成不要打（≤ -4）時改選範圍內最近的其他敵人。讀不到清單、AutoDuty 讓位中、
    /// 或沒有別的敵人可換＝維持原目標。<paramref name="current"/> 只在本幀用。
    /// </summary>
    private bool TrySwapOffForbidden(IGameObject current, Vector3 origin, bool inCombat,
        ref BmrForbiddenTargetGate.Snapshot forbidden, ref bool forbiddenRead)
    {
        if (!Config.SwapOffBmrForbidden || !inCombat || current is not IBattleNpc held) return false;

        forbidden = ReadForbiddenNow();
        forbiddenRead = true;
        if (!forbidden.IsForbidden(held.EntityId, out var priority)) return false;
        // 讓位時只看，不記「讓開」的 log：那行屬於沒有目標的路徑。
        if (yieldGate.ShouldYield(Environment.TickCount64, QueryAutoDutyOwned, out _)) return false;

        var next = FindNearest(origin, onlyForlorn: false, ref forbidden, ref forbiddenRead);
        var now = Environment.TickCount64;
        if (next != null)
        {
            Svc.Targets.Target = next;
            swapsSinceLog++;
        }

        if (!ElapsedGate.Due(now, lastSwapLogMs, SwapLogIntervalMs)) return next != null;
        lastSwapLogMs = now;
        var heldDesc = $"{held.Name.TextValue}（{held.EntityId:X8}，優先度 {priority}）";
        if (next == null)
        {
            Svc.Log.Information($"[AutoRetarget] 目前目標 {heldDesc} 被 Bossmod Reborn 標成不要打，但範圍內沒有別的敵人可換：維持原目標");
        }
        else
        {
            Svc.Log.Information(
                $"[AutoRetarget] 目前目標 {heldDesc} 被 Bossmod Reborn 標成不要打：改選 {next.Name.TextValue}" +
                $"（{Vector3.Distance(origin, next.Position):F1} 米；含這次距上一行共換了 {swapsSinceLog} 次）");
            swapsSinceLog = 0;
        }
        return next != null;
    }

    /// <summary>倒地或 0 HP 的戰鬥角色不算活的目標；<paramref name="target"/> 只在本幀用。</summary>
    private static bool IsLiveTarget(IGameObject? target) =>
        target != null && target.IsTargetable &&
        !(target is IBattleChara chara && (chara.IsDead || chara.CurrentHp == 0));

    /// <summary>診斷：戰鬥中沒有活的目標卻一直沒選中時記原因。只記錄，不改選擇；平常的拍不配置、不枚舉物件表。</summary>
    private void ObserveStall(long now, RetargetGate gate, BmrForbiddenTargetGate.Snapshot forbidden, bool forbiddenRead)
    {
        var noLiveTarget = false;
        if (gate is not (RetargetGate.NoPlayer or RetargetGate.SelfDead) && !RetargetStallTracker.IsPick(gate) &&
            Svc.Condition[ConditionFlag.InCombat])
        {
            var target = Svc.Targets.Target;
            noLiveTarget = !IsLiveTarget(target);
            if (noLiveTarget && gate == RetargetGate.TargetHeld) gate = RetargetGate.DeadTargetHeld;
        }

        var step = stallTracker.Observe(now, (uint)Svc.ClientState.TerritoryType, noLiveTarget, gate);
        switch (step)
        {
            case RetargetStallTracker.Step.WantStart:
                LogStallStart(now, gate, forbidden, forbiddenRead);
                break;
            case RetargetStallTracker.Step.End:
                Svc.Log.Information(
                    $"[AutoRetarget] 上述空窗結束：共 {stallTracker.LastGapMs / 1000.0:F1} 秒；各拍停在 {stallTracker.DescribeTicks()}");
                break;
            case RetargetStallTracker.Step.EndNothingNearby:
                stallTally.Add("水平範圍內沒有敵人", now);
                break;
            case RetargetStallTracker.Step.EndOverCap:
                stallTally.Add("本區已記滿、未逐筆記", now);
                break;
        }
    }

    private void LogStallStart(long now, RetargetGate gate, BmrForbiddenTargetGate.Snapshot forbidden, bool forbiddenRead)
    {
        var localPlayer = Svc.Objects.LocalPlayer;
        if (localPlayer == null)
        {
            stallTracker.Defer(now);
            return;
        }

        var origin = localPlayer.Position;
        var max = Config.MaxDistance;
        var maxSq = max * max;
        var isPvp = Svc.ClientState.IsPvP;
        var tally = default(RetargetCandidateTally);
        IBattleNpc? nearest = null;
        var nearestFacts = default(RetargetCandidateFacts);
        var nearestHoriz = float.MaxValue;
        var nearestCategory = "?";

        foreach (var obj in Svc.Objects)
        {
            if (obj.ObjectKind != ObjectKind.BattleNpc || obj is not IBattleNpc npc) continue;
            if (npc.BattleNpcKind != BattleNpcSubKind.Enemy) continue;
            if (npc.IsDead || npc.CurrentHp == 0) continue;
            var dx = npc.Position.X - origin.X;
            var dz = npc.Position.Z - origin.Z;
            var horizSq = dx * dx + dz * dz;
            if (horizSq > maxSq) continue;

            var targetable = npc.IsTargetable;
            bool? gameEnemy = null;
            var category = "?";
            // 只問可選取的：與選擇路徑一樣，不對不可選取的物件呼叫遊戲函式。
            if (targetable && GameEnemyCheck.TryClassify(npc, out var cat))
            {
                gameEnemy = cat == FFXIVClientStructs.FFXIV.Client.Game.ActionManager.TargetCategory.Enemy;
                category = cat.ToString();
            }
            bool? isForbidden = forbiddenRead ? forbidden.IsForbidden(npc.EntityId, out _) : null;
            var facts = new RetargetCandidateFacts(
                targetable,
                Vector3.DistanceSquared(origin, npc.Position) <= maxSq,
                npc.StatusFlags.HasFlag(StatusFlags.Hostile),
                npc.NameId is ForlornMaidenNameId or ForlornNameId,
                gameEnemy,
                isForbidden);
            tally.Add(facts, isPvp);

            if (horizSq < nearestHoriz)
            {
                nearestHoriz = horizSq;
                nearest = npc;
                nearestFacts = facts;
                nearestCategory = category;
            }
        }

        if (tally.Total == 0)
        {
            stallTracker.Defer(now);
            return;
        }

        stallTracker.MarkLogged();
        var gateDetail = gate switch
        {
            RetargetGate.NotSettled => IsBusy() ? "（旗標此刻亮著）" : "（旗標已熄滅、未滿 1 秒）",
            RetargetGate.DeadTargetHeld when Svc.Targets.Target is IBattleChara t =>
                $"（目標 {t.Name.TextValue}，倒地 {t.IsDead}、HP {t.CurrentHp}）",
            _ => string.Empty,
        };
        var classify = GameEnemyCheck.Available ? $"遊戲判為敵人 {tally.GameEnemy}/{tally.Asked}" : "遊戲判敵人函式解不到（?）";
        var bmr = forbiddenRead ? $"BMR 不要打 {tally.Forbidden}" : "BMR 不要打清單這拍沒讀（前面的條件已全部排除）";
        Svc.Log.Information(
            $"[AutoRetarget] 戰鬥中沒有目標已 {stallTracker.LastGapMs / 1000.0:F1} 秒仍未自動選中（只記錄）：" +
            $"這拍停在「{RetargetStallTracker.Label(gate)}」{gateDetail}；" +
            $"水平 {max:F0} 米內活著的敵方戰鬥 NPC {tally.Total} 隻：不可選取 {tally.Untargetable}、" +
            $"含高低差超出 {max:F0} 米 {tally.OutOfRange3D}、Hostile 旗標沒亮 {tally.NotHostile}、{classify}、{bmr}、" +
            $"全部條件通過 {tally.Passing}；最近一隻 {nearest?.Name.TextValue}（{MathF.Sqrt(nearestHoriz):F1} 米，" +
            $"可選取 {nearestFacts.Targetable}、Hostile {nearestFacts.Hostile}、遊戲類別 {nearestCategory}）");
    }

    /// <summary>診斷：PvP 區域裡本模組選中了什麼。只記錄，不改選擇。<paramref name="target"/> 只在本幀用。</summary>
    private void NotePvpPick(IGameObject target, Vector3 origin, string reason)
    {
        if (!Svc.ClientState.IsPvP) return;
        var territory = (uint)Svc.ClientState.TerritoryType;
        if (territory != pvpLogTerritory)
        {
            pvpLogTerritory = territory;
            pvpPickLines = 0;
        }

        if (pvpPickLines >= MaxPvpPickLines) return;
        pvpPickLines++;
        var kind = target switch
        {
            IBattleNpc npc => $"NPC {npc.Name.TextValue}（BNpcBase {npc.BaseId}、BNpcName {npc.NameId}）",
            _ when target.ObjectKind == ObjectKind.Player => "玩家",
            _ => $"{target.ObjectKind}（BaseId {target.BaseId}）",
        };
        Svc.Log.Information(
            $"[AutoRetarget] PvP 區域自動選中目標（只記錄，本區第 {pvpPickLines}/{MaxPvpPickLines} 行）：{kind}，" +
            $"距離 {Vector3.Distance(origin, target.Position):F1} 米，{reason}，區域 {territory}");
    }

    private static bool InDuty() =>
        Svc.Condition[ConditionFlag.BoundByDuty] || Svc.Condition[ConditionFlag.BoundByDuty56] ||
        Svc.Condition[ConditionFlag.BoundByDuty95];

    /// <summary>診斷：副本裡選中的敵人有沒有已進戰鬥。只記錄，不改選擇。<paramref name="target"/> 只在本幀用。</summary>
    private void NoteDutyPick(IGameObject target, Vector3 origin, bool selfInCombat)
    {
        if (!InDuty()) return;
        if (target is not IBattleNpc npc) return;

        var now = Environment.TickCount64;
        if (npc.StatusFlags.HasFlag(StatusFlags.InCombat))
        {
            dutyPickTally.Add("選中已進戰鬥的敵人", now);
            return;
        }

        dutyPickTally.Add(selfInCombat ? "自己戰鬥中・選中未進戰鬥的敵人" : "自己未戰鬥・選中未進戰鬥的敵人", now);

        var territory = (uint)Svc.ClientState.TerritoryType;
        if (territory != idleLogTerritory || idleTargetsLogged.Count >= MaxIdleTargetsRemembered)
        {
            idleTargetsLogged.Clear();
            idleLogTerritory = territory;
        }

        if (!idleTargetsLogged.Add(npc.EntityId)) return;

        Svc.Log.Information(
            $"[AutoRetarget] 副本中選中了還沒進戰鬥的敵人（只記錄）：{npc.Name.TextValue}（EntityId {npc.EntityId:X}，" +
            $"距離 {Vector3.Distance(origin, npc.Position):F1} 米，自己{(selfInCombat ? "戰鬥中" : "未戰鬥")}，區域 {territory}）");
    }

    /// <param name="forbidden">BMR「不要打」清單；第一個範圍內的候選出現時才讀，一拍最多讀一次（<paramref name="forbiddenRead"/>）。</param>
    private IGameObject? FindNearest(Vector3 origin, bool onlyForlorn, ref BmrForbiddenTargetGate.Snapshot forbidden, ref bool forbiddenRead)
    {
        IGameObject? best = null;
        var bestDistanceSquared = float.MaxValue;
        var maxDistanceSquared = Config.MaxDistance * Config.MaxDistance;
        var isPvp = Svc.ClientState.IsPvP;

        foreach (var obj in Svc.Objects)
        {
            if (obj.ObjectKind != ObjectKind.BattleNpc) continue;
            if (obj is not IBattleNpc npc) continue;
            if (npc.BattleNpcKind != BattleNpcSubKind.Enemy) continue;
            if (!npc.IsTargetable || npc.IsDead || npc.CurrentHp == 0) continue;

            var isForlorn = npc.NameId is ForlornMaidenNameId or ForlornNameId;
            if (onlyForlorn && !isForlorn) continue;

            // 只挑敵對的（避免選到其他玩家的寵物或中立生物）
            if (!isForlorn && !npc.StatusFlags.HasFlag(Dalamud.Game.ClientState.Objects.Enums.StatusFlags.Hostile))
                continue;

            var distanceSquared = Vector3.DistanceSquared(origin, npc.Position);
            if (distanceSquared > maxDistanceSquared) continue;
            if (distanceSquared >= bestDistanceSquared) continue;

            if (!isForlorn && !isPvp && !GameEnemyCheck.IsEnemy(npc))
            {
                if (InDuty()) dutyPickTally.Add("略過友方 NPC（次）", Environment.TickCount64);
                continue;
            }

            if (!forbiddenRead)
            {
                forbidden = ReadForbidden();
                forbiddenRead = true;
            }
            if (forbidden.IsForbidden(npc.EntityId, out var priority))
            {
                var skipLog = forbiddenGate.NoteSkipped(npc.Name.TextValue, npc.EntityId, priority);
                if (skipLog != null) Svc.Log.Information($"[AutoRetarget] {skipLog}");
                continue;
            }

            bestDistanceSquared = distanceSquared;
            best = npc;
        }

        return best;
    }

    public override void DrawConfig()
    {
        ImGui.SetNextItemWidth(UiScale.Px(180f));
        var distance = Config.MaxDistance;
        if (ImGui.SliderFloat("搜尋距離（公尺）", ref distance, 5f, 55f, "%.0f"))
        {
            Config.MaxDistance = distance;
            Plugin.Instance.Config.Save();
        }

        ImGui.SetNextItemWidth(UiScale.Px(180f));
        var interval = Config.PollIntervalMs;
        if (ImGui.SliderInt("檢查間隔（毫秒）", ref interval, 100, 2_000))
        {
            Config.PollIntervalMs = interval;
            Plugin.Instance.Config.Save();
        }

        var forlorn = Config.PrioritizeForlorn;
        if (ImGui.Checkbox($"優先選中{ForlornDisplayName}（即使已選中其他目標）", ref forlorn))
        {
            Config.PrioritizeForlorn = forlorn;
            Plugin.Instance.Config.Save();
        }

        var onlyInCombat = Config.OnlyInCombat;
        if (ImGui.Checkbox("只在戰鬥中生效", ref onlyInCombat))
        {
            Config.OnlyInCombat = onlyInCombat;
            Plugin.Instance.Config.Save();
        }

        var skipForbidden = Config.SkipBmrForbidden;
        if (ImGui.Checkbox("跳過 Bossmod Reborn 標成「不要打」的敵人", ref skipForbidden))
        {
            Config.SkipBmrForbidden = skipForbidden;
            Plugin.Instance.Config.Save();
        }
        if (ImGui.IsItemHovered())
            TcUi.Tooltip("只跳過 BMR 標成「打了可能滅團」（優先度 -4 以下）的敵人；還沒跟隊伍開打的怪照選。\nBMR 沒載入或版本太舊時照舊選最近的敵人。");
        var swapForbidden = Config.SwapOffBmrForbidden;
        if (ImGui.Checkbox("目前目標被 Bossmod Reborn 標成「不要打」時改選別的敵人", ref swapForbidden))
        {
            Config.SwapOffBmrForbidden = swapForbidden;
            Plugin.Instance.Config.Save();
        }
        if (ImGui.IsItemHovered())
            TcUi.Tooltip("戰鬥中已選著的敵人被 BMR 標成「打了可能滅團」（優先度 -4 以下）時，改選範圍內最近的其他敵人（手動選的目標也會換）。\n範圍內沒有別的敵人、BMR 沒載入或讀不到清單時維持原目標。");
        if ((Config.SkipBmrForbidden || Config.SwapOffBmrForbidden) && forbiddenGate.LastFailure is { } failure)
        {
            ImGui.SameLine();
            if (TcUi.Status(TcTone.Unknown, "? 目前讀不到，不過濾"))
                TcUi.Tooltip(failure);
        }

        HelpText.Fold("DR 原版的「標點光柱追蹤」未移植（原版預設也是關閉）。");
    }
}
