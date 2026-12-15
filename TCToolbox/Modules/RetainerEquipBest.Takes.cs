using System;
using System.Collections.Generic;
using TCToolbox.Core;

namespace TCToolbox.Modules;

/// <summary>「從僱員背包拿出來穿」的事後複查：使用者通常套完一秒內就關視窗，最後確認來不及做，改在下次讀到同一位僱員時看。</summary>
public sealed partial class RetainerEquipBest
{
    /// <summary>伺服器退回實測最慢約 10.6 秒；過了這麼久還在僱員身上才算伺服器收了。</summary>
    private const int VerifyAfterMs = 15_000;

    private readonly List<PendingTake> pendingTakes = [];

    /// <summary>套用時從僱員背包拿出來穿、還沒確認伺服器收了的那幾件。</summary>
    private readonly record struct PendingTake(
        ulong RetainerId, int Slot, string Label, RetainerEquipBatch.ItemKey Item, string Name, DateTime MovedAtUtc);

    /// <summary>本機有換上的「從僱員背包拿出」記下來，等之後讀到同一位僱員時複查伺服器有沒有收。</summary>
    private void RememberTakes(RetainerEquipBatch b, ulong retainerId)
    {
        var now = DateTime.UtcNow;
        foreach (var r in b.Rows)
        {
            if (!r.FromRetainerBag || r.Status != RetainerEquipBatch.RowStatus.Applied) continue;
            pendingTakes.RemoveAll(p => p.RetainerId == retainerId && p.Slot == r.Slot);
            pendingTakes.Add(new PendingTake(retainerId, r.Slot, r.Label, r.New, r.NewName, now));
        }
    }

    /// <summary>最後確認做完＝已經是答案（讀回在最後一次搬移 11 秒後）：記一行、不再複查。</summary>
    private void ResolveTakes(RetainerEquipBatch b, ulong retainerId)
    {
        foreach (var r in b.Rows)
        {
            if (!r.FromRetainerBag) continue;
            pendingTakes.RemoveAll(p => p.RetainerId == retainerId && p.Slot == r.Slot);
            if (r.Status == RetainerEquipBatch.RowStatus.Applied)
                Svc.Log.Information($"{LogPrefix} 從僱員背包拿出來穿的「{r.NewName}」最後確認仍在僱員{r.Label}（伺服器收了）。");
        }
    }

    private void VerifyPendingTakes(ulong retainerId, RetainerGearSnapshot snap, string label)
    {
        if (pendingTakes.Count == 0) return;
        var now = DateTime.UtcNow;
        for (var i = pendingTakes.Count - 1; i >= 0; i--)
        {
            var p = pendingTakes[i];
            if (p.RetainerId != retainerId || (now - p.MovedAtUtc).TotalMilliseconds < VerifyAfterMs) continue;
            pendingTakes.RemoveAt(i);

            var worn = snap.Equipped.Exists(e => e.Slot == p.Slot && e.Id == p.Item.Id && e.Hq == p.Item.Hq);
            if (worn)
            {
                Svc.Log.Information($"{LogPrefix} 複查（{label}）：從僱員背包拿出來穿的「{p.Name}」仍在僱員{p.Label}（伺服器收了）。");
                continue;
            }

            var back = snap.Bag.Exists(e => e.Id == p.Item.Id && e.Hq == p.Item.Hq);
            var where = back ? "又回到僱員背包" : snap.BagKnown ? "不在僱員身上，也不在僱員背包" : "不在僱員身上（僱員背包沒讀到）";
            Svc.Log.Information($"{LogPrefix} 複查（{label}）：從僱員背包拿出來穿的「{p.Name}」{where}；僱員{p.Label}現在是 " +
                                $"{DescribeEquipped(snap, p.Slot)}。");
            Svc.Chat.PrintError($"[TC Toolbox] 僱員換裝：上次從僱員背包拿出來給僱員{p.Label}穿的「{p.Name}」{where}，" +
                                "伺服器可能沒有接受「從僱員背包拿出」這一步。請打開這位僱員的裝備與背包確認。");
        }
    }

    private static string DescribeEquipped(RetainerGearSnapshot snap, int slot)
    {
        var e = snap.Equipped.Find(x => x.Slot == slot);
        return e == null ? "空的" : $"{e.Id}{(e.Hq ? "HQ" : "")}";
    }
}
