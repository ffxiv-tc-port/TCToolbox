using System;
using System.Collections.Generic;

namespace TCToolbox.Core;

/// <summary>「僱員：跨僱員堆疊合併」的規劃器：吃掃描到的堆疊，吐每一款要搬哪幾疊、搬去哪一位。</summary>
/// <remarks>
/// 純邏輯、不碰遊戲（離線探針直接編這個檔）。契約：
/// 只合併同一道具、同 HQ 的未滿疊；滿疊一律不動；目的地一律是僱員；
/// 背包的零散疊只在 <c>includePlayer</c> 時當來源，而且那一款的背包零散疊<b>全部</b>納入（執行端靠這條算存入量）；
/// 沒勾而背包裡有那款的零散疊＝整款略過（取回時遊戲會把它併進背包那疊，之後分不出哪些是誰的）。
/// 背包與目的地的空格都以「最壞情況」預留：每取回一疊佔背包一格；目的地預留合併後會多出的疊數。
/// </remarks>
public static class RetainerStackPlanner
{
    /// <summary><see cref="Stack.Location"/> 用這個值代表玩家背包；0 起是掃描到的僱員序號。</summary>
    public const int PlayerLocation = -1;

    public readonly record struct Stack(int Location, int Container, int Slot, uint ItemId, bool Hq, int Quantity);

    public enum SkipReason
    {
        /// <summary>沒勾「含背包」，而背包裡有這款的零散疊。</summary>
        PlayerHasPartial = 0,

        /// <summary>每一位候選目的地都沒有足夠空格。</summary>
        TargetFull,

        /// <summary>背包空格不夠放這一款要取回的疊數（這一趟先略過）。</summary>
        PlayerBagFull,
    }

    public sealed class GroupPlan
    {
        public uint ItemId { get; init; }
        public bool Hq { get; init; }
        public int StackSize { get; init; }

        /// <summary>目的地僱員序號（≥0）。</summary>
        public int Target { get; init; }

        /// <summary>目的地身上留著不動的那幾疊；執行時逐格核對，對不上＝這一位不是掃描時那一位或庫存變了。</summary>
        public List<Stack> Anchors { get; } = [];

        /// <summary>要搬去目的地的疊（僱員的要先取回，背包的直接存入）。</summary>
        public List<Stack> Sources { get; } = [];

        public int StacksBefore { get; init; }
        public int StacksAfter { get; init; }

        public int Retrieves
        {
            get
            {
                var n = 0;
                foreach (var s in Sources) if (s.Location != PlayerLocation) n++;
                return n;
            }
        }

        public int PlayerQuantity
        {
            get
            {
                var n = 0;
                foreach (var s in Sources) if (s.Location == PlayerLocation) n += s.Quantity;
                return n;
            }
        }

        /// <summary>預估步數：每疊取回一次＋存入一次（背包的只存入）；不含僱員內收尾的合併。</summary>
        public int Steps => Retrieves + Sources.Count;
    }

    public sealed class Plan
    {
        public List<GroupPlan> Groups { get; } = [];
        public List<(uint ItemId, bool Hq, SkipReason Why)> Skipped { get; } = [];

        /// <summary>零散疊都在同一位僱員身上（遊戲自己的「整理」就能併）而沒排進計畫的款數。</summary>
        public int SingleRetainerCount { get; set; }

        public int StacksBefore { get; set; }
        public int StacksAfter { get; set; }
        public int Retrieves { get; set; }
        public int Steps { get; set; }
    }

