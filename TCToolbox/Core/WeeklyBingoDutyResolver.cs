using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Lumina.Excel.Sheets;

namespace TCToolbox.Core;

/// <summary>天書格子解析的結果種類。<see cref="None"/> 是零值，<c>default</c> 落在「解析不出來」是刻意的。</summary>
public enum BingoTargetKind
{
    /// <summary>對不到；<b>不可以</b>拿去開任何副本。</summary>
    None = 0,

    /// <summary>單一副本（ContentFinderCondition RowId）。</summary>
    Duty = 1,

    /// <summary>輪盤（ContentRoulette RowId）。</summary>
    Roulette = 2,
}

/// <summary>一個天書格子解析後要開什麼。</summary>
/// <param name="Kind">解析結果種類。</param>
/// <param name="Id">副本或輪盤的 RowId；<see cref="BingoTargetKind.None"/> 時恆為 0。</param>
/// <param name="Name">解析到的名稱，給 UI 與 log 用。</param>
/// <param name="Reason">解析不出來的原因（成功時為空字串）。</param>
public readonly record struct BingoTarget(BingoTargetKind Kind, uint Id, string Name, string Reason)
{
    public static BingoTarget Fail(string reason) => new(BingoTargetKind.None, 0, string.Empty, reason);

    public bool IsResolved => Kind != BingoTargetKind.None;
}

/// <summary>
/// 把天書（<c>WeeklyBingo</c>）某一格對應到「該開哪個副本／輪盤」。
/// </summary>
/// <remarks>
/// 做法是<b>資料驅動</b>：用 <c>WeeklyBingoText</c> 的描述字串去比對
/// <c>ContentUICategory.Name</c> / <c>ContentFinderCondition.Name</c>，比對一律要求<b>完全相等</b>。
/// 完全相等是關鍵：零式的名稱是「零式萬魔殿 邊境之獄3」，前綴就不同，不可能誤中。
/// 🔴 對不到就回 <see cref="BingoTargetKind.None"/>，呼叫端<b>不准</b>拿「可能是」的副本去開。
/// </remarks>
public static class WeeklyBingoDutyResolver
{
    /// <summary>
    /// Type 3（特殊內容）裡走輪盤的兩格，鍵是 <c>WeeklyBingoOrderData</c> 的 RowId。
    /// </summary>
    /// <remarks>
    /// 呼叫時另外過一道<b>名稱閘門</b>（天書描述必須是輪盤名稱的子字串），
    /// 所以將來若列號位移，結果是「不開」而不是「開錯」。
    /// </remarks>
    private static readonly Dictionary<uint, byte> RouletteByOrderRow = new()
    {
        [52] = 40, // 水晶衝突
        [54] = 7,  // 紛爭前線
    };

    /// <summary>等級區間類的格子 → 該找哪種 <c>ContentType</c>。Type 是遊戲自己的分類欄位，比描述字串穩定。</summary>
    private static readonly Dictionary<int, uint> ContentTypeByBingoType = new()
    {
        [1] = 2, // 指定等級迷宮
        [2] = 2, // 區間迷宮
        [5] = 2, // 多段區間迷宮
        [6] = 2, // 若干個上限等級的迷宮
        [7] = 4, // 討伐殲滅戰
        [8] = 5, // 台服描述「團隊任務」＝ 24 人大型任務
        [9] = 5, // 台服描述「大型任務」＝ 8 人團隊任務
    };

    /// <summary>
    /// Type 8/9 要再用人數區分：<c>ContentMemberType</c> 4 = 24 人（水晶塔／虛無方舟…），
    /// 3 = 8 人（巴哈姆特／伊甸／萬魔殿…）。
    /// </summary>
    /// <remarks>
    /// ⚠️ 台服的字面用詞和 <c>ContentUICategory</c> 對得上但和 <c>ContentType</c> 對不上
    /// （<c>ContentType</c> 5 的名字是「大型任務」卻同時含 8 人與 24 人），所以這裡不看名稱只看人數。
    /// </remarks>
    private static readonly Dictionary<int, uint> MemberTypeByBingoType = new()
    {
        [8] = 4,
        [9] = 3,
    };

    /// <summary>描述裡的「A-B」區間，例如「51-59級迷宮」。</summary>
    private static readonly Regex RangePattern = new(@"(\d+)\s*-\s*(\d+)", RegexOptions.Compiled);

