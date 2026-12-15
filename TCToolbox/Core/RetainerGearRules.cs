using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace TCToolbox.Core;

/// <summary>僱員換裝的選裝規則：純資料進、純資料出，不碰遊戲記憶體也不碰 Lumina。</summary>
/// <remarks>
/// 契約：格號＝<c>RetainerEquippedItems</c> 的格（0 主手、1 副手、2 頭、3 身、4 手、6 腿、7 腳、8 耳、9 頸、10 腕、11／12 戒指）。
/// 5（腰）與 13（靈魂水晶）不處理。離線探針直接編這個檔，所以這裡只能用 BCL。
/// </remarks>
public static class RetainerGearRules
{
    public const int MainHand = 0;
    public const int OffHand = 1;
    public const int RingA = 11;
    public const int RingB = 12;
    public const int SlotCount = 14;

    /// <summary><c>EquipSlotCategory</c> 13＝雙手武器（佔主手、封住副手）。</summary>
    public const uint TwoHandedCategory = 13;

    /// <summary>畫面列順序。</summary>
    public static readonly int[] DisplayOrder = [0, 1, 2, 3, 4, 6, 7, 8, 9, 10, 11, 12];

    /// <summary>套用順序：武器只能直接替換，排最後。</summary>
    public static readonly int[] ApplyOrder = [2, 3, 4, 6, 7, 8, 9, 10, 11, 12, 0, 1];

    public static bool IsGathererJob(int job) => job is 16 or 17 or 18;

    public static bool IsWeaponSlot(int slot) => slot is MainHand or OffHand;

    /// <summary>
    /// 依 <c>EquipSlotCategory</c> 的 14 欄（主手…靈魂水晶）取「第一個 &gt;0 的欄」當格號。
    /// </summary>
    /// <param name="supported">
    /// 第一版能不能處理：會封住其他部位的類別（-1）一律不處理，唯一例外是雙手武器封副手；腰、靈魂水晶也不處理。
    /// </param>
    /// <returns>格號；不是裝備（全 0）或欄數不對回 -1。</returns>
    public static int ClassifySlot(ReadOnlySpan<sbyte> columns, out bool supported)
    {
        supported = false;
        if (columns.Length != SlotCount) return -1;

        var primary = -1;
        for (var i = 0; i < columns.Length; i++)
        {
            if (columns[i] <= 0) continue;
            primary = i;
            break;
        }

        if (primary < 0 || primary is 5 or 13) return primary;

        for (var i = 0; i < columns.Length; i++)
        {
            if (columns[i] < 0 && !(primary == MainHand && i == OffHand)) return primary;
        }

        supported = true;
        return primary;
    }

    /// <summary>道具的主格能不能放進 <paramref name="slot"/>（戒指兩格互通）。</summary>
    public static bool SlotFits(int primary, int slot) =>
        primary >= 0 && (primary == slot || (primary == RingA && slot == RingB));

    public readonly record struct ItemFacts(
        uint ItemId,
        int ItemLevel,
        int EquipLevel,
        uint SlotCategory,
        int PrimarySlot,
        bool SlotSupported,
        uint JobCategory,
        int EquipRestriction,
        uint GrandCompany,
        bool IsUnique,
        int Gathering,
        int Perception,
        int GatheringHqBonus,
        int PerceptionHqBonus);

    /// <summary>來源排序：數字小的同分時優先。</summary>
    public enum GearSource
    {
        Equipped = 0,
        Bag = 1,
        Armory = 2,
        RetainerBag = 3,
    }

    /// <param name="Container">原生容器編號（InventoryType 的整數值）；只當身分與顯示用。</param>
    /// <param name="Gearset">這一件被保留給玩家套裝時的套裝名，沒有＝空字串（見 <see cref="MarkGearsetReserved"/>）。</param>
    public readonly record struct Candidate(
        ItemFacts Facts, bool Hq, GearSource Source, int Container, int Index, string Gearset)
    {
        public int ItemLevel => Facts.ItemLevel;

        public int GatherScore =>
            Facts.Gathering + Facts.Perception + (Hq ? Facts.GatheringHqBonus + Facts.PerceptionHqBonus : 0);
    }