    /// <param name="stacks">掃描到的所有堆疊（含滿疊；收藏品與不可堆疊的由呼叫端先剔除或交給 <paramref name="stackSize"/> 回 1）。</param>
    /// <param name="retainerFree">各僱員的空格數，索引＝<see cref="Stack.Location"/>。</param>
    /// <param name="playerFree">背包四頁的空格數。</param>
    /// <param name="stackSize">單疊上限（遊戲表）；≤1＝不可堆疊。</param>
    public static Plan Build(IReadOnlyList<Stack> stacks, IReadOnlyList<int> retainerFree, int playerFree,
                             Func<uint, int> stackSize, bool includePlayer)
    {
        var plan = new Plan();

        var groups = new Dictionary<(uint, bool), List<Stack>>();
        var keys = new List<(uint ItemId, bool Hq)>();
        foreach (var s in stacks)
        {
            if (s.ItemId == 0 || s.Quantity <= 0) continue;
            if (s.Location != PlayerLocation && (s.Location < 0 || s.Location >= retainerFree.Count)) continue;

            var key = (s.ItemId, s.Hq);
            if (!groups.TryGetValue(key, out var list))
            {
                list = [];
                groups[key] = list;
                keys.Add(key);
            }

            list.Add(s);
        }

        keys.Sort((a, b) => a.ItemId != b.ItemId ? a.ItemId.CompareTo(b.ItemId) : a.Hq.CompareTo(b.Hq));

        var candidates = new List<Candidate>();
        foreach (var key in keys)
        {
            var size = stackSize(key.ItemId);
            if (size <= 1) continue;

            if (TryBuildCandidate(groups[key], key.ItemId, key.Hq, size, includePlayer, plan) is { } c)
                candidates.Add(c);
        }

        // 省最多疊的先排，同分的步數少的先排：背包空格不夠時，先做划算的。
        candidates.Sort((a, b) =>
        {
            var gain = (b.Before - b.MinAfter).CompareTo(a.Before - a.MinAfter);
            if (gain != 0) return gain;
            var moves = a.Options[0].Moves.CompareTo(b.Options[0].Moves);
            if (moves != 0) return moves;
            return a.ItemId != b.ItemId ? a.ItemId.CompareTo(b.ItemId) : a.Hq.CompareTo(b.Hq);
        });

        var reserved = new int[retainerFree.Count];
        var playerBudget = Math.Max(0, playerFree);

        foreach (var c in candidates)
        {
            Option? picked = null;
            var need = 0;
            var roomSomewhere = false;
            foreach (var o in c.Options)
            {
                need = Math.Max(0, CeilDiv(o.MemberSum, c.StackSize) - o.AtTarget);
                if (retainerFree[o.Target] - reserved[o.Target] < need) continue;
                roomSomewhere = true;
                if (o.Retrieves > playerBudget) continue;
                picked = o;
                break;
            }

            if (picked == null)
            {
                plan.Skipped.Add((c.ItemId, c.Hq, roomSomewhere ? SkipReason.PlayerBagFull : SkipReason.TargetFull));
                continue;
            }

            playerBudget -= picked.Retrieves;
            reserved[picked.Target] += need;

            var g = new GroupPlan
            {
                ItemId = c.ItemId,
                Hq = c.Hq,
                StackSize = c.StackSize,
                Target = picked.Target,
                StacksBefore = c.Before,
                StacksAfter = c.Full + picked.ExcludedCount + CeilDiv(picked.MemberSum, c.StackSize),
            };

            foreach (var m in picked.Members)
            {
                if (m.Location == picked.Target) g.Anchors.Add(m);
                else g.Sources.Add(m);
            }

            plan.Groups.Add(g);
            plan.StacksBefore += g.StacksBefore;
            plan.StacksAfter += g.StacksAfter;
            plan.Retrieves += g.Retrieves;
            plan.Steps += g.Steps;
        }

        return plan;
    }

    private sealed class Candidate
    {
        public uint ItemId;
        public bool Hq;
        public int StackSize;
        public int Full;
        public int Before;
        public int MinAfter;

        /// <summary>每位候選目的地一個選項，搬得最少的排前面（同分比目的地已有的疊數、數量、序號）。</summary>
        public List<Option> Options = [];
    }

    private sealed class Option
    {
        public int Target;
        public List<Stack> Members = [];
        public int ExcludedCount;
        public int MemberSum;
        public int AtTarget;
        public int AtTargetQuantity;
        public int Moves;
        public int Retrieves;
    }

