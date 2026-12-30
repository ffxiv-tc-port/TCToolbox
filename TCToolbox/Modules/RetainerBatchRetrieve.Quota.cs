using System;
using System.Collections.Generic;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;
using TCToolbox.Core;
using TcUiKit;

namespace TCToolbox.Modules;

// 本檔：「指定數量清單」範圍（每項指定品質＋件數）。
// 契約：取回邏輯在 Core/RetainerQuotaRetrieve（一次一發、整格不超過剩餘量才送、兩邊數量都對上才扣）；
// 這裡只負責讀容器、轉送 AutoRetainer 端點、存檔與介面。保守停下時一律在聊天欄說一次（不看「結束時在聊天欄報告」）。
public sealed unsafe partial class RetainerBatchRetrieve
{
    private const string QuotaLabel = "指定數量清單（每項指定品質與件數）";

    private static readonly string[] QualityLabels = ["不分品質", "只取普通品", "只取優質品"];

    private RetainerQuotaRetrieve? quota;
    private QuotaWorld? quotaWorld;

    /// <summary>本輪的清單項目，索引與 <see cref="quotaEntries"/> 一一對應。</summary>
    private List<RetainerQuotaRetrieve.Target>? quotaTargets;

    private readonly List<RetainerRetrieveQuotaEntry> quotaEntries = [];

    private bool UsesQuota => Config.Scope == RetainerBatchRetrieveScope.QuotaList;

    private List<(uint Id, string Name)>? itemNameIndex;
    private string quotaSearch = string.Empty;
    private string? quotaSearchBuiltFor;
    private readonly List<(uint Id, string Name)> quotaSearchResults = [];

    private HashSet<uint> QuotaItemIds()
    {
        var ids = new HashSet<uint>();
        foreach (var entry in Config.Quotas)
        {
            if (entry.ItemId != 0 && entry.Remaining > 0) ids.Add(entry.ItemId);
        }

        return ids;
    }

    private bool QuotaContains(uint itemId)
    {
        foreach (var entry in Config.Quotas)
        {
            if (entry.ItemId == itemId) return true;
        }

        return false;
    }

    private bool QuotaHasRemaining()
    {
        foreach (var entry in Config.Quotas)
        {
            if (entry.ItemId != 0 && entry.Remaining > 0) return true;
        }

        return false;
    }

    /// <summary>framework tick 上開跑；前置檢查（視窗、AutoRetainer 版本與忙碌）已由 <see cref="StartRun"/> 做完。</summary>
    private void StartQuotaRun()
    {
        quotaEntries.Clear();
        var targets = new List<RetainerQuotaRetrieve.Target>();
        foreach (var entry in Config.Quotas)
        {
            if (entry.ItemId == 0 || entry.Remaining <= 0) continue;
            quotaEntries.Add(entry);
            targets.Add(new RetainerQuotaRetrieve.Target
            {
                ItemId = entry.ItemId,
                HqOnly = entry.Quality == RetainerRetrieveQuality.HighOnly,
                NqOnly = entry.Quality == RetainerRetrieveQuality.NormalOnly,
                Remaining = entry.Remaining,
            });
        }

        if (targets.Count == 0)
        {
            lastSummary = "指定數量清單裡沒有還要取的道具。";
            return;
        }

        var includeCrystals = Config.IncludeCrystals;
        quotaTargets = targets;
        quotaWorld = new QuotaWorld(includeCrystals);
        quota = new RetainerQuotaRetrieve(targets, Math.Max(150, Config.StepIntervalMs), ConfirmTimeoutMs)
        {
            Log = text => Svc.Log.Information($"[{InternalName}] 指定數量：{text}"),
            OnConfirmed = OnQuotaConfirmed,
        };

        runRetainerId = RetainerManager.Instance()->LastSelectedRetainerId;
        runStartTick = Environment.TickCount64;
        lastSummary = string.Empty;
        running = true;
        AutoRetainerIpc.ResetRetrieveTracking();

        Svc.Log.Information(
            $"[{InternalName}] 開始指定數量取回：{targets.Count} 項，一次一發、間隔 {Math.Max(150, Config.StepIntervalMs)}ms、" +
            $"每發最多等 {ConfirmTimeoutMs}ms，水晶頁{(includeCrystals ? "納入" : "不納入")}，背包空格 {GetPlayerFreeSlots()}。");
    }

