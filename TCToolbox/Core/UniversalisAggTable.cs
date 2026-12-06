using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace TCToolbox.Core;

/// <summary>
/// Universalis aggregated 結果的共用表：鍵（世界, 道具），值＝原始 result 元素＋取得時間；另有「不在可上市清單」標記。
/// </summary>
/// <remarks>
/// 契約：新鮮度由讀的人決定（傳 maxAge），表本身只丟超過 <see cref="MaxAgeMs"/> 的；比表內舊的資料不覆蓋。
/// 一把鎖；鎖內只搬參考（原始元素建好後不改），JSON 組裝、存檔都在鎖外。純邏輯，離線探針直接編本檔。
/// </remarks>
public sealed class UniversalisAggTable
{
    public const int MaxEntries = 16_000;
    public const long MaxAgeMs = 24 * 3_600_000L;
    public const int FormatVersion = 1;

    /// <summary>超過上限多少才修剪一次（每次修剪要排序，不每寫一件就做）。</summary>
    private const int TrimSlack = 500;

    private readonly object gate = new();
    private readonly Dictionary<(uint World, uint Item), (byte[] Raw, long At)> data = [];
    private readonly Dictionary<(uint World, uint Item), long> notListed = [];
    private int version;

    /// <summary>每次寫入都加一；存檔端比對它判斷要不要存。</summary>
    public int Version
    {
        get { lock (gate) return version; }
    }

    public int Count
    {
        get { lock (gate) return data.Count + notListed.Count; }
    }

    /// <summary>寫入一份回應：只收 <paramref name="onlyIds"/> 裡的道具（null＝全收）；比表內舊的不蓋。</summary>
    /// <returns>實際寫入的件數。</returns>
    public int Put(uint worldId, IReadOnlyList<UniversalisAggElement> results, IReadOnlyList<uint> failedItems,
                   long fetchedAtMs, IReadOnlySet<uint>? onlyIds)
    {
        if (worldId == 0) return 0;
        var written = 0;
        lock (gate)
        {
            foreach (var e in results)
            {
                if (e.ItemId == 0 || (onlyIds != null && !onlyIds.Contains(e.ItemId))) continue;
                var key = (worldId, e.ItemId);
                if (data.TryGetValue(key, out var old) && old.At > fetchedAtMs) continue;
                if (notListed.TryGetValue(key, out var mark) && mark > fetchedAtMs) continue;
                data[key] = (e.Raw, fetchedAtMs);
                notListed.Remove(key);
                written++;
            }

            foreach (var id in failedItems)
                written += MarkLocked(worldId, id, fetchedAtMs, onlyIds) ? 1 : 0;

            if (written > 0) version++;
            if (data.Count > MaxEntries + TrimSlack) TrimLocked();
        }

        return written;
    }

    /// <summary>標成「不在可上市清單」（例如單件 400）。</summary>
    public bool MarkNotListed(uint worldId, uint itemId, long atMs)
    {
        lock (gate)
        {
            if (!MarkLocked(worldId, itemId, atMs, null)) return false;
            version++;
            return true;
        }
    }

    private bool MarkLocked(uint worldId, uint itemId, long atMs, IReadOnlySet<uint>? onlyIds)
    {
        if (worldId == 0 || itemId == 0 || (onlyIds != null && !onlyIds.Contains(itemId))) return false;
        var key = (worldId, itemId);
        if (data.TryGetValue(key, out var old) && old.At > atMs) return false;
        if (notListed.TryGetValue(key, out var mark) && mark >= atMs) return false;
        notListed[key] = atMs;
        data.Remove(key);
        if (notListed.Count > MaxEntries) notListed.Clear();
        return true;
    }

    /// <summary>查一件；<paramref name="maxAgeMs"/> 內的才算。</summary>
    /// <param name="raw">有行情時是原始元素；標成不在清單時為 null。</param>
    public bool TryGet(uint worldId, uint itemId, long maxAgeMs, long nowMs, out byte[]? raw, out long fetchedAtMs)
    {
        lock (gate)
        {
            var key = (worldId, itemId);
            if (data.TryGetValue(key, out var d) && Fresh(d.At, maxAgeMs, nowMs))
            {
                raw = d.Raw;
                fetchedAtMs = d.At;
                return true;
            }

            if (notListed.TryGetValue(key, out var at) && Fresh(at, maxAgeMs, nowMs))
            {
                raw = null;
                fetchedAtMs = at;
                return true;
            }
        }

        raw = null;
        fetchedAtMs = 0;
        return false;
    }