    /// <summary>候選被排除的原因。</summary>
    /// <remarks><see cref="Unknown"/> 是零值且一律當「不能用」：漏指派的路徑只會少建議，不會多搬。</remarks>
    public enum Exclusion
    {
        Unknown = 0,
        Eligible = 1,
        WrongSlot = 2,
        JobMismatch = 3,
        LevelTooHigh = 4,
        MultiSlot = 5,
        RaceGenderRestricted = 6,
        GrandCompany = 7,
        InGearset = 8,
        UniqueOnRetainer = 9,
        UniqueUnknown = 10,
        TwoHandedNeedsEmptyOffHand = 11,
        PlaceholderItemLevel = 12,

        /// <summary>你和僱員各有一件同款珍稀：你那件放不進去、僱員背包那件拿不出來。</summary>
        UniqueOnBothSides = 13,
    }

    /// <summary>品級 ≤ 這個值的不拿來換：1 等時裝、起始裝備都是品級 1，<c>IsGlamorous</c> 分不出（正常裝備也有標）。</summary>
    public const int PlaceholderMaxItemLevel = 1;

    /// <summary>這些原因代表「僱員穿得上、只是第一版不搬」，比建議更好時要讓使用者看得到。</summary>
    public static bool IsNoteworthy(Exclusion e) => e is Exclusion.MultiSlot or Exclusion.RaceGenderRestricted
        or Exclusion.GrandCompany or Exclusion.InGearset or Exclusion.UniqueOnRetainer or Exclusion.UniqueUnknown
        or Exclusion.TwoHandedNeedsEmptyOffHand or Exclusion.UniqueOnBothSides;

    public static string Describe(Exclusion e) => e switch
    {
        Exclusion.Eligible => "可用",
        Exclusion.WrongSlot => "部位不符",
        Exclusion.JobMismatch => "僱員職業不能裝備",
        Exclusion.LevelTooHigh => "裝備等級高於僱員等級",
        Exclusion.MultiSlot => "會占用其他部位（不支援）",
        Exclusion.RaceGenderRestricted => "限種族或性別（不支援）",
        Exclusion.GrandCompany => "限大國防聯軍（不支援）",
        Exclusion.InGearset => "套裝使用中",
        Exclusion.UniqueOnRetainer => "僱員已持有同款珍稀物品",
        Exclusion.UniqueUnknown => "僱員背包未讀到，無法確認珍稀物品",
        Exclusion.TwoHandedNeedsEmptyOffHand => "雙手武器要先卸下副手（不支援）",
        Exclusion.PlaceholderItemLevel => "品級 1 的時裝或起始裝備（不拿）",
        Exclusion.UniqueOnBothSides =>
            "你和這位僱員各有一件同款珍稀物品，兩邊都搬不動：先把你那件寄放給其他僱員，重新掃描就會從僱員背包拿出來穿",
        _ => "判不出",
    };

    public readonly record struct RetainerSpec(int Job, int Level);