    /// <summary>確認一格之後立刻寫回設定：遊戲中途關掉也不會留著已經取到的量，下一次才不會多取。</summary>
    private void OnQuotaConfirmed(int index, int deducted)
    {
        if (quotaTargets == null || index < 0 || index >= quotaEntries.Count) return;

        quotaEntries[index].Remaining = quotaTargets[index].Remaining;
        Plugin.Instance.Config.Save();
    }

    private void QuotaStep(long now)
    {
        var stop = quota!.Step(now, quotaWorld!);
        if (stop == RetainerQuotaRetrieve.StopKind.None) return;

        var conservative = quota.StoppedConservatively;
        var detail = quota.StopDetail;
        FinishRun(stop switch
        {
            RetainerQuotaRetrieve.StopKind.Done => "完成",
            RetainerQuotaRetrieve.StopKind.InventoryFull => $"背包空間不足，已停止（{detail}）",
            _ => $"已停止：{detail}",
        });

        if (conservative && roundActive)
            FinishRound(WithWhere($"已停止：{detail}"), kind: RoundEnd.Failed);
    }

    private void FinishQuotaRun(string reason, bool readFinal)
    {
        var now = Environment.TickCount64;
        var q = quota!;
        var elapsed = runStartTick == 0 ? 0 : now - runStartTick;

        bool leftUnconfirmed;
        try
        {
            leftUnconfirmed = q.Abandon(now, readFinal ? quotaWorld : null);
        }
        catch (Exception ex)
        {
            Svc.Log.Error(ex, $"[{InternalName}] 收尾時最後一次讀數量擲出例外，還在途的一發記成未確認。");
            leftUnconfirmed = q.Abandon(now, null);
        }

        var skipped = string.Empty;
        if (q.Skips.Count > 0 && quotaTargets != null)
        {
            var parts = new List<string>();
            foreach (var (index, why) in q.Skips)
                parts.Add($"{ItemNames.Get(quotaTargets[index].ItemId)}（{why}）");
            skipped = $"，跳過 {q.Skips.Count} 項：{string.Join("、", parts)}";
        }

        var summary =
            $"{reason}：已確認取回 {q.ConfirmedQuantity} 件／{q.ConfirmedCommands} 格，送出 {q.CommandsFired} 次{skipped}" +
            (leftUnconfirmed ? "，停止時有一發還在途、沒能確認（剩餘量沒扣）" : string.Empty) +
            $"，耗時 {elapsed / 1000.0:0.0} 秒。";

        lastSummary = summary;
        Svc.Log.Information($"[{InternalName}] {summary}");

        var warn = q.StoppedConservatively || leftUnconfirmed;
        if (warn)
        {
            Svc.Chat.PrintError(
                $"[TC Toolbox] 僱員批次取回（指定數量）保守停下：{(q.StopDetail.Length > 0 ? q.StopDetail : reason)}。" +
                "沒對上的那一格沒有扣剩餘量，請看一下背包與僱員的實際數量、必要時手動調整清單後再按一次。");
        }

        if (roundActive)
        {
            roundConfirmedQuantity += q.ConfirmedQuantity;
            roundConfirmedSlots += q.ConfirmedCommands;
            RecordRoundResult(summary);
        }
        else if (Config.NotifyOnFinish && !warn)
        {
            Svc.Chat.Print($"[TC Toolbox] 僱員批次取回：{summary}");
        }

        ResetRun();
        Throttle.Reset("RetainerBatchRetrieve-Preview");
    }

