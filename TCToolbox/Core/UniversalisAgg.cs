using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace TCToolbox.Core;

/// <summary>aggregated 回應裡一件道具的原始 result 元素（UTF-8；建好之後不改，跨執行緒共用）。</summary>
/// <param name="HasData">見 <see cref="UniversalisAgg.HasAnyData"/>；只用於量測，不影響查表。</param>
public readonly record struct UniversalisAggElement(uint ItemId, byte[] Raw, bool HasData = true);

/// <summary>
/// Universalis <c>/api/v2/aggregated/{世界}/{道具…}</c> 的唯一解析器：拆出每件的原始元素與 failedItems；
/// 各用途再從原始元素投影（<see cref="MarketPriceBook"/>、<see cref="VentureValueMath"/>）。
/// </summary>
/// <remarks>純邏輯、不碰 Dalamud，離線探針直接編本檔。</remarks>
public static class UniversalisAgg
{
    /// <summary>聚合端點一次最多幾件（伺服端 <c>Take(100)</c>）。</summary>
    public const int MaxItemsPerRequest = 100;

    /// <returns>false＝回應形狀不對（不是物件、沒有 results 陣列、JSON 壞了）。</returns>
    public static bool TryParse(ReadOnlySpan<byte> utf8, out List<UniversalisAggElement> results, out List<uint> failedItems)
    {
        results = [];
        failedItems = [];
        if (utf8.Length >= 3 && utf8[0] == 0xEF && utf8[1] == 0xBB && utf8[2] == 0xBF) utf8 = utf8[3..];

        JsonDocument? document;
        try
        {
            var reader = new Utf8JsonReader(utf8);
            if (!JsonDocument.TryParseValue(ref reader, out document)) return false;
        }
        catch (JsonException)
        {
            return false;
        }

        using (document)
        {
            var root = document!.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (!root.TryGetProperty("results", out var arr) || arr.ValueKind != JsonValueKind.Array) return false;

            foreach (var r in arr.EnumerateArray())
            {
                if (r.ValueKind != JsonValueKind.Object) continue;
                if (!r.TryGetProperty("itemId", out var idElement) || !idElement.TryGetUInt32(out var itemId)) continue;
                results.Add(new UniversalisAggElement(itemId, JsonMarshal.GetRawUtf8Value(r).ToArray(), HasAnyData(r)));
            }

            if (root.TryGetProperty("failedItems", out var failed) && failed.ValueKind == JsonValueKind.Array)
            {
                foreach (var f in failed.EnumerateArray())
                {
                    if (f.TryGetUInt32(out var id)) failedItems.Add(id);
                }
            }
        }

        return true;
    }

    private static readonly string[] Qualities = ["nq", "hq"];
    private static readonly string[] Scopes = ["world", "dc", "region"];

    /// <summary>
    /// 這件有沒有任何一筆價格或成交：判準對齊 PriceInsight <c>MarketBoardData.HasAnyData</c>
    /// （nq／hq 的最低價、最近成交有 price，或平均價、日銷量大於 0；三個範圍任一處）。
    /// </summary>
    public static bool HasAnyData(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object) return false;
        foreach (var quality in Qualities)
        {
            if (!result.TryGetProperty(quality, out var q) || q.ValueKind != JsonValueKind.Object) continue;
            if (AnyScope(q, "minListing", "price", false) || AnyScope(q, "recentPurchase", "price", false)
                || AnyScope(q, "averageSalePrice", "price", true) || AnyScope(q, "dailySaleVelocity", "quantity", true))
                return true;
        }

        return false;
    }

    private static bool AnyScope(JsonElement quality, string group, string field, bool mustBePositive)
    {
        if (!quality.TryGetProperty(group, out var g) || g.ValueKind != JsonValueKind.Object) return false;
        foreach (var scope in Scopes)
        {
            if (!g.TryGetProperty(scope, out var s) || s.ValueKind != JsonValueKind.Object) continue;
            if (!s.TryGetProperty(field, out var v) || v.ValueKind != JsonValueKind.Number) continue;
            if (!mustBePositive || (v.TryGetDouble(out var d) && d > 0)) return true;
        }

        return false;
    }

    /// <summary>解析一個原始元素並交給投影；元素壞了回 <paramref name="fallback"/>。</summary>
    public static T Project<T>(byte[] raw, Func<JsonElement, T> projection, T fallback)
    {
        try
        {
            using var doc = JsonDocument.Parse(raw);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? projection(doc.RootElement) : fallback;
        }
        catch (JsonException)
        {
            return fallback;
        }
    }

    /// <summary><c>{nq|hq}.{group}.world.{field}</c> 是數字就取出。</summary>
    public static bool TryWorld(JsonElement quality, string group, string field, out JsonElement value)
    {
        value = default;
        if (quality.ValueKind != JsonValueKind.Object) return false;
        if (!quality.TryGetProperty(group, out var g) || g.ValueKind != JsonValueKind.Object) return false;
        if (!g.TryGetProperty("world", out var w) || w.ValueKind != JsonValueKind.Object) return false;
        return w.TryGetProperty(field, out value) && value.ValueKind == JsonValueKind.Number;
    }

    /// <summary>這件道具在 <paramref name="worldId"/> 最後一次有人上傳的時間；0＝沒有。</summary>
    public static long WorldUploadTime(JsonElement result, uint worldId)
    {
        if (!result.TryGetProperty("worldUploadTimes", out var times) || times.ValueKind != JsonValueKind.Array) return 0;
        foreach (var t in times.EnumerateArray())
        {
            if (t.ValueKind != JsonValueKind.Object) continue;
            if (!t.TryGetProperty("worldId", out var w) || !w.TryGetUInt32(out var id) || id != worldId) continue;
            if (t.TryGetProperty("timestamp", out var ts) && ts.TryGetInt64(out var at)) return at;
        }

        return 0;
    }
}