    /// <summary>判一件候選能不能放進 <paramref name="slot"/>。檢查順序固定：先判穿不穿得上，再判第一版支不支援。</summary>
    /// <param name="playerHeld">
    /// 只對僱員背包來的候選有用（要先進你的背包，你已有同款珍稀就拿不出來）；<see langword="null"/>＝不檢查（只提示的用途）。
    /// </param>
    public static Exclusion Check(
        in Candidate c, int slot, RetainerSpec retainer, Func<uint, bool> jobAllowed, bool includeGearset,
        IReadOnlySet<uint>? retainerUniqueHeld, IReadOnlySet<uint>? playerHeld = null)
    {
        var f = c.Facts;
        if (!SlotFits(f.PrimarySlot, slot)) return Exclusion.WrongSlot;
        if (f.ItemLevel <= PlaceholderMaxItemLevel) return Exclusion.PlaceholderItemLevel;
        if (!jobAllowed(f.JobCategory)) return Exclusion.JobMismatch;
        if (f.EquipLevel > retainer.Level) return Exclusion.LevelTooHigh;
        if (!f.SlotSupported) return Exclusion.MultiSlot;
        if (f.EquipRestriction != 1) return Exclusion.RaceGenderRestricted;
        if (f.GrandCompany != 0) return Exclusion.GrandCompany;
        if (c.Gearset.Length > 0 && !includeGearset) return Exclusion.InGearset;

        if (f.IsUnique && c.Source is GearSource.Bag or GearSource.Armory)
        {
            if (retainerUniqueHeld == null) return Exclusion.UniqueUnknown;
            if (retainerUniqueHeld.Contains(f.ItemId)) return Exclusion.UniqueOnRetainer;
        }

        if (f.IsUnique && c.Source == GearSource.RetainerBag && playerHeld != null && playerHeld.Contains(f.ItemId))
            return Exclusion.UniqueOnBothSides;

        return Exclusion.Eligible;
    }

    /// <summary>&gt;0＝<paramref name="a"/> 較好。品級→HQ→（採集僱員）獲得力＋鑑別力→來源→ItemId 小→容器與格號。</summary>
    public static int Compare(in Candidate a, in Candidate b, bool gatherer)
    {
        if (a.ItemLevel != b.ItemLevel) return a.ItemLevel.CompareTo(b.ItemLevel);
        if (a.Hq != b.Hq) return a.Hq ? 1 : -1;
        if (gatherer && a.GatherScore != b.GatherScore) return a.GatherScore.CompareTo(b.GatherScore);
        if (a.Source != b.Source) return ((int)b.Source).CompareTo((int)a.Source);
        if (a.Facts.ItemId != b.Facts.ItemId) return b.Facts.ItemId.CompareTo(a.Facts.ItemId);
        if (a.Container != b.Container) return b.Container.CompareTo(a.Container);
        return b.Index.CompareTo(a.Index);
    }

    public sealed class PlanInput
    {
        public RetainerSpec Retainer;

        /// <summary>僱員身上每格（null＝空）。</summary>
        public Candidate?[] Equipped = new Candidate?[SlotCount];

        /// <summary>身上那格有東西但查不到資料（列成「判不出」）。</summary>
        public bool[] EquippedUnknown = new bool[SlotCount];

        /// <summary>玩家背包＋兵裝庫。</summary>
        public List<Candidate> Player = [];

        /// <summary>僱員背包裡的裝備：戰鬥職僱員當候選（排在同分的最後），採集職僱員只拿來提示。</summary>
        public List<Candidate> RetainerBag = [];

        public bool RetainerBagKnown;

        /// <summary>僱員背包、出售列表、身上的 ItemId；<see langword="null"/>＝有容器沒讀到。</summary>
        public HashSet<uint>? RetainerUniqueHeld;

        /// <summary>玩家背包、兵裝庫、身上的 ItemId（換下的珍稀物品收不收得回來）。</summary>
        public HashSet<uint> PlayerHeld = [];

        public bool IncludeGearset;

        /// <summary>讀到了套裝資料；讀不到又沒勾「納入套裝」時整份不列可換。</summary>
        public bool GearsetKnown = true;

        public Func<uint, bool> JobAllowed = _ => false;
    }

    public enum RowState
    {
        Unknown = 0,
        AlreadyBest = 1,
        Upgrade = 2,
        Blocked = 3,
        NotApplicable = 4,
    }

    public sealed class SlotRow
    {
        public int Slot;
        public Candidate? Current;
        public Candidate? Pick;
        public RowState State;
        public string Reason = string.Empty;
        public Candidate? BetterExcluded;
        public Exclusion BetterExcludedWhy;
        public Candidate? RetainerBagBetter;
        public bool RetainerBagUnknown;