    /// <summary>讀容器與轉送端點；只在 framework tick 上被叫，每次當場重查，不留任何原生指標。</summary>
    private sealed class QuotaWorld(bool includeCrystals) : RetainerQuotaRetrieve.IWorld
    {
        public RetainerQuotaRetrieve.SlotPeek PeekFirstSlot(uint itemId, bool hqOnly)
        {
            var manager = InventoryManager.Instance();
            var sawCrystals = false;

            // 走訪順序與 AutoRetainer 的 RetrieveSlotById 相同：七個道具頁，再來水晶頁。
            for (var page = 0; page <= InventoryScan.RetainerPages.Length; page++)
            {
                var type = page < InventoryScan.RetainerPages.Length ? InventoryScan.RetainerPages[page] : InventoryType.RetainerCrystals;
                var container = TryGetReadableContainer(manager, type);
                if (container == null) return default;

                for (var i = 0; i < container->Size; i++)
                {
                    var item = container->GetInventorySlot(i);
                    if (item == null) return default;
                    if (item->ItemId != itemId || item->Quantity <= 0) continue;

                    var hq = RetainerGear.IsHq(item);
                    if (hqOnly && !hq) continue;
                    if (type == InventoryType.RetainerCrystals && !includeCrystals)
                    {
                        sawCrystals = true;
                        continue;
                    }

                    return new(RetainerQuotaRetrieve.SlotLookup.Found, item->Quantity, hq);
                }
            }

            return new(sawCrystals ? RetainerQuotaRetrieve.SlotLookup.OnlyInCrystals : RetainerQuotaRetrieve.SlotLookup.NotPresent, 0, false);
        }

        public int RetainerQuantity(uint itemId) => GetRetainerQuantity(itemId, includeCrystals);

        /// <summary>背包四頁＋水晶頁的件數（不分品質）；任一頁讀不到回 -1，不回部分加總。</summary>
        public int PlayerQuantity(uint itemId)
        {
            var manager = InventoryManager.Instance();
            var total = 0;
            for (var page = 0; page <= InventoryScan.PlayerBags.Length; page++)
            {
                var type = page < InventoryScan.PlayerBags.Length ? InventoryScan.PlayerBags[page] : InventoryType.Crystals;
                var container = TryGetReadableContainer(manager, type);
                if (container == null) return -1;

                for (var i = 0; i < container->Size; i++)
                {
                    var item = container->GetInventorySlot(i);
                    if (item == null) return -1;
                    if (item->ItemId == itemId) total += item->Quantity;
                }
            }

            return total;
        }

        public (bool Ok, int Result) Fire(uint itemId, bool hqOnly) =>
            (AutoRetainerIpc.TryRetrieveSlotById(itemId, hqOnly, includeCrystals, out var result), result);
    }

    // ── 介面 ─────────────────────────────────────────────────────────────────

    private void DrawQuotaEditor()
    {
        HelpText.Fold(
            "AutoRetainer 的端點一次取回一整格，而且只取「第一個符合的格子」：下一格比還差的件數多時會跳過那一項，絕不多取；" +
            "只取普通品時，若僱員身上第一格是優質品也會跳過。每取一格都要等僱員減少量和背包增加量都對上才扣剩餘量，" +
            "讀不到或對不上就停下並在聊天欄說明。剩餘量會跨僱員累計，整輪取回時取齊就提早結束。", sameLine: false);

        var locked = running || roundActive || startRequested;
        using (ImRaii.Disabled(locked))
        {
            DrawQuotaTable();
            DrawQuotaAdd();
        }
    }

