using System.Collections.Generic;
using System.Text;
using FFXIVClientStructs.FFXIV.Component.GUI;
using ValueType = FFXIVClientStructs.FFXIV.Component.GUI.ValueType;

namespace TCToolbox.Core;

/// <summary>
/// 把 addon 的 AtkValues 整理成一行診斷文字。只讀、不寫、不呼叫原生函式。
/// </summary>
/// <remarks>
/// 契約：<paramref name="values"/> 為 null 或 <paramref name="count"/>≤0 一律當成空陣列；
/// 所有索引先比 <paramref name="count"/> 再讀，字串指標只在型別是字串時才解參，最多讀 <see cref="MaxStringBytes"/> 個位元組。
/// 呼叫端負責在同一幀內傳入同一個 addon 的陣列與格數。
/// </remarks>
public static unsafe class AtkValueDump
{
    public const int MaxStringBytes = 256;

    /// <summary>型別序列（同型連續壓成「型×次數」），超過 <paramref name="maxRuns"/> 段就截斷。</summary>
    public static string DescribeTypes(AtkValue* values, int count, int maxRuns = 300)
    {
        if (values == null || count <= 0) return "（空）";

        var sb = new StringBuilder();
        var runs = 0;
        var i = 0;
        while (i < count)
        {
            var type = values[i].Type;
            var start = i;
            while (i < count && values[i].Type == type) i++;

            if (runs == maxRuns)
            {
                sb.Append($" …（截斷，從第 {start} 格起未列）");
                break;
            }

            if (runs > 0) sb.Append(' ');
            sb.Append(TypeCode(type));
            if (i - start > 1) sb.Append('×').Append(i - start);
            runs++;
        }

        return sb.ToString();
    }

    /// <summary>前 <paramref name="upTo"/> 格的「索引=型:值」。</summary>
    public static string DescribeValues(AtkValue* values, int count, int upTo)
    {
        if (values == null || count <= 0) return "（空）";

        var n = upTo < count ? upTo : count;
        var sb = new StringBuilder();
        for (var i = 0; i < n; i++)
        {
            if (i > 0) sb.Append(' ');
            sb.Append(i).Append('=').Append(DescribeOne(values + i));
        }

        return sb.ToString();
    }

    /// <summary>讀第 <paramref name="index"/> 格的整數；越界、陣列為 null 或型別不是 Int／UInt 回 false。</summary>
    public static bool TryReadUInt(AtkValue* values, int count, int index, out uint value)
    {
        value = 0;
        if (values == null || index < 0 || index >= count) return false;

        var v = values + index;
        if (v->Type is not (ValueType.Int or ValueType.UInt)) return false;

        value = v->UInt;
        return true;
    }

    /// <summary>
    /// 照「筆數在 <paramref name="countIndex"/>、第 i 筆道具在 <paramref name="firstIndex"/>+<paramref name="stride"/>×i」的版面讀清單。
    /// </summary>
    /// <returns>筆數讀不到回 -1；<paramref name="complete"/>＝每一筆都在界內且型別相符。</returns>
    public static int ReadListing(
        AtkValue* values, int count, int countIndex, int firstIndex, int stride, int maxEntries,
        List<uint> itemIds, out bool complete)
    {
        itemIds.Clear();
        complete = false;
        if (stride <= 0 || !TryReadUInt(values, count, countIndex, out var listed)) return -1;
        if (listed > (uint)maxEntries) return -1;

        for (var i = 0; i < (int)listed; i++)
        {
            if (!TryReadUInt(values, count, firstIndex + stride * i, out var raw)) return (int)listed;
            itemIds.Add(raw % 500_000);
        }

        complete = true;
        return (int)listed;
    }

    private static string DescribeOne(AtkValue* v)
    {
        var type = v->Type;
        switch ((ValueType)((int)type & (int)ValueType.TypeMask))
        {
            case ValueType.Bool: return $"b:{(v->Byte != 0 ? 1 : 0)}";
            case ValueType.Int: return $"i:{v->Int}";
            case ValueType.UInt: return $"u:{v->UInt}";
            case ValueType.Int64: return $"l:{v->Int64}";
            case ValueType.UInt64: return $"L:{v->UInt64}";
            case ValueType.Float: return $"f:{v->Float:0.###}";
            case ValueType.String:
            case ValueType.String8:
                return $"{TypeCode(type)}:\"{ReadBoundedUtf8(v->String.Value)}\"";
            default: return TypeCode(type);
        }
    }

    private static string ReadBoundedUtf8(byte* p)
    {
        if (p == null) return "(null)";

        var len = 0;
        while (len < MaxStringBytes && p[len] != 0) len++;
        var chars = Encoding.UTF8.GetString(p, len).ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            // SeString 的 payload 控制碼與引號換掉，免得一行 log 被切開或看不出邊界。
            if (chars[i] < ' ' || chars[i] == '"') chars[i] = '·';
        }

        return len == MaxStringBytes ? new string(chars) + "…" : new string(chars);
    }

    private static string TypeCode(ValueType type)
    {
        var managed = ((int)type & (int)ValueType.Managed) != 0 ? "M" : string.Empty;
        var code = (ValueType)((int)type & (int)ValueType.TypeMask) switch
        {
            ValueType.Undefined => "0",
            ValueType.Null => "n",
            ValueType.Bool => "b",
            ValueType.Int => "i",
            ValueType.Int64 => "l",
            ValueType.UInt => "u",
            ValueType.UInt64 => "L",
            ValueType.Float => "f",
            ValueType.String => "s",
            ValueType.WideString => "w",
            ValueType.String8 => "s8",
            ValueType.Vector => "v",
            ValueType.Pointer => "p",
            ValueType.AtkValues => "a",
            _ => $"?{(int)type}",
        };
        return managed + code;
    }
}