    private static Candidate? TryBuildCandidate(List<Stack> all, uint itemId, bool hq, int size, bool includePlayer, Plan plan)
    {
        var full = 0;
        var partials = new List<Stack>();
        var playerPartial = false;
        foreach (var s in all)
        {
            if (s.Quantity >= size) { full++; continue; }
            if (s.Location == PlayerLocation) playerPartial = true;
            partials.Add(s);
        }

        if (playerPartial && !includePlayer)
        {
            // 只在「不看背包也值得併」時才列出來，免得每一款背包裡有的東西都被列成略過。
            var retainerOnly = partials.FindAll(p => p.Location != PlayerLocation);
            if (HasGain(retainerOnly, size) && DistinctRetainers(retainerOnly) >= 2)
                plan.Skipped.Add((itemId, hq, SkipReason.PlayerHasPartial));
            return null;
        }

        if (!HasGain(partials, size) || DistinctRetainers(partials) == 0) return null;

        var total = 0;
        foreach (var p in partials) total += p.Quantity;
        var min = CeilDiv(total, size);

        var c = new Candidate
        {
            ItemId = itemId,
            Hq = hq,
            StackSize = size,
            Full = full,
            Before = full + partials.Count,
            MinAfter = full + min,
        };

        var others = new List<Stack>();
        var targets = new List<int>();
        foreach (var p in partials)
            if (p.Location != PlayerLocation && !targets.Contains(p.Location)) targets.Add(p.Location);

        foreach (var t in targets)
        {
            // 別位僱員身上留著不搬的疊越多越好：留 k 疊時最終疊數＝k＋ceil(其餘/上限)，要等於 min；
            // 固定 k 時留最大的 k 疊最容易成立，所以從大到小試 k。目的地自己的疊不用搬、背包的不留（見型別契約）。
            others.Clear();
            foreach (var p in partials)
                if (p.Location != PlayerLocation && p.Location != t) others.Add(p);
            others.Sort(CompareForExclusion);

            var keep = 0;
            for (var k = others.Count; k > 0; k--)
            {
                var top = 0;
                for (var i = 0; i < k; i++) top += others[i].Quantity;
                if (k + CeilDiv(total - top, size) > min) continue;
                keep = k;
                break;
            }

            var excluded = new HashSet<Stack>();
            var excludedSum = 0;
            for (var i = 0; i < keep; i++)
            {
                excluded.Add(others[i]);
                excludedSum += others[i].Quantity;
            }

            var o = new Option { Target = t, ExcludedCount = excluded.Count, MemberSum = total - excludedSum };
            foreach (var p in partials)
            {
                if (excluded.Contains(p)) continue;
                o.Members.Add(p);
                if (p.Location == t)
                {
                    o.AtTarget++;
                    o.AtTargetQuantity += p.Quantity;
                }
                else
                {
                    o.Moves++;
                    if (p.Location != PlayerLocation) o.Retrieves++;
                }
            }

            c.Options.Add(o);
        }

        c.Options.Sort((a, b) =>
        {
            if (a.Moves != b.Moves) return a.Moves.CompareTo(b.Moves);
            if (a.AtTarget != b.AtTarget) return b.AtTarget.CompareTo(a.AtTarget);
            if (a.AtTargetQuantity != b.AtTargetQuantity) return b.AtTargetQuantity.CompareTo(a.AtTargetQuantity);
            return a.Target.CompareTo(b.Target);
        });

        // 最省的選項一疊都不用搬＝零散疊已經集中在一位身上，交給遊戲的「整理」。
        if (c.Options[0].Moves == 0)
        {
            plan.SingleRetainerCount++;
            return null;
        }

        return c;
    }

    private static int CompareForExclusion(Stack a, Stack b)
    {
        var q = b.Quantity.CompareTo(a.Quantity);
        if (q != 0) return q;
        if (a.Location != b.Location) return a.Location.CompareTo(b.Location);
        if (a.Container != b.Container) return a.Container.CompareTo(b.Container);
        return a.Slot.CompareTo(b.Slot);
    }

    private static bool HasGain(List<Stack> partials, int size)
    {
        if (partials.Count < 2) return false;
        var total = 0;
        foreach (var p in partials) total += p.Quantity;
        return partials.Count > CeilDiv(total, size);
    }

    private static int DistinctRetainers(List<Stack> stacks)
    {
        var seen = new HashSet<int>();
        foreach (var s in stacks)
            if (s.Location != PlayerLocation) seen.Add(s.Location);
        return seen.Count;
    }

    private static int CeilDiv(int a, int b) => a <= 0 ? 0 : (a + b - 1) / b;
}