    private void DrawQuotaTable()
    {
        var entries = Config.Quotas;
        if (entries.Count == 0)
        {
            ImGui.TextDisabled("清單是空的。用下面的搜尋框找道具加入。");
            return;
        }

        if (!ImGui.BeginTable("##retainerQuotaTable", 4,
                              ImGuiTableFlags.RowBg | ImGuiTableFlags.BordersInnerH | ImGuiTableFlags.SizingStretchProp))
            return;

        ImGui.TableSetupColumn("道具", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("品質", ImGuiTableColumnFlags.WidthFixed, UiScale.Px(110f));
        ImGui.TableSetupColumn("還要取", ImGuiTableColumnFlags.WidthFixed, UiScale.Px(110f));
        ImGui.TableSetupColumn("##remove", ImGuiTableColumnFlags.WidthFixed, UiScale.Px(30f));
        ImGui.TableHeadersRow();

        RetainerRetrieveQuotaEntry? removing = null;
        var changed = false;
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            using var rowId = ImRaii.PushId(i);
            ImGui.TableNextRow();

            ImGui.TableNextColumn();
            ImGui.AlignTextToFramePadding();
            ImGui.TextUnformatted(ItemNames.Get(entry.ItemId));
            if (entry.Remaining <= 0)
            {
                ImGui.SameLine();
                ImGui.TextColored(TcUi.ToneColor(TcTone.Ok), "（已取齊）");
            }

            ImGui.TableNextColumn();
            ImGui.SetNextItemWidth(-1f);
            var quality = Math.Clamp((int)entry.Quality, 0, QualityLabels.Length - 1);
            if (ImGui.Combo("##quality", ref quality, QualityLabels, QualityLabels.Length))
            {
                entry.Quality = (RetainerRetrieveQuality)quality;
                changed = true;
            }

            ImGui.TableNextColumn();
            ImGui.SetNextItemWidth(-1f);
            var remaining = entry.Remaining;
            if (ImGui.InputInt("##remaining", ref remaining))
            {
                entry.Remaining = Math.Clamp(remaining, 0, 999_999);
                changed = true;
            }

            ImGui.TableNextColumn();
            if (ImGui.SmallButton("×")) removing = entry;
        }

        ImGui.EndTable();

        if (removing != null)
        {
            entries.Remove(removing);
            changed = true;
        }

        if (!changed) return;
        Plugin.Instance.Config.Save();
        Throttle.Reset("RetainerBatchRetrieve-Preview");
    }

    private void DrawQuotaAdd()
    {
        ImGui.SetNextItemWidth(UiScale.Px(320f));
        var search = quotaSearch;
        if (ImGui.InputTextWithHint("##retainerQuotaSearch", "搜尋道具名稱加入清單…", ref search, 64))
            quotaSearch = search;

        var trimmed = quotaSearch.Trim();
        if (trimmed != quotaSearchBuiltFor)
        {
            quotaSearchBuiltFor = trimmed;
            RebuildQuotaSearch(trimmed);
        }

        if (trimmed.Length == 0) return;
        if (quotaSearchResults.Count == 0)
        {
            ImGui.TextDisabled("沒有符合的道具。");
            return;
        }

        foreach (var (id, name) in quotaSearchResults)
        {
            using var rowId = ImRaii.PushId((int)id);
            var exists = QuotaContains(id);
            using (ImRaii.Disabled(exists))
            {
                if (ImGui.SmallButton("＋"))
                {
                    Config.Quotas.Add(new RetainerRetrieveQuotaEntry { ItemId = id, Quality = RetainerRetrieveQuality.Any, Remaining = 1 });
                    Plugin.Instance.Config.Save();
                    Throttle.Reset("RetainerBatchRetrieve-Preview");
                }
            }

            ImGui.SameLine();
            if (exists) ImGui.TextDisabled($"{name}（已在清單）");
            else ImGui.TextUnformatted(name);
        }
    }

    private void RebuildQuotaSearch(string text)
    {
        quotaSearchResults.Clear();
        if (text.Length == 0) return;

        if (itemNameIndex == null)
        {
            itemNameIndex = [];
            foreach (var row in Svc.Data.GetExcelSheet<Item>())
            {
                var name = row.Name.ExtractText();
                if (!string.IsNullOrWhiteSpace(name)) itemNameIndex.Add((row.RowId, name));
            }
        }

        foreach (var entry in itemNameIndex)
        {
            if (entry.Name.IndexOf(text, StringComparison.OrdinalIgnoreCase) < 0) continue;
            quotaSearchResults.Add(entry);
            if (quotaSearchResults.Count >= 20) break;
        }
    }
}