        /// <summary>套用之後這格會是什麼（不是可換＝維持現狀）。</summary>
        public Candidate? Final => State == RowState.Upgrade ? Pick : Current;
    }

    public sealed class Plan
    {
        public readonly List<SlotRow> Rows = [];
        public int UpgradeCount;
        public int BagSlotsNeeded;
        public double AverageBefore;
        public double AverageAfter;

        /// <summary>僱員背包有當候選（戰鬥職且讀到了）；否則最多只提示。</summary>
        public bool RetainerBagUsed;

        /// <summary>整份清單不列可換的原因（列上要看得見），沒有＝空字串。</summary>
        public string Notice = string.Empty;
    }

    public const string GearsetUnknownNotice = "讀不到套裝資料，這次不列可換";

    /// <summary>套裝的 ItemId：HQ 以 +1,000,000 編碼（Gearsetter、MoveGearsNotInSet 同一判讀）。</summary>
    public static (uint Id, bool Hq) DecodeGearsetItem(uint raw) =>
        raw >= 1_000_000 ? (raw % 1_000_000, true) : (raw, false);

    /// <summary>每款（ItemId, HQ）要留給玩家的件數＝單一套裝裡用到的最多件數（不跨套裝加總）。</summary>
    /// <param name="gearsets">每個套裝的原始 ItemId（不含靈魂水晶格；0＝空）。</param>
    public static Dictionary<(uint Id, bool Hq), int> GearsetReserve(IEnumerable<IReadOnlyList<uint>> gearsets)
    {
        var reserve = new Dictionary<(uint Id, bool Hq), int>();
        var inSet = new Dictionary<(uint Id, bool Hq), int>();
        foreach (var set in gearsets)
        {
            inSet.Clear();
            foreach (var raw in set)
            {
                if (raw == 0) continue;
                var key = DecodeGearsetItem(raw);
                inSet[key] = inSet.GetValueOrDefault(key) + 1;
            }

            foreach (var (key, n) in inSet)
                if (n > reserve.GetValueOrDefault(key)) reserve[key] = n;
        }

        return reserve;
    }

    /// <summary>
    /// 把背包＋兵裝庫候選裡「要留給套裝」的那幾件標上套裝名，其餘清空：保留件數先由玩家身上穿著的抵，
    /// 不夠的從兵裝庫、再從背包依容器與格號順序扣。
    /// </summary>
    /// <param name="equippedOnPlayer">玩家身上穿著的件數。</param>
    /// <param name="setNames">每款第一個用到它的套裝名。</param>
    public static List<Candidate> MarkGearsetReserved(
        IReadOnlyList<Candidate> player, IReadOnlyDictionary<(uint Id, bool Hq), int> reserve,
        IReadOnlyDictionary<(uint Id, bool Hq), int> equippedOnPlayer, IReadOnlyDictionary<(uint Id, bool Hq), string> setNames)
    {
        var left = new Dictionary<(uint Id, bool Hq), int>();
        foreach (var (key, n) in reserve)
            left[key] = Math.Max(0, n - equippedOnPlayer.GetValueOrDefault(key));

        var order = new List<int>(player.Count);
        for (var i = 0; i < player.Count; i++) order.Add(i);
        order.Sort((x, y) =>
        {
            var a = player[x];
            var b = player[y];
            var sa = a.Source == GearSource.Armory ? 0 : 1;
            var sb = b.Source == GearSource.Armory ? 0 : 1;
            if (sa != sb) return sa.CompareTo(sb);
            return a.Container != b.Container ? a.Container.CompareTo(b.Container) : a.Index.CompareTo(b.Index);
        });

        var result = new List<Candidate>(player.Count);
        CollectionsMarshal.SetCount(result, player.Count);
        var slots = CollectionsMarshal.AsSpan(result);
        foreach (var i in order)
        {
            var c = player[i];
            var key = (c.Facts.ItemId, c.Hq);
            var keep = left.TryGetValue(key, out var n) && n > 0;
            if (keep) left[key] = n - 1;
            slots[i] = c with { Gearset = keep ? setNames.GetValueOrDefault(key, "?") : string.Empty };
        }

        return result;
    }