    /// <summary>描述裡的任一數字。</summary>
    private static readonly Regex NumberPattern = new(@"\d+", RegexOptions.Compiled);

    /// <summary>描述結尾的「…<起始層>-<結束層>」或「…<層>」，例如「萬魔殿 邊境之獄3-4」。</summary>
    private static readonly Regex TrailingIndexPattern = new(@"^(.*?)(\d+)(?:\s*-\s*\d+)?$", RegexOptions.Compiled);

    private static readonly Dictionary<uint, BingoTarget> Cache = [];

    private static readonly Dictionary<uint, IReadOnlyList<uint>> BandCache = [];

    private static readonly Dictionary<uint, IReadOnlyList<uint>> MultiCache = [];

    private static List<ContentFinderCondition>? sortedDuties;

    /// <summary>所有有名字的副本，依 <c>SortKey</c> 排序（＝任務搜尋器裡的順序）。</summary>
    private static List<ContentFinderCondition> Duties =>
        sortedDuties ??= Svc.Data.GetExcelSheet<ContentFinderCondition>()
            .Where(c => c.RowId != 0 && c.Name.ExtractText().Length > 0)
            .OrderBy(c => c.SortKey)
            .ToList();

    /// <summary>清掉快取（切換語言／重新載入資料表時用）。</summary>
    public static void ClearCache()
    {
        Cache.Clear();
        BandCache.Clear();
        MultiCache.Clear();
        sortedDuties = null;
    }

    /// <summary>
    /// 解析 <c>WeeklyBingoOrderData</c> 的某一列要開什麼。結果會快取（資料表不會在執行期變動）。
    /// </summary>
    public static BingoTarget Resolve(uint orderRowId)
    {
        if (Cache.TryGetValue(orderRowId, out var cached)) return cached;

        BingoTarget result;
        try
        {
            result = ResolveCore(orderRowId);
        }
        catch (Exception ex)
        {
            Svc.Log.Error(ex, $"[WeeklyBingoDutyResolver] 解析第 {orderRowId} 列時發生例外");
            result = BingoTarget.Fail("解析時發生例外，詳見 log");
        }

        Cache[orderRowId] = result;
        return result;
    }

    /// <summary>取得某一列的天書敘述（給 UI 顯示用）；沒有就回空字串。</summary>
    /// <remarks>
    /// <c>Text</c> 連到第 0 列＝沒有敘述：那一列是資料表的空白列（台服內容是日文佔位「ダミー」），
    /// 單一副本型（Type 0）的格子全部連到它，名稱要從解析出的副本取，見 <see cref="GetDisplayName"/>。
    /// </remarks>
    public static string GetDescription(uint orderRowId)
    {
        var order = Svc.Data.GetExcelSheet<WeeklyBingoOrderData>().GetRowOrDefault(orderRowId);
        if (order is null || order.Value.Text.RowId == 0) return string.Empty;
        return order.Value.Text.ValueNullable?.Description.ExtractText().Trim() ?? string.Empty;
    }

    /// <summary>給使用者看的格子名稱：天書敘述 → 對到的副本／輪盤名稱 → 「第 N 格」。</summary>
    /// <param name="slot">從 0 起算的格子編號。</param>
    public static string GetDisplayName(uint orderRowId, int slot)
    {
        var description = GetDescription(orderRowId);
        if (description.Length > 0) return description;

        var target = Resolve(orderRowId);
        return target.IsResolved && target.Name.Length > 0 ? target.Name : $"第 {slot + 1} 格";
    }

    private static BingoTarget ResolveCore(uint orderRowId)
    {
        var order = Svc.Data.GetExcelSheet<WeeklyBingoOrderData>().GetRowOrDefault(orderRowId);
        if (order is null)
            return BingoTarget.Fail($"WeeklyBingoOrderData 沒有第 {orderRowId} 列");

        var row = order.Value;
        var bingoType = (int)row.Type;
        var data = row.Data.RowId;
        var description = row.Text.ValueNullable?.Description.ExtractText().Trim() ?? string.Empty;

        // 輪盤優先：水晶衝突／紛爭前線的個別地圖無法單獨排隊，只能走輪盤。
        if (RouletteByOrderRow.TryGetValue(orderRowId, out var rouletteId))
            return ResolveRoulette(rouletteId, description);

        return bingoType switch
        {
            0 => ResolveByInstanceContent(data),
            3 => ResolveSpecial(description),
            4 => ResolveRaidGroup(description),
            _ => ResolveByLevelBand(bingoType, description),
        };
    }

