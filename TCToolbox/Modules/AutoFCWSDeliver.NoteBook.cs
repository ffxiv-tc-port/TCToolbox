using System;
using System.Runtime.InteropServices;
using System.Text;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using FFXIVClientStructs.FFXIV.Component.GUI;
using Lumina.Text.ReadOnly;
using TCToolbox.Core;
using ValueType = FFXIVClientStructs.FFXIV.Component.GUI.ValueType;

namespace TCToolbox.Modules;

/// <summary>
/// 公會合建筆記（<c>CompanyCraftRecipeNoteBook</c>）的被動版面診斷：使用者自己打開時記一行 Information。
/// </summary>
/// <remarks>
/// 本檔契約：只讀、不按、不送事件；指標只在事件回呼當下用。每次打開只記一行：
/// 清單出現時記，或關窗時還沒記過就把當時的樣子記下來。
/// 使用者照常使用就會在 log 留下台服的版面（[13] 列數、[14+4i] 專案、[17+4i] 名稱），不必請他測。
/// </remarks>
public sealed unsafe partial class AutoFCWSDeliver
{
    private const string NoteBookAddon = "CompanyCraftRecipeNoteBook";

    /// <summary>這次打開記過沒。</summary>
    private bool noteBookLogged;

    private static readonly AddonEvent[] NoteBookEvents =
        [AddonEvent.PostSetup, AddonEvent.PostRefresh, AddonEvent.PostRequestedUpdate, AddonEvent.PostDraw, AddonEvent.PreFinalize];

    private void RegisterNoteBookDiag()
    {
        noteBookLogged = false;
        foreach (var e in NoteBookEvents)
            Svc.AddonLifecycle.RegisterListener(e, NoteBookAddon, OnNoteBookEvent);
    }

    private void UnregisterNoteBookDiag() => Svc.AddonLifecycle.UnregisterListener(OnNoteBookEvent);

    private void OnNoteBookEvent(AddonEvent type, AddonArgs args)
    {
        if (type == AddonEvent.PostSetup) noteBookLogged = false;
        if (noteBookLogged)
        {
            if (type == AddonEvent.PreFinalize) noteBookLogged = false;
            return;
        }

        if (type == AddonEvent.PostDraw && !Throttle.Pass("AutoFCWSDeliver-NoteBookDiag", 500)) return;

        try
        {
            var addon = (AtkUnitBase*)args.Addon.Address;
            var final = type == AddonEvent.PreFinalize;
            var line = addon == null
                ? (final ? "視窗指標為 null" : null)
                : NoteBookDiag.Describe((nint)addon->AtkValues, addon->AtkValuesCount, final);
            if (line == null) return;

            Svc.Log.Information($"[AutoFCWSDeliver] 公會合建筆記版面（{type}）：{line}");
            noteBookLogged = !final;
        }
        catch (Exception ex)
        {
            noteBookLogged = true;
            Svc.Log.Warning(ex, "[AutoFCWSDeliver] 公會合建筆記版面診斷失敗，這次打開不再嘗試。");
        }
    }

    /// <summary>版面描述的純函式；只讀 <c>[0, count)</c> 之內的格，可離線用假陣列測。</summary>
    internal static class NoteBookDiag
    {
        internal const int MaxTypeCells = 512;
        internal const int MaxRowsLogged = 40;
        internal const int MaxTextLength = 60;

        /// <summary>回 null＝清單還沒出來、這一刻先不記（<paramref name="final"/> 時一律回一行）。</summary>
        internal static string? Describe(nint values, int count, bool final)
        {
            if (values == 0 || count <= 0)
                return final ? $"AtkValues 為空（指標 {(values == 0 ? "null" : "非 null")}、{count} 格）" : null;

            var v = (AtkValue*)values;
            var rowCount = count > 13 && IsNumber(v[13].Type) ? v[13].Int : -1;
            if (!final && rowCount <= 0) return null;

            var sb = new StringBuilder();
            sb.Append($"共 {count} 格；型別 {TypeRuns(v, Math.Min(count, MaxTypeCells))}");
            if (count > MaxTypeCells) sb.Append($"（只列前 {MaxTypeCells} 格）");

            sb.Append("；前段");
            for (var i = 0; i < Math.Min(count, 14); i++) sb.Append($" [{i}]{Format(v + i)}");

            sb.Append($"；[13] 列數 {(rowCount < 0 ? "讀不到" : rowCount.ToString())}");
            var shown = 0;
            for (var i = 0; i < Math.Min(rowCount, MaxRowsLogged); i++)
            {
                var b = 14 + 4 * i;
                if (b + 3 >= count) break;

                sb.Append($"｜列{i} [{b}]{Format(v + b)} [{b + 1}]{Format(v + b + 1)} [{b + 2}]{Format(v + b + 2)} [{b + 3}]{Format(v + b + 3)}");
                shown++;
            }

            if (rowCount > shown) sb.Append($"｜（只列出 {shown} 列：格數不夠或超過 {MaxRowsLogged} 列上限）");
            return sb.ToString();
        }

        private static bool IsNumber(ValueType t) => t is ValueType.Int or ValueType.UInt;

        private static bool IsString(ValueType t) =>
            (t & ValueType.TypeMask) is ValueType.String or ValueType.String8 or ValueType.ManagedString;

        private static string Format(AtkValue* value)
        {
            var t = value->Type;
            if (t == ValueType.Int) return $"I={value->Int}";
            if (t == ValueType.UInt) return $"U={value->UInt}";
            if (t == ValueType.Bool) return $"B={value->Byte != 0}";
            if (!IsString(t)) return t.ToString();

            var ptr = value->String.Value;
            if (ptr == null) return "S=(null)";
            if (!SquadronDiag.IsPlausiblePointer((nint)ptr)) return $"S=(指標不合理 0x{(nint)ptr:X})";

            var text = new ReadOnlySeStringSpan(MemoryMarshal.CreateReadOnlySpanFromNullTerminated(ptr)).ExtractText()
                .Replace("\n", "\\n", StringComparison.Ordinal);
            return text.Length <= MaxTextLength ? $"S=「{text}」" : $"S=「{text[..MaxTextLength]}…」";
        }

        private static string TypeRuns(AtkValue* v, int n)
        {
            var sb = new StringBuilder();
            var i = 0;
            while (i < n)
            {
                var t = v[i].Type;
                var j = i;
                while (j < n && v[j].Type == t) j++;
                if (sb.Length > 0) sb.Append(' ');
                sb.Append($"{t}×{j - i}");
                i = j;
            }

            return sb.ToString();
        }
    }
}