    public static Plan BuildPlan(PlanInput input)
    {
        var plan = new Plan();
        var bySlot = new SlotRow?[SlotCount];
        foreach (var slot in DisplayOrder)
            bySlot[slot] = new SlotRow { Slot = slot, Current = input.Equipped[slot] };

        SlotRow Row(int slot) => bySlot[slot]!;

        if (input.Retainer.Job <= 0)
        {
            foreach (var slot in DisplayOrder)
            {
                Row(slot).State = RowState.Unknown;
                Row(slot).Reason = "僱員還沒有職業";
                plan.Rows.Add(Row(slot));
            }

            return plan;
        }

        if (!input.GearsetKnown && !input.IncludeGearset)
        {
            foreach (var slot in DisplayOrder)
            {
                Row(slot).State = RowState.Unknown;
                Row(slot).Reason = GearsetUnknownNotice;
                plan.Rows.Add(Row(slot));
            }

            plan.Notice = GearsetUnknownNotice;
            return plan;
        }

        var gatherer = IsGathererJob(input.Retainer.Job);
        plan.RetainerBagUsed = !gatherer && input.RetainerBagKnown;
        var used = new HashSet<(int, int)>();

        var bagToo = plan.RetainerBagUsed;
        PickSingle(input, Row(MainHand), gatherer, bagToo, used);

        var finalMain = Row(MainHand).Final;
        if (finalMain is { } fm && fm.Facts.SlotCategory == TwoHandedCategory && input.Equipped[OffHand] == null)
        {
            Row(OffHand).State = RowState.NotApplicable;
            Row(OffHand).Reason = "主手是雙手武器";
        }
        else
        {
            PickSingle(input, Row(OffHand), gatherer, bagToo, used);
        }

        foreach (var slot in new[] { 2, 3, 4, 6, 7, 8, 9, 10 })
            PickSingle(input, Row(slot), gatherer, bagToo, used);

        PickRings(input, Row(RingA), Row(RingB), gatherer, bagToo, used);

        foreach (var slot in DisplayOrder)
        {
            var row = Row(slot);
            // 僱員背包當候選時拿不出來的已列在「更好但不納入」，提示只留給判不出的列。
            if (row.State != RowState.NotApplicable && (!plan.RetainerBagUsed || row.State == RowState.Unknown))
                AttachRetainerBagHint(input, row, gatherer);
            if (row.State == RowState.Upgrade) plan.UpgradeCount++;
            plan.Rows.Add(row);
        }

        plan.BagSlotsNeeded = BagSlotsNeeded(plan.Rows);
        plan.AverageBefore = AverageItemLevel(bySlot, useFinal: false);
        plan.AverageAfter = AverageItemLevel(bySlot, useFinal: true);
        return plan;
    }

    private static void PickSingle(PlanInput input, SlotRow row, bool gatherer, bool bagToo, HashSet<(int, int)> used)
    {
        if (input.EquippedUnknown[row.Slot])
        {
            row.State = RowState.Unknown;
            row.Reason = "查不到目前裝備的資料";
            return;
        }

        var offHandOccupied = input.Equipped[OffHand] != null;
        var best = FindBest(input, row.Slot, gatherer, bagToo, used, offHandOccupied, minLevelExclusive: CurrentLevel(row),
                            out var excluded, out var excludedWhy, sameIdBlocked: 0);
        Settle(input, row, best, excluded, excludedWhy, used);
    }