    /// <summary>Type 0：<c>Data</c> 直接是 InstanceContent 的 RowId，走身分比對，沒有猜的成分。</summary>
    private static BingoTarget ResolveByInstanceContent(uint instanceContentId)
    {
        if (instanceContentId == 0)
            return BingoTarget.Fail("這一列沒有指定內容（Data = 0）");

        // ContentLinkType 1 才是 InstanceContent；不設這個條件會和其他連結種類的 RowId 撞號。
        var hits = Duties.Where(c => c.ContentLinkType == 1 && c.Content.RowId == instanceContentId).ToList();

        if (hits.Count == 1)
            return new BingoTarget(BingoTargetKind.Duty, hits[0].RowId, hits[0].Name.ExtractText(), string.Empty);

        return BingoTarget.Fail(hits.Count == 0
            ? $"台服沒有 InstanceContent {instanceContentId} 對應的副本（內容可能已下架）"
            : $"InstanceContent {instanceContentId} 對到 {hits.Count} 個副本，無法判斷要開哪個");
    }

    /// <summary>
    /// Type 3：特殊內容。只支援「描述完全等於某個 <c>ContentType</c> 名稱」這一種
    /// （台服 7.20 只有「深層迷宮」命中）。
    /// </summary>
    /// <remarks>
    /// 「寶物庫」根本不能從任務搜尋器排隊，「烈羽爭鋒」在台服對不到可靠的資料側關聯，兩者一律不開。
    /// 這是刻意的取捨：少開一格的代價是使用者自己去搜尋器點，開錯的代價是真的浪費一趟。
    /// </remarks>
    private static BingoTarget ResolveSpecial(string description)
    {
        if (description.Length == 0)
            return BingoTarget.Fail("天書描述是空的");

        var contentTypes = Svc.Data.GetExcelSheet<ContentType>()
            .Where(t => t.RowId != 0 && t.Name.ExtractText() == description)
            .ToList();

        if (contentTypes.Count == 1)
        {
            var first = Duties.FirstOrDefault(c => c.ContentType.RowId == contentTypes[0].RowId);
            if (first.RowId != 0)
                return new BingoTarget(BingoTargetKind.Duty, first.RowId, first.Name.ExtractText(), string.Empty);
        }

        return BingoTarget.Fail($"「{description}」沒有可以直接開啟的對應項目");
    }

    /// <summary>
    /// Type 4：指定的團隊／大型任務。兩條資料驅動的路，都要求<b>完全相等</b>。
    /// </summary>
    private static BingoTarget ResolveRaidGroup(string description)
    {
        if (description.Length == 0)
            return BingoTarget.Fail("天書描述是空的（此項目台服尚未開放）");

        // (a) 描述整串等於某個任務搜尋器分類名，例如「團隊任務（新生艾奧傑亞）」。
        var categories = Svc.Data.GetExcelSheet<ContentUICategory>()
            .Where(c => c.RowId != 0 && c.Name.ExtractText() == description)
            .ToList();

        if (categories.Count == 1)
        {
            var first = Duties.FirstOrDefault(c => c.ContentUICategory.RowId == categories[0].RowId);
            if (first.RowId != 0)
                return new BingoTarget(BingoTargetKind.Duty, first.RowId, first.Name.ExtractText(), string.Empty);
        }

        // (b) 描述是「<前綴><起始層>-<結束層>」，用「<前綴><起始層>」跟副本名稱完全比對。
        //     完全比對是零式防線：零式的名稱多了「零式」兩個字，前綴就不同。
        var match = TrailingIndexPattern.Match(description);
        if (match.Success)
        {
            var wanted = match.Groups[1].Value + match.Groups[2].Value;
            var exact = Duties.Where(c => c.Name.ExtractText() == wanted).ToList();
            if (exact.Count == 1)
                return new BingoTarget(BingoTargetKind.Duty, exact[0].RowId, exact[0].Name.ExtractText(), string.Empty);

            if (exact.Count > 1)
                return BingoTarget.Fail($"「{wanted}」對到 {exact.Count} 個同名副本，無法判斷");
        }

        return BingoTarget.Fail($"「{description}」對不到任何副本");
    }