    /// <summary>這些道具有幾件在 <paramref name="maxAgeMs"/> 內（量測「別人要是先問表能省幾件」用）。</summary>
    public int CountFresh(uint worldId, IReadOnlyList<uint> itemIds, long maxAgeMs, long nowMs)
    {
        var n = 0;
        lock (gate)
        {
            foreach (var id in itemIds)
            {
                var key = (worldId, id);
                if ((data.TryGetValue(key, out var d) && Fresh(d.At, maxAgeMs, nowMs))
                    || (notListed.TryGetValue(key, out var at) && Fresh(at, maxAgeMs, nowMs)))
                    n++;
            }
        }

        return n;
    }

    private static bool Fresh(long atMs, long maxAgeMs, long nowMs) => atMs <= nowMs + 60_000 && nowMs - atMs <= maxAgeMs;

    /// <summary>
    /// 組 Peek 回應：aggregated 的同一個形狀加 <c>tc</c> 欄位。只看前 <see cref="UniversalisAgg.MaxItemsPerRequest"/> 件，
    /// results 與 failedItems 都沒出現的＝沒命中。
    /// </summary>
    /// <returns>JSON 字串與命中件數。</returns>
    public (string Json, int Hits) BuildPeek(uint worldId, IReadOnlyList<uint> itemIds, long maxAgeMs, long nowMs)
    {
        maxAgeMs = Math.Clamp(maxAgeMs, 0, MaxAgeMs);
        var count = Math.Min(itemIds.Count, UniversalisAgg.MaxItemsPerRequest);
        var hits = new List<(uint Id, byte[]? Raw, long At)>(count);
        lock (gate)
        {
            for (var i = 0; i < count; i++)
            {
                var key = (worldId, itemIds[i]);
                if (data.TryGetValue(key, out var d) && Fresh(d.At, maxAgeMs, nowMs)) hits.Add((itemIds[i], d.Raw, d.At));
                else if (notListed.TryGetValue(key, out var at) && Fresh(at, maxAgeMs, nowMs)) hits.Add((itemIds[i], null, at));
            }
        }

        var seen = new HashSet<uint>();
        var buffer = new ArrayBufferWriter<byte>(256 + hits.Count * 700);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteStartArray("results");
            foreach (var h in hits)
            {
                if (h.Raw != null && seen.Add(h.Id)) w.WriteRawValue(h.Raw, skipInputValidation: true);
            }

            w.WriteEndArray();
            w.WriteStartArray("failedItems");
            foreach (var h in hits)
            {
                if (h.Raw == null && seen.Add(h.Id)) w.WriteNumberValue(h.Id);
            }

            w.WriteEndArray();
            WriteTc(w, worldId, nowMs, hits, null);
            w.WriteEndObject();
        }

