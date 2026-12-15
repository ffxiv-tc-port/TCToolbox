using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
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

    /// <summary>
    /// 一份發布在寫進表之前，表裡已有的條目能替它省幾件（只量測）。<see cref="Fresh"/>＝舊量法（不分寫入者、一律呼叫者的期限）；
    /// 其中空結果超過呼叫者空結果期限的記 <see cref="EmptyExpired"/>，其餘依寫入者分 <see cref="Other"/>／<see cref="Self"/>／<see cref="Unknown"/>，
    /// 所以 Other＋Self＋Unknown＋EmptyExpired＝Fresh。<see cref="NotListed"/> 是前三者裡「不在清單」標記的件數。
    /// </summary>
    public readonly record struct FreshSplit(int Fresh, int Other, int Self, int Unknown, int EmptyExpired, int NotListed, bool AllOther, bool AllSavable);

    private readonly object gate = new();

    // By＝寫入者（呼叫者正規化後的名字；null＝不明，例如舊存檔）。
    private readonly Dictionary<(uint World, uint Item), (byte[] Raw, long At, string? By, bool HasData)> data = [];
    private readonly Dictionary<(uint World, uint Item), (long At, string? By)> notListed = [];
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
    /// <param name="writer">寫入者；null＝不明。</param>
    /// <returns>實際寫入的件數。</returns>
    public int Put(uint worldId, IReadOnlyList<UniversalisAggElement> results, IReadOnlyList<uint> failedItems,
                   long fetchedAtMs, IReadOnlySet<uint>? onlyIds, string? writer = null)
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
                if (notListed.TryGetValue(key, out var mark) && mark.At > fetchedAtMs) continue;
                data[key] = (e.Raw, fetchedAtMs, writer, e.HasData);
                notListed.Remove(key);
                written++;
            }

            foreach (var id in failedItems)
                written += MarkLocked(worldId, id, fetchedAtMs, onlyIds, writer) ? 1 : 0;

            if (written > 0) version++;
            if (data.Count > MaxEntries + TrimSlack) TrimLocked();
        }

        return written;
    }

    /// <summary>標成「不在可上市清單」（例如單件 400）。</summary>
    public bool MarkNotListed(uint worldId, uint itemId, long atMs, string? writer = null)
    {
        lock (gate)
        {
            if (!MarkLocked(worldId, itemId, atMs, null, writer)) return false;
            version++;
            return true;
        }
    }

    private bool MarkLocked(uint worldId, uint itemId, long atMs, IReadOnlySet<uint>? onlyIds, string? writer)
    {
        if (worldId == 0 || itemId == 0 || (onlyIds != null && !onlyIds.Contains(itemId))) return false;
        var key = (worldId, itemId);
        if (data.TryGetValue(key, out var old) && old.At > atMs) return false;
        if (notListed.TryGetValue(key, out var mark) && mark.At >= atMs) return false;
        notListed[key] = (atMs, writer);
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

            if (notListed.TryGetValue(key, out var mark) && Fresh(mark.At, maxAgeMs, nowMs))
            {
                raw = null;
                fetchedAtMs = mark.At;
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
                    || (notListed.TryGetValue(key, out var mark) && Fresh(mark.At, maxAgeMs, nowMs)))
                    n++;
            }
        }

        return n;
    }

    /// <summary>
    /// <see cref="CountFresh"/> 依寫入者拆開；空結果（<see cref="UniversalisAggElement.HasData"/> 為 false）改用
    /// <paramref name="emptyMaxAgeMs"/>。<paramref name="caller"/> 與寫入者同名（不分大小寫）算「自己」。
    /// </summary>
    public FreshSplit CountFreshBySource(uint worldId, IReadOnlyList<uint> itemIds, string caller, long maxAgeMs, long emptyMaxAgeMs, long nowMs)
    {
        int fresh = 0, other = 0, self = 0, unknown = 0, emptyExpired = 0, marks = 0;
        lock (gate)
        {
            foreach (var id in itemIds)
            {
                var key = (worldId, id);
                string? by;
                if (data.TryGetValue(key, out var d) && Fresh(d.At, maxAgeMs, nowMs))
                {
                    fresh++;
                    if (!d.HasData && !Fresh(d.At, emptyMaxAgeMs, nowMs))
                    {
                        emptyExpired++;
                        continue;
                    }

                    by = d.By;
                }
                else if (notListed.TryGetValue(key, out var mark) && Fresh(mark.At, maxAgeMs, nowMs))
                {
                    fresh++;
                    marks++;
                    by = mark.By;
                }
                else
                {
                    continue;
                }

                if (by == null) unknown++;
                else if (by.Equals(caller, StringComparison.OrdinalIgnoreCase)) self++;
                else other++;
            }
        }

        var savable = other + self + unknown;
        return new FreshSplit(fresh, other, self, unknown, emptyExpired, marks,
                              itemIds.Count > 0 && other == itemIds.Count, itemIds.Count > 0 && savable == itemIds.Count);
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
                else if (notListed.TryGetValue(key, out var mark) && Fresh(mark.At, maxAgeMs, nowMs)) hits.Add((itemIds[i], null, mark.At));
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

    /// <summary>串流寫出時累積到這麼多就交給底層串流，寫出器的內部緩衝不會長到整份大小。</summary>
    private const int ExportFlushBytes = 64 * 1024;

    /// <summary>存檔內容（同 <see cref="Export(Stream, long)"/>，整份放在記憶體；給測試與往返比對）。</summary>
    public byte[] Export(long nowMs)
    {
        using var ms = new MemoryStream();
        Export(ms, nowMs);
        return ms.ToArray();
    }

    /// <summary>把存檔內容寫進 <paramref name="output"/>（鎖內只抄參考，序列化與寫出在鎖外）。只留 <see cref="MaxAgeMs"/> 內的。</summary>
    /// <remarks>輸出與整份在記憶體組好再寫逐位元組相同；不關閉 <paramref name="output"/>。</remarks>
    public void Export(Stream output, long nowMs)
    {
        List<(uint W, uint I, long At, byte[] Raw, string? By)> rows;
        List<(uint W, uint I, long At, string? By)> marks;
        lock (gate)
        {
            rows = new List<(uint, uint, long, byte[], string?)>(data.Count);
            foreach (var (k, v) in data)
            {
                if (Fresh(v.At, MaxAgeMs, nowMs)) rows.Add((k.World, k.Item, v.At, v.Raw, v.By));
            }

            marks = new List<(uint, uint, long, string?)>(notListed.Count);
            foreach (var (k, m) in notListed)
            {
                if (Fresh(m.At, MaxAgeMs, nowMs)) marks.Add((k.World, k.Item, m.At, m.By));
            }
        }

        // 🔴 Utf8JsonWriter(Stream) 不 Flush 就把整份留在自己的緩衝裡（內部照樣加倍），所以每件之後檢查一次。
        using var w = new Utf8JsonWriter(output);
        w.WriteStartObject();
        w.WriteNumber("v", FormatVersion);
        w.WriteStartArray("entries");
        foreach (var r in rows)
        {
            w.WriteStartObject();
            w.WriteNumber("w", r.W);
            w.WriteNumber("t", r.At);
            if (r.By != null) w.WriteString("by", r.By);
            w.WritePropertyName("r");
            w.WriteRawValue(r.Raw, skipInputValidation: true);
            w.WriteEndObject();
            if (w.BytesPending > ExportFlushBytes) w.Flush();
        }

        w.WriteEndArray();
        w.WriteStartArray("notListed");
        foreach (var m in marks)
        {
            w.WriteStartObject();
            w.WriteNumber("w", m.W);
            w.WriteNumber("i", m.I);
            w.WriteNumber("t", m.At);
            if (m.By != null) w.WriteString("by", m.By);
            w.WriteEndObject();
            if (w.BytesPending > ExportFlushBytes) w.Flush();
        }

        w.WriteEndArray();
        w.WriteEndObject();
        w.Flush();
    }

    /// <summary>讀回存檔；表內已有更新的不蓋。版本不對或讀不懂回 -1。</summary>
    /// <remarks>
    /// 寫入者（<c>by</c>）是後加的選用欄位：缺＝不明。舊版讀新檔只會略過它，所以格式版本不升。
    /// <paramref name="utf8"/> 直接解析、不另複製一份：呼叫期間呼叫端不可改動它。
    /// </remarks>
    /// <returns>讀回件數。</returns>
    public int Import(ReadOnlyMemory<byte> utf8, long nowMs)
    {
        var rows = new List<(uint W, UniversalisAggElement E, long At, string? By)>();
        var marks = new List<(uint W, uint I, long At, string? By)>();
        var writers = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            using var doc = JsonDocument.Parse(utf8);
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
                    rows.Add((world, new UniversalisAggElement(item, JsonMarshal.GetRawUtf8Value(r).ToArray(), UniversalisAgg.HasAnyData(r)), at,
                              ReadWriter(e, writers)));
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
                    marks.Add((world, item, at, ReadWriter(m, writers)));
                }
            }
        }
        catch (JsonException)
        {
            return -1;
        }

        var imported = 0;
        foreach (var (w, e, at, by) in rows) imported += Put(w, [e], [], at, null, by);
        foreach (var (w, i, at, by) in marks) imported += MarkNotListed(w, i, at, by) ? 1 : 0;
        return imported;
    }

    private static string? ReadWriter(JsonElement row, Dictionary<string, string> seen)
    {
        if (!row.TryGetProperty("by", out var b) || b.ValueKind != JsonValueKind.String) return null;
        var s = b.GetString()?.Trim();
        if (string.IsNullOrEmpty(s)) return null;
        if (s.Length > 32) s = s[..32];
        if (seen.TryGetValue(s, out var shared)) return shared;
        seen[s] = s;
        return s;
    }
}
