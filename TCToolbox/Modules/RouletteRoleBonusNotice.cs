using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using Lumina.Excel.Sheets;
using TCToolbox.Core;

namespace TCToolbox.Modules;

/// <summary>
/// 隨機任務少數職能獎勵通知：勾選的隨機任務出現勾選職能的「少數職能獎勵」時，在聊天欄提示一次。
/// </summary>
/// <remarks>
/// 零 hook：每 <see cref="PollMs"/> 毫秒讀一次 <c>AgentContentsFinder.ContentRouletteRoleBonuses</c>（遊戲收到伺服器資料時自己寫的 11 格）。
/// 🔴 每次重取代理人、判 null，只抄 11 個位元組出來，不留任何指標。
/// 隨機任務名稱與格子位置都從 ContentRoulette 表讀，不寫死。
/// </remarks>
public sealed unsafe class RouletteRoleBonusNotice : TcModule
{
    public const string ModuleInternalName = "RouletteRoleBonusNotice";

    private const int PollMs = 2_000;

    public override string InternalName => ModuleInternalName;

    public override string DisplayName => "隨機任務少數職能獎勵通知";

    public override string Description =>
        "勾選的隨機任務出現「少數職能獎勵」（任務搜尋器裡的獎勵加成）且是你勾選的職能時，在聊天欄提示一次；" +
        "同一個隨機任務的獎勵職能沒變就不會再提示。只讀遊戲已經收到的資料，不會替你申請任務。";

    public override ModuleCategory Category => ModuleCategory.Combat;

    public override bool HasConfigUI => true;

    private RouletteRoleBonusNoticeConfig Config => Plugin.Instance.Config.RouletteRoleBonusNotice;

    private readonly RouletteRoleBonusTracker tracker = new();

    /// <summary>有少數職能獎勵欄位的隨機任務（依任務搜尋器的排序）。表在遊戲執行中不會變，啟用時讀一次。</summary>
    private List<(uint Id, string Name, byte Slot)> roulettes = [];

    private readonly List<RouletteWatch> watchScratch = [];

    // ↓ 只在框架執行緒讀寫。
    private readonly byte[] current = new byte[RouletteRole.SlotCount];
    private byte[]? lastRaw;
    private bool populated;
    private string? readError;
    private long nextPollMs;
    private bool readFailureLogged;
    private bool unknownValueLogged;

    protected override void OnEnable()
    {
        tracker.Reset();
        lastRaw = null;
        populated = false;
        readError = null;
        nextPollMs = 0;
        readFailureLogged = false;
        unknownValueLogged = false;
        Config.Roulettes ??= [];
        roulettes = LoadRoulettes();
        Svc.Framework.Update += OnUpdate;
    }

    protected override void OnDisable()
    {
        Svc.Framework.Update -= OnUpdate;
        tracker.Reset();
    }

    private static List<(uint, string, byte)> LoadRoulettes()
    {
        var list = new List<(uint Id, string Name, byte Slot, byte Sort)>();
        foreach (var row in Svc.Data.GetExcelSheet<ContentRoulette>())
        {
            var slot = row.ContentRouletteRoleBonus.RowId;
            if (slot == 0 || slot >= RouletteRole.SlotCount) continue;
            var name = row.Name.ExtractText();
            if (string.IsNullOrWhiteSpace(name)) continue;
            list.Add((row.RowId, name, (byte)slot, row.SortKey));
        }

        return list.OrderBy(r => r.Sort).ThenBy(r => r.Id).Select(r => (r.Id, r.Name, r.Slot)).ToList();
    }

    private void OnUpdate(IFramework framework)
    {
        var now = Environment.TickCount64;
        if (now < nextPollMs) return;
        nextPollMs = now + PollMs;
        if (!Svc.ClientState.IsLoggedIn) return;

        if (!TryRead(current, out var finderActive)) return;

        var isPopulated = RouletteRole.IsPopulated(current);
        if (lastRaw == null || !current.AsSpan().SequenceEqual(lastRaw))
        {
            LogChange(finderActive, isPopulated);
            lastRaw = (byte[])current.Clone();
        }

        populated = isPopulated;

        watchScratch.Clear();
        foreach (var (id, _, slot) in roulettes)
        {
            if (Config.Roulettes.Contains(id)) watchScratch.Add(new RouletteWatch(id, slot));
        }

        var hits = tracker.Update(current, watchScratch, RoleWanted);
        if (hits.Count == 0) return;

        var parts = hits.Select(h => $"{NameOf(h.RouletteId)}（{RouletteRole.Name(h.Role)}）");
        Svc.Chat.Print($"[TC Toolbox] 少數職能獎勵：{string.Join("、", parts)}");
    }

    private bool RoleWanted(byte role) => role switch
    {
        RouletteRole.Tank => Config.Tank,
        RouletteRole.Healer => Config.Healer,
        RouletteRole.Dps => Config.Dps,
        _ => false,
    };

    private string NameOf(uint rouletteId)
    {
        foreach (var r in roulettes)
        {
            if (r.Id == rouletteId) return r.Name;
        }

        return rouletteId.ToString();
    }