    /// <summary>戒指：先替換兩格中較差的那格，再看另一格；兩格不放同一件實體、也不放同一款珍稀。</summary>
    private static void PickRings(PlanInput input, SlotRow a, SlotRow b, bool gatherer, bool bagToo, HashSet<(int, int)> used)
    {
        if (input.EquippedUnknown[a.Slot] || input.EquippedUnknown[b.Slot])
        {
            foreach (var r in new[] { a, b })
            {
                r.State = RowState.Unknown;
                r.Reason = "查不到目前戒指的資料";
            }

            return;
        }

        var worstFirst = CompareNullable(a.Current, b.Current, gatherer) <= 0 ? new[] { a, b } : new[] { b, a };
        uint pickedUnique = 0;
        foreach (var row in worstFirst)
        {
            var best = FindBest(input, row.Slot, gatherer, bagToo, used, offHandOccupied: false, CurrentLevel(row),
                                out var excluded, out var excludedWhy, pickedUnique);
            Settle(input, row, best, excluded, excludedWhy, used);
            if (row.State == RowState.Upgrade && row.Pick is { Facts.IsUnique: true } p)
                pickedUnique = p.Facts.ItemId;
        }
    }

    private static int CurrentLevel(SlotRow row) => row.Current?.ItemLevel ?? -1;

    private static int CompareNullable(Candidate? a, Candidate? b, bool gatherer)
    {
        if (a == null) return b == null ? 0 : -1;
        if (b == null) return 1;
        var x = a.Value;
        var y = b.Value;
        return Compare(x, y, gatherer);
    }

    /// <summary>找品級嚴格高於 <paramref name="minLevelExclusive"/> 的最佳可用候選，順便記下比它更好但被排除的那件。</summary>
    /// <param name="bagToo">僱員背包也當候選（<see cref="Plan.RetainerBagUsed"/>）。</param>
    private static Candidate? FindBest(
        PlanInput input, int slot, bool gatherer, bool bagToo, HashSet<(int, int)> used, bool offHandOccupied,
        int minLevelExclusive, out Candidate? excluded, out Exclusion excludedWhy, uint sameIdBlocked)
    {
        Candidate? best = null;
        excluded = null;
        excludedWhy = Exclusion.Unknown;

        // 不把兩份清單串成新的：換裝總覽每秒對每位僱員的每一格都會走到這裡。
        var player = input.Player;
        var total = bagToo ? player.Count + input.RetainerBag.Count : player.Count;
        for (var i = 0; i < total; i++)
        {
            var c = i < player.Count ? player[i] : input.RetainerBag[i - player.Count];
            if (used.Contains((c.Container, c.Index))) continue;

            var why = Check(c, slot, input.Retainer, input.JobAllowed, input.IncludeGearset, input.RetainerUniqueHeld,
                            input.PlayerHeld);
            if (why == Exclusion.UniqueOnRetainer && bagToo && RetainerBagHolds(input, c.Facts.ItemId))
                why = Exclusion.UniqueOnBothSides;
            if (why == Exclusion.Eligible && slot == MainHand && offHandOccupied &&
                c.Facts.SlotCategory == TwoHandedCategory)
                why = Exclusion.TwoHandedNeedsEmptyOffHand;
            if (why == Exclusion.Eligible && sameIdBlocked != 0 && c.Facts.ItemId == sameIdBlocked)
                why = Exclusion.UniqueOnRetainer;

            if (why == Exclusion.Eligible)
            {
                if (c.ItemLevel <= minLevelExclusive) continue;
                if (best == null || Compare(c, best.Value, gatherer) > 0) best = c;
            }
            else if (IsNoteworthy(why) && c.ItemLevel > minLevelExclusive)
            {
                if (excluded == null || Compare(c, excluded.Value, gatherer) > 0)
                {
                    excluded = c;
                    excludedWhy = why;
                }
            }
        }

        return best;
    }

    private static bool RetainerBagHolds(PlanInput input, uint itemId)
    {
        foreach (var c in input.RetainerBag)
            if (c.Facts.ItemId == itemId) return true;
        return false;
    }