    /// <summary>
    /// Type 1/2/5/6/7/8/9：等級區間類。等級範圍直接從天書描述裡的數字取，
    /// 不用寫死公式（DR 的公式在台服兩端各差一）。
    /// </summary>
    private static BingoTarget ResolveByLevelBand(int bingoType, string description)
    {
        if (!ContentTypeByBingoType.TryGetValue(bingoType, out var contentType))
            return BingoTarget.Fail($"不支援的天書項目類型 {bingoType}");

        if (description.Length == 0)
            return BingoTarget.Fail("天書描述是空的");

        var levels = ParseLevels(description);
        if (levels is null)
            return BingoTarget.Fail($"「{description}」取不到等級範圍");

        MemberTypeByBingoType.TryGetValue(bingoType, out var memberType);

        var pick = Duties.FirstOrDefault(c => InLevelBand(c, contentType, levels, memberType));

        if (pick.RowId == 0)
            return BingoTarget.Fail($"「{description}」在台服找不到符合的副本");

        return new BingoTarget(BingoTargetKind.Duty, pick.RowId, pick.Name.ExtractText(), string.Empty);
    }

    /// <summary>
    /// 等級區間類格子符合條件的全部副本（RowId），依任務搜尋器順序；<see cref="Resolve"/> 挑的就是第一個。
    /// 不是等級區間類的格子（輪盤、Type 0／3／4）或對不到任何副本時回空清單。結果會快取。
    /// </summary>
    public static IReadOnlyList<uint> GetLevelBandCandidates(uint orderRowId)
    {
        if (BandCache.TryGetValue(orderRowId, out var cached)) return cached;

        IReadOnlyList<uint> result;
        try
        {
            result = LevelBandCandidatesCore(orderRowId);
        }
        catch (Exception ex)
        {
            Svc.Log.Error(ex, $"[WeeklyBingoDutyResolver] 列出第 {orderRowId} 列的等級區間副本時發生例外");
            result = [];
        }

        BandCache[orderRowId] = result;
        return result;
    }

    /// <summary>
    /// 一格可以用哪幾個副本完成：等級區間類同 <see cref="GetLevelBandCandidates"/>；
    /// Type 4（「<名稱>1-4」、「團隊任務（<資料片>）」）照遊戲自己的 <c>WeeklyBingoMultipleOrder</c> 展開成每一個副本。
    /// 單一副本格、輪盤、對不到的格子回空清單。依任務搜尋器順序；結果會快取。
    /// </summary>
    public static IReadOnlyList<uint> GetCandidates(uint orderRowId)
    {
        var band = GetLevelBandCandidates(orderRowId);
        if (band.Count > 0) return band;

        if (MultiCache.TryGetValue(orderRowId, out var cached)) return cached;

        IReadOnlyList<uint> result;
        try
        {
            result = MultipleOrderCandidatesCore(orderRowId);
        }
        catch (Exception ex)
        {
            Svc.Log.Error(ex, $"[WeeklyBingoDutyResolver] 展開第 {orderRowId} 列的多副本格時發生例外");
            result = [];
        }

        MultiCache[orderRowId] = result;
        return result;
    }

    /// <summary>
    /// Type 4 的 <c>Data</c> 指到 <c>WeeklyBingoMultipleOrder</c>，該列的 <c>Content</c> 是副本內容（InstanceContent）清單。
    /// 每一項要恰好對到一個副本才收；一個都對不到回空清單（呼叫端退回單一副本的判定）。
    /// </summary>
    private static IReadOnlyList<uint> MultipleOrderCandidatesCore(uint orderRowId)
    {
        if (RouletteByOrderRow.ContainsKey(orderRowId)) return [];

        var order = Svc.Data.GetExcelSheet<WeeklyBingoOrderData>().GetRowOrDefault(orderRowId);
        if (order is null || order.Value.Type != 4) return [];

        var multi = Svc.Data.GetExcelSheet<WeeklyBingoMultipleOrder>().GetRowOrDefault(order.Value.Data.RowId);
        if (multi is null) return [];

        var wanted = new HashSet<uint>();
        foreach (var content in multi.Value.Content)
        {
            if (content.RowId != 0) wanted.Add(content.RowId);
        }

        var hits = Duties.Where(c => c.ContentLinkType == 1 && wanted.Contains(c.Content.RowId))
                         .Select(c => (Cfc: c.RowId, Content: c.Content.RowId))
                         .ToList();

        // 同一個副本內容對到兩個副本＝無法判斷，那一項整個不收。
        return hits.Where(h => hits.Count(o => o.Content == h.Content) == 1).Select(h => h.Cfc).ToList();
    }