    /// <summary>抄出 11 格。讀不到就回 false（只記一次 log）。</summary>
    private bool TryRead(Span<byte> dest, out bool finderActive)
    {
        finderActive = false;
        try
        {
            // CS 的 Instance() 解不出位址會擲例外而不是回 null：兩種都接。
            var agent = AgentContentsFinder.Instance();
            if (agent == null)
            {
                readError = "讀不到任務搜尋器的資料";
                return false;
            }

            var slots = agent->ContentRouletteRoleBonuses;
            if (slots.Length != RouletteRole.SlotCount)
            {
                ReportReadFailure($"格數是 {slots.Length}，預期 {RouletteRole.SlotCount}");
                return false;
            }

            for (var i = 0; i < slots.Length; i++) dest[i] = (byte)slots[i];
            finderActive = agent->IsAgentActive();
            readError = null;
            return true;
        }
        catch (Exception ex)
        {
            ReportReadFailure(ex.GetType().Name);
            return false;
        }
    }

    private void ReportReadFailure(string why)
    {
        readError = $"讀不到任務搜尋器的資料（{why}）";
        if (readFailureLogged) return;
        readFailureLogged = true;
        Svc.Log.Warning($"[{ModuleInternalName}] {readError}（之後不再記）");
    }

    /// <summary>
    /// 值改變時記一行 Information：回答「任務搜尋器沒開時會不會更新」與「格子值是不是都在 0～3」。
    /// 實機答完後降成 Debug。
    /// </summary>
    private void LogChange(bool finderActive, bool isPopulated)
    {
        var raw = string.Join(",", current);
        if (!isPopulated)
        {
            Svc.Log.Information($"[{ModuleInternalName}] 少數職能獎勵還沒收到（11 格全 0）；任務搜尋器{(finderActive ? "開著" : "關著")}");
            return;
        }

        var changes = new List<string>();
        foreach (var (_, name, slot) in roulettes)
        {
            var before = lastRaw != null && RouletteRole.IsPopulated(lastRaw) ? RouletteRole.Name(lastRaw[slot]) : "?";
            var after = RouletteRole.Name(current[slot]);
            if (before != after) changes.Add($"{name} {before}→{after}");
        }

        Svc.Log.Information(
            $"[{ModuleInternalName}] 少數職能獎勵變動：原始 [{raw}]；任務搜尋器{(finderActive ? "開著" : "關著")}；" +
            (changes.Count > 0 ? string.Join("、", changes) : "隨機任務欄位都沒變（只有索引 0 變）"));

        if (!unknownValueLogged && current.Any(v => !RouletteRole.IsKnown(v)))
        {
            unknownValueLogged = true;
            Svc.Log.Information($"[{ModuleInternalName}] 出現 0～3 以外的值：[{raw}]（顯示成「?」、不提示）");
        }
    }

    public override ModuleNotice? RowNotice
    {
        get
        {
            if (!IsEnabled) return null;
            if (readError != null)
                return new ModuleNotice(ModuleNoticeLevel.Warning, "讀不到獎勵資料", readError);
            if (Config.Roulettes.Count == 0)
                return new ModuleNotice(ModuleNoticeLevel.Unknown, "還沒勾選隨機任務", "展開設定勾選要通知的隨機任務。");
            if (!Config.Tank && !Config.Healer && !Config.Dps)
                return new ModuleNotice(ModuleNoticeLevel.Unknown, "還沒勾選職能", "展開設定勾選要通知的職能。");
            if (!populated)
                return new ModuleNotice(ModuleNoticeLevel.Unknown, "還沒收到獎勵資料", "遊戲收到伺服器的少數職能獎勵資料後才會開始判斷。");
            return null;
        }
    }

    private static readonly Vector4 BonusColor = new(0.55f, 0.85f, 0.55f, 1f);

    public override void DrawConfig()
    {
        var changed = false;
        ImGui.TextUnformatted("要通知的職能：");
        ImGui.SameLine();
        var tank = Config.Tank;
        if (ImGui.Checkbox("防護職業##rrbTank", ref tank))
        {
            Config.Tank = tank;
            changed = true;
        }

        ImGui.SameLine();
        var healer = Config.Healer;
        if (ImGui.Checkbox("治療職業##rrbHealer", ref healer))
        {
            Config.Healer = healer;
            changed = true;
        }

        ImGui.SameLine();
        var dps = Config.Dps;
        if (ImGui.Checkbox("進攻職業##rrbDps", ref dps))
        {
            Config.Dps = dps;
            changed = true;
        }

        if (roulettes.Count == 0)
        {
            ImGui.TextDisabled(IsEnabled ? "隨機任務表裡沒有找到有少數職能獎勵的項目。" : "啟用後列出隨機任務。");
            if (changed) Plugin.Instance.Config.Save();
            return;
        }

        if (!populated) ImGui.TextDisabled("目前獎勵：還沒收到資料（顯示「?」）。");

        if (ImGui.BeginTable("##rrbTable", 2, ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp))
        {
            try
            {
                ImGui.TableSetupColumn("隨機任務", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("目前獎勵", ImGuiTableColumnFlags.WidthFixed, UiScale.Px(90f));
                ImGui.TableHeadersRow();

                foreach (var (id, name, slot) in roulettes)
                {
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    var on = Config.Roulettes.Contains(id);
                    if (ImGui.Checkbox($"{name}##rrb{id}", ref on))
                    {
                        if (on) Config.Roulettes.Add(id);
                        else Config.Roulettes.Remove(id);
                        changed = true;
                    }

                    ImGui.TableNextColumn();
                    var role = current[slot];
                    if (!populated || !RouletteRole.IsKnown(role)) ImGui.TextDisabled("?");
                    else if (role == RouletteRole.None) ImGui.TextDisabled("—");
                    else ImGui.TextColored(BonusColor, RouletteRole.Name(role));
                }
            }
            finally
            {
                ImGui.EndTable();
            }
        }

        if (changed) Plugin.Instance.Config.Save();
    }
}