    private static void Settle(
        PlanInput input, SlotRow row, Candidate? best, Candidate? excluded, Exclusion excludedWhy,
        HashSet<(int, int)> used)
    {
        row.Pick = best;

        var finalLevel = best?.ItemLevel ?? CurrentLevel(row);
        if (excluded is { } ex && ex.ItemLevel > finalLevel)
        {
            row.BetterExcluded = ex;
            row.BetterExcludedWhy = excludedWhy;
        }

        if (best == null)
        {
            row.State = row.Current == null ? RowState.NotApplicable : RowState.AlreadyBest;
            row.Reason = row.Current == null ? "沒有可用的裝備" : string.Empty;
            return;
        }

        if (row.Current is { Facts.IsUnique: true } cur && input.PlayerHeld.Contains(cur.Facts.ItemId))
        {
            row.State = RowState.Blocked;
            row.Reason = "換下的是珍稀物品，你身上或背包、兵裝庫已有同款";
            return;
        }

        row.State = RowState.Upgrade;
        used.Add((best.Value.Container, best.Value.Index));
    }

    private static void AttachRetainerBagHint(PlanInput input, SlotRow row, bool gatherer)
    {
        if (!input.RetainerBagKnown)
        {
            row.RetainerBagUnknown = true;
            return;
        }

        var finalLevel = row.Final?.ItemLevel ?? -1;
        Candidate? best = null;
        foreach (var c in input.RetainerBag)
        {
            if (Check(c, row.Slot, input.Retainer, input.JobAllowed, includeGearset: true, retainerUniqueHeld: null)
                != Exclusion.Eligible) continue;
            if (c.ItemLevel <= finalLevel) continue;
            if (best == null || Compare(c, best.Value, gatherer) > 0) best = c;
        }

        row.RetainerBagBetter = best;
    }

    /// <summary>
    /// 照套用順序模擬背包空格用量，回傳過程中最多同時要幾格。
    /// </summary>
    /// <remarks>
    /// 防具：兵裝庫或僱員背包來的先占一格、舊的卸下占一格、穿上空出一格。武器直接替換：舊的回到新武器原本那格，
    /// 所以只有「兵裝庫或僱員背包來的」占一格；原本是空的（副手）穿上空出一格。
    /// </remarks>
    public static int BagSlotsNeeded(IReadOnlyList<SlotRow> rows)
    {
        var bySlot = new SlotRow?[SlotCount];
        foreach (var r in rows) bySlot[r.Slot] = r;

        int running = 0, peak = 0;
        foreach (var slot in ApplyOrder)
        {
            var row = bySlot[slot];
            if (row is not { State: RowState.Upgrade, Pick: { } pick }) continue;

            if (pick.Source is GearSource.Armory or GearSource.RetainerBag) peak = Math.Max(peak, ++running);

            if (IsWeaponSlot(slot))
            {
                if (row.Current == null) running--;
                continue;
            }

            if (row.Current != null) peak = Math.Max(peak, ++running);
            running--;
        }

        return peak;
    }

    /// <summary>估算平均品級：12 格（不含腰、靈魂水晶）相加除以 12；主手是雙手武器時副手那格算主手的品級。</summary>
    public static double AverageItemLevel(IReadOnlyList<SlotRow?> bySlot, bool useFinal)
    {
        int Level(int slot)
        {
            var row = slot < bySlot.Count ? bySlot[slot] : null;
            var c = row == null ? null : useFinal ? row.Final : row.Current;
            return c?.ItemLevel ?? 0;
        }

        var main = bySlot[MainHand];
        var mainItem = main == null ? null : useFinal ? main.Final : main.Current;
        var sum = 0;
        foreach (var slot in DisplayOrder)
        {
            if (slot == OffHand && mainItem is { Facts.SlotCategory: TwoHandedCategory })
                sum += mainItem.Value.ItemLevel;
            else
                sum += Level(slot);
        }

        return sum / 12.0;
    }
}