        return (System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan), seen.Count);
    }

    /// <summary>內部錯誤時的 Peek 回應：空的 results、failedItems，<c>tc.error</c> 附原因。</summary>
    public static string BuildPeekError(uint worldId, long nowMs, string error)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteStartArray("results");
            w.WriteEndArray();
            w.WriteStartArray("failedItems");
            w.WriteEndArray();
            WriteTc(w, worldId, nowMs, [], error);
            w.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteTc(Utf8JsonWriter w, uint worldId, long nowMs, List<(uint Id, byte[]? Raw, long At)> hits, string? error)
    {
        w.WriteStartObject("tc");
        w.WriteNumber("v", 1);
        w.WriteNumber("world", worldId);
        w.WriteNumber("now", nowMs);
        w.WriteStartObject("fetchedAt");
        foreach (var h in hits) w.WriteNumber(h.Id.ToString(CultureInfo.InvariantCulture), h.At);
        w.WriteEndObject();
        if (error != null) w.WriteString("error", error);
        w.WriteEndObject();
    }

    /// <summary>修剪：先丟過期的，還超過上限就丟最舊的。</summary>
    private void TrimLocked()
    {
        var order = new List<((uint, uint) Key, long At)>(data.Count);
        foreach (var (k, v) in data) order.Add((k, v.At));
        order.Sort((a, b) => a.At.CompareTo(b.At));
        for (var i = 0; i < order.Count - MaxEntries; i++) data.Remove(order[i].Key);
    }

    /// <summary>存檔內容（鎖內只抄參考，序列化在鎖外）。只留 <see cref="MaxAgeMs"/> 內的。</summary>
    public byte[] Export(long nowMs)
    {
        List<(uint W, uint I, long At, byte[] Raw)> rows;
        List<(uint W, uint I, long At)> marks;
        lock (gate)
        {
            rows = new List<(uint, uint, long, byte[])>(data.Count);
            foreach (var (k, v) in data)
            {
                if (Fresh(v.At, MaxAgeMs, nowMs)) rows.Add((k.World, k.Item, v.At, v.Raw));
            }

            marks = new List<(uint, uint, long)>(notListed.Count);
            foreach (var (k, at) in notListed)
            {
                if (Fresh(at, MaxAgeMs, nowMs)) marks.Add((k.World, k.Item, at));
            }
        }

        var buffer = new ArrayBufferWriter<byte>(1024 + rows.Count * 700);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteNumber("v", FormatVersion);
            w.WriteStartArray("entries");
            foreach (var r in rows)
            {
                w.WriteStartObject();
                w.WriteNumber("w", r.W);
                w.WriteNumber("t", r.At);
                w.WritePropertyName("r");
                w.WriteRawValue(r.Raw, skipInputValidation: true);
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteStartArray("notListed");
            foreach (var m in marks)
            {
                w.WriteStartObject();
                w.WriteNumber("w", m.W);
                w.WriteNumber("i", m.I);
                w.WriteNumber("t", m.At);
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>讀回存檔；表內已有更新的不蓋。版本不對或讀不懂回 -1。</summary>
    /// <returns>讀回件數。</returns>
    public int Import(ReadOnlySpan<byte> utf8, long nowMs)
    {
        var rows = new List<(uint W, UniversalisAggElement E, long At)>();
        var marks = new List<(uint W, uint I, long At)>();
        try
        {
            using var doc = JsonDocument.Parse(utf8.ToArray());
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("v", out var v) || !v.TryGetInt32(out var ver) || ver != FormatVersion)
                return -1;

            if (root.TryGetProperty("entries", out var entries) && entries.ValueKind == JsonValueKind.Array)
            {
                foreach (var e in entries.EnumerateArray())
                {
                    if (e.ValueKind != JsonValueKind.Object) continue;
                    if (!e.TryGetProperty("w", out var we) || !we.TryGetUInt32(out var world) || world == 0) continue;
                    if (!e.TryGetProperty("t", out var te) || !te.TryGetInt64(out var at) || !Fresh(at, MaxAgeMs, nowMs)) continue;
                    if (!e.TryGetProperty("r", out var r) || r.ValueKind != JsonValueKind.Object) continue;
                    if (!r.TryGetProperty("itemId", out var ie) || !ie.TryGetUInt32(out var item) || item == 0) continue;
                    rows.Add((world, new UniversalisAggElement(item, JsonMarshal.GetRawUtf8Value(r).ToArray()), at));
                }
            }

            if (root.TryGetProperty("notListed", out var nl) && nl.ValueKind == JsonValueKind.Array)
            {
                foreach (var m in nl.EnumerateArray())
                {
                    if (m.ValueKind != JsonValueKind.Object) continue;
                    if (!m.TryGetProperty("w", out var we) || !we.TryGetUInt32(out var world) || world == 0) continue;
                    if (!m.TryGetProperty("i", out var ie) || !ie.TryGetUInt32(out var item) || item == 0) continue;
                    if (!m.TryGetProperty("t", out var te) || !te.TryGetInt64(out var at) || !Fresh(at, MaxAgeMs, nowMs)) continue;
                    marks.Add((world, item, at));
                }
            }
        }
        catch (JsonException)
        {
            return -1;
        }

        var imported = 0;
        foreach (var (w, e, at) in rows) imported += Put(w, [e], [], at, null);
        foreach (var (w, i, at) in marks) imported += MarkNotListed(w, i, at) ? 1 : 0;
        return imported;
    }
}
