using System.Collections.Generic;
using System.Linq;
using Lumina.Excel.Sheets;

namespace TCToolbox.Core;

/// <summary>副本的劇情輔助器與解除限制相關資料，全部從遊戲資料表即時查，不寫死。</summary>
/// <remarks>只在框架執行緒上呼叫（快取沒有鎖）。</remarks>
internal static class DutySupportData
{
    /// <summary>ContentFinderCondition RowId → 有沒有劇情輔助器。資料表在執行期不會變，建一次就好。</summary>
    private static Dictionary<uint, bool>? supportByCfc;

    private static uint? currentExVersion;

    /// <summary>這個副本能不能用劇情輔助器進入（判準與 AutoDuty 自己的相同）。</summary>
    public static bool HasSupportMode(uint cfcId)
    {
        supportByCfc ??= BuildSupportMap();
        return supportByCfc.TryGetValue(cfcId, out var has) && has;
    }

    /// <summary>副本所在的區域（TerritoryType RowId），AutoDuty 的端點都以它為鍵；<c>0</c>＝查不到。</summary>
    public static uint GetTerritoryType(uint cfcId) =>
        Svc.Data.GetExcelSheet<ContentFinderCondition>().GetRowOrDefault(cfcId)?.TerritoryType.RowId ?? 0;

    /// <summary>副本要求的職業等級；<c>0</c>＝查不到。</summary>
    public static int GetRequiredLevel(uint cfcId) =>
        Svc.Data.GetExcelSheet<ContentFinderCondition>().GetRowOrDefault(cfcId)?.ClassJobLevelRequired ?? 0;

    /// <summary>副本要求的平均品級；<c>0</c>＝沒有要求或查不到。</summary>
    public static int GetItemLevelRequired(uint cfcId) =>
        Svc.Data.GetExcelSheet<ContentFinderCondition>().GetRowOrDefault(cfcId)?.ItemLevelRequired ?? 0;

    /// <summary>現行資料片＝ExVersion 表的最大列號（不寫死，改版加新資料片時自己跟上）。</summary>
    public static uint CurrentExVersion =>
        currentExVersion ??= Svc.Data.GetExcelSheet<ExVersion>().Select(e => e.RowId).DefaultIfEmpty(0u).Max();

    /// <summary>這個副本能不能用解除限制單人跑（判準見 <see cref="BingoAutoDutyRules.IsUnsyncCandidate"/>）。</summary>
    public static bool IsUnsyncCandidate(uint cfcId)
    {
        if (Svc.Data.GetExcelSheet<ContentFinderCondition>().GetRowOrDefault(cfcId) is not { } row) return false;

        var exVersion = row.TerritoryType.ValueNullable?.ExVersion.RowId ?? uint.MaxValue;
        return BingoAutoDutyRules.IsUnsyncCandidate(row.ContentType.RowId, row.AllowUndersized, exVersion, CurrentExVersion);
    }

    /// <summary>解除限制時交給 AutoDuty 的任務模式名；不能解除限制的分類回 <see langword="null"/>。</summary>
    public static string? GetUnsyncDutyMode(uint cfcId) =>
        Svc.Data.GetExcelSheet<ContentFinderCondition>().GetRowOrDefault(cfcId) is { } row
            ? BingoAutoDutyRules.UnsyncDutyMode(row.ContentType.RowId)
            : null;

    /// <summary>是不是 24 人副本（ContentMemberType 4）。</summary>
    public static bool IsFullParty24(uint cfcId) =>
        Svc.Data.GetExcelSheet<ContentFinderCondition>().GetRowOrDefault(cfcId)?.ContentMemberType.RowId == 4;

    /// <summary>副本內容（InstanceContent）的 RowId；連到的不是 InstanceContent 或查不到回 0。</summary>
    public static uint GetInstanceContentId(uint cfcId) =>
        Svc.Data.GetExcelSheet<ContentFinderCondition>().GetRowOrDefault(cfcId) is { ContentLinkType: 1 } row
            ? row.Content.RowId
            : 0;

    /// <summary>副本名稱；查不到回空字串。</summary>
    public static string GetDutyName(uint cfcId) =>
        Svc.Data.GetExcelSheet<ContentFinderCondition>().GetRowOrDefault(cfcId)?.Name.ExtractText() ?? string.Empty;

    private static Dictionary<uint, bool> BuildSupportMap()
    {
        var map = new Dictionary<uint, bool>();
        var duties = Svc.Data.GetExcelSheet<ContentFinderCondition>();
        var participants = Svc.Data.GetSubrowExcelSheet<DawnContentParticipable>();

        // AutoDuty 對每個副本只看「第一筆」指到它的 DawnContent，這裡照同樣的列序、同樣只看第一筆。
        foreach (var dawn in Svc.Data.GetExcelSheet<DawnContent>())
        {
            var cfcId = dawn.Content.RowId;
            if (cfcId == 0 || map.ContainsKey(cfcId)) continue;

            var exVersion = duties.GetRowOrDefault(cfcId)?.TerritoryType.ValueNullable?.ExVersion.RowId ?? uint.MaxValue;
            participants.TryGetSubrowCount(dawn.RowId, out var subrows);
            map[cfcId] = BingoAutoDutyRules.IsSupportRow(dawn.RowId, exVersion, subrows);
        }

        return map;
    }
}