    /// <summary>與 <see cref="ResolveCore"/> 的分派同一順序：輪盤格先排除，其餘只有等級區間類的 Type 會有結果。</summary>
    private static IReadOnlyList<uint> LevelBandCandidatesCore(uint orderRowId)
    {
        if (RouletteByOrderRow.ContainsKey(orderRowId)) return [];

        var order = Svc.Data.GetExcelSheet<WeeklyBingoOrderData>().GetRowOrDefault(orderRowId);
        if (order is null) return [];

        var bingoType = (int)order.Value.Type;
        if (!ContentTypeByBingoType.TryGetValue(bingoType, out var contentType)) return [];

        var description = order.Value.Text.ValueNullable?.Description.ExtractText().Trim() ?? string.Empty;
        if (description.Length == 0 || ParseLevels(description) is not { } levels) return [];

        MemberTypeByBingoType.TryGetValue(bingoType, out var memberType);
        return Duties.Where(c => InLevelBand(c, contentType, levels, memberType)).Select(c => c.RowId).ToList();
    }

    private static bool InLevelBand(ContentFinderCondition c, uint contentType, HashSet<int> levels, uint memberType) =>
        c.ContentType.RowId == contentType &&
        !c.HighEndDuty &&
        levels.Contains(c.ClassJobLevelRequired) &&
        (memberType == 0 || c.ContentMemberType.RowId == memberType);

    /// <summary>
    /// 從天書描述裡拆出等級集合。「A-B」當閉區間，落單的數字當單點。
    /// 「51-59級/61-69級/71-79級迷宮」→ 三段聯集；「50或60級迷宮」→ {50, 60}；「90級迷宮」→ {90}。
    /// </summary>
    private static HashSet<int>? ParseLevels(string description)
    {
        var levels = new HashSet<int>();
        var consumed = new List<(int Start, int End)>();

        foreach (Match m in RangePattern.Matches(description))
        {
            if (!int.TryParse(m.Groups[1].Value, out var low)) return null;
            if (!int.TryParse(m.Groups[2].Value, out var high)) return null;
            if (low < 1 || high < low || high > 999) return null;

            for (var lv = low; lv <= high; lv++)
                levels.Add(lv);

            consumed.Add((m.Index, m.Index + m.Length));
        }

        foreach (Match m in NumberPattern.Matches(description))
        {
            if (consumed.Any(span => m.Index >= span.Start && m.Index < span.End)) continue;
            if (!int.TryParse(m.Value, out var lv)) return null;
            if (lv is < 1 or > 999) return null;
            levels.Add(lv);
        }

        return levels.Count > 0 ? levels : null;
    }

    /// <summary>輪盤：先過名稱閘門，對不上就寧可不開。</summary>
    private static BingoTarget ResolveRoulette(byte rouletteId, string description)
    {
        var roulette = Svc.Data.GetExcelSheet<ContentRoulette>().GetRowOrDefault(rouletteId);
        var name = roulette?.Name.ExtractText() ?? string.Empty;

        if (name.Length == 0)
            return BingoTarget.Fail($"台服沒有 ContentRoulette {rouletteId}");

        // 天書描述必須是輪盤名稱的一部分（「水晶衝突」⊂「水晶衝突（練習賽）」、
        // 「紛爭前線」⊂「每日挑戰：紛爭前線」）。將來列號位移時這裡會擋下來。
        if (description.Length == 0 || !name.Contains(description, StringComparison.Ordinal))
            return BingoTarget.Fail($"輪盤名稱閘門不通過：天書寫「{description}」，ContentRoulette {rouletteId} 是「{name}」");

        return new BingoTarget(BingoTargetKind.Roulette, rouletteId, name, string.Empty);
    }
}
