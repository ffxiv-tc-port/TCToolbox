using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text;

namespace TCToolbox.Core;

/// <summary>快捷列貼在原生視窗的哪一側。</summary>
/// <remarks>零值是「下方」：多數目標視窗的上方與左右已經有別的插件的東西。</remarks>
public enum DockPlacement
{
    Below = 0,
    Above = 1,
    Right = 2,
    Left = 3,
}

/// <summary>指令型按鈕送出前的檢查結果。零值是「不合格」：失敗方向是不送。</summary>
public enum ShortcutCommandCheck
{
    Invalid = 0,
    NotAllowed = 1,
    LifestreamWithoutArgument = 2,
    NotRegistered = 3,
    Ok = 4,
}

/// <summary>地圖旗標和目前區域的關係。零值是「不知道」：讀不到時不擋按鈕，交給 vnavmesh 自己判斷。</summary>
public enum FlagPlace
{
    Unknown = 0,
    None = 1,
    OtherZone = 2,
    CurrentZone = 3,
}

/// <summary>機甲行動期間要不要把 ICE 那條藏起來的判斷材料（每一項都是「這一輪讀到的」）。</summary>
/// <param name="MechaEventCondition">Condition 96（Dalamud 註記：參與機甲事件時觀察到）。</param>
/// <param name="PilotingMechCondition">Condition PilotingMech（102）。</param>
/// <param name="MechaAddonVisible">任何一扇機甲報名／作戰視窗開著。</param>
/// <param name="ModuleJoined">機甲事件模組的「已加入／駕駛過場中」旗標；<see langword="null"/>＝讀不到。</param>
public readonly record struct MechaSignals(
    bool MechaEventCondition,
    bool PilotingMechCondition,
    bool MechaAddonVisible,
    bool? ModuleJoined);

/// <summary>原生視窗快捷列的純函式（不碰 Dalamud／遊戲，離線探針直接編譯這個檔）。</summary>
public static class NativeShortcutRules
{
    /// <summary>Lifestream 的兩個指令：空參數＝跨世界傳送或開視窗，快捷列一律不送空參數版。</summary>
    public static readonly string[] LifestreamVerbs = ["/li", "/lifestream"];

    /// <summary>使用者自填的「執行腳本」欄只接受這些指令開頭。</summary>
    public static readonly string[] ScriptVerbs = ["/snd", "/somethingneeddoing", "/pcraft", "/ice"];

    private const int MaxCommandBytes = 500;

    /// <summary>拆出指令字（第一個空白之前）與參數，切法與 Dalamud <c>ProcessCommand</c> 相同。</summary>
    public static void Split(string command, out string verb, out string argument)
    {
        var space = command.IndexOf(' ');
        if (space < 0)
        {
            verb = command;
            argument = string.Empty;
            return;
        }

        verb = command[..space];
        argument = command[(space + 1)..];
    }

    /// <summary>
    /// 指令送出前的檢查：斜線開頭、單行、長度、指令字在白名單、<c>/li</c> 必帶非空參數、有插件註冊這個指令。
    /// </summary>
    /// <param name="command">要送的整行指令（前後空白會先去掉）。</param>
    /// <param name="allowedVerbs">這顆按鈕允許的指令字（逐字比對，與 Dalamud 指令表同樣區分大小寫）。</param>
    /// <param name="isRegistered">問「這個指令字現在有沒有插件註冊」；<see langword="null"/>＝不問（只做靜態檢查）。</param>
    /// <param name="normalized">通過時是去掉前後空白後要送出的那一行；不通過時是空字串。</param>
    public static ShortcutCommandCheck CheckCommand(
        string? command, IReadOnlyCollection<string> allowedVerbs, Func<string, bool>? isRegistered, out string normalized)
    {
        normalized = string.Empty;
        var trimmed = command?.Trim() ?? string.Empty;
        if (trimmed.Length < 2 || trimmed[0] != '/') return ShortcutCommandCheck.Invalid;

        foreach (var ch in trimmed)
        {
            if (char.IsControl(ch)) return ShortcutCommandCheck.Invalid;
        }

        if (Encoding.UTF8.GetByteCount(trimmed) > MaxCommandBytes) return ShortcutCommandCheck.Invalid;

        // 與 Split 同一個切法，但不切子字串：快捷列每幀都會檢查。指令字改用白名單裡逐字相同的那一份。
        var space = trimmed.IndexOf(' ');
        var verbSpan = space < 0 ? trimmed.AsSpan() : trimmed.AsSpan(0, space);
        var argument = space < 0 ? ReadOnlySpan<char>.Empty : trimmed.AsSpan(space + 1);
        if (Find(allowedVerbs, verbSpan) is not { } verb) return ShortcutCommandCheck.NotAllowed;

        // 🔴 /li 空參數＝跨世界傳送：不管白名單怎麼寫都擋。
        if (Find(LifestreamVerbs, verbSpan) != null && argument.Trim().Length == 0)
            return ShortcutCommandCheck.LifestreamWithoutArgument;

        if (isRegistered != null && !isRegistered(verb)) return ShortcutCommandCheck.NotRegistered;

        normalized = trimmed;
        return ShortcutCommandCheck.Ok;
    }

    /// <summary>檢查結果給使用者看的一句話（tooltip／聊天欄用）。</summary>
    public static string Describe(ShortcutCommandCheck check, string verb) => check switch
    {
        ShortcutCommandCheck.Ok => "可以送出",
        ShortcutCommandCheck.NotRegistered => $"{verb} 沒有插件註冊（插件沒裝或沒載入）",
        ShortcutCommandCheck.LifestreamWithoutArgument => $"{verb} 一定要帶參數（空的 {verb} 會跨世界傳送），已擋下",
        ShortcutCommandCheck.NotAllowed => $"{verb} 不在快捷列允許的指令裡",
        _ => "不是單行的斜線指令",
    };

    /// <summary>
    /// 算快捷列左上角的螢幕座標：照 <paramref name="placement"/> 貼在原生視窗外側，放不下就換到對側，最後夾回畫面內。
    /// </summary>
    /// <param name="anchorPos">原生視窗左上角（螢幕座標）。</param>
    /// <param name="anchorSize">原生視窗大小（已乘縮放）。</param>
    /// <param name="dockSize">快捷列大小（上一幀量到的；第一幀可以是 0）。</param>
    /// <param name="shift">沿著貼住的那條邊移動多少（上下側＝往右、左右側＝往下；可負）。</param>
    /// <param name="gap">離那條邊多遠。</param>
    /// <param name="display">畫面大小。</param>
    public static Vector2 ComputeDockPosition(
        DockPlacement placement, Vector2 anchorPos, Vector2 anchorSize, Vector2 dockSize, float shift, float gap, Vector2 display)
    {
        var side = Fits(placement, anchorPos, anchorSize, dockSize, shift, gap, display) ? placement : Opposite(placement);
        var pos = Place(side, anchorPos, anchorSize, dockSize, shift, gap);

        var maxX = Math.Max(0f, display.X - dockSize.X);
        var maxY = Math.Max(0f, display.Y - dockSize.Y);
        return new Vector2(Math.Clamp(pos.X, 0f, maxX), Math.Clamp(pos.Y, 0f, maxY));
    }

    /// <summary>原生視窗有沒有任何一部分在畫面內。被別的插件移到畫面外（例：Mappy 接管地圖）時回 <see langword="false"/>。</summary>
    public static bool IsOnScreen(Vector2 anchorPos, Vector2 anchorSize, Vector2 display) =>
        anchorSize.X > 0 && anchorSize.Y > 0
        && anchorPos.X < display.X && anchorPos.Y < display.Y
        && anchorPos.X + anchorSize.X > 0 && anchorPos.Y + anchorSize.Y > 0;

    /// <summary>
    /// 機甲行動期間 ICE 那條要不要藏。任一訊號成立就藏；讀不到機甲事件模組也藏（判斷不了＝不給按）。
    /// </summary>
    /// <param name="reason">要藏時是第一個成立的原因（常數字串，給診斷用）；不藏時是空字串。</param>
    public static bool ShouldHideForMecha(MechaSignals signals, out string reason)
    {
        if (signals.MechaAddonVisible)
        {
            reason = "機甲行動的報名／作戰視窗開著";
            return true;
        }

        if (signals.PilotingMechCondition)
        {
            reason = "狀態旗標：駕駛機甲中";
            return true;
        }

        if (signals.MechaEventCondition)
        {
            reason = "狀態旗標：參與機甲事件中";
            return true;
        }

        if (signals.ModuleJoined is not { } joined)
        {
            reason = "讀不到機甲事件狀態";
            return true;
        }

        if (joined)
        {
            reason = "機甲事件模組：已加入或駕駛過場中";
            return true;
        }

        reason = string.Empty;
        return false;
    }

    /// <summary>
    /// 移動型按鈕（飛到旗標）在機甲行動期間要不要藏。和 <see cref="ShouldHideForMecha"/> 只差一點：
    /// 不在宇宙探索時機甲事件模組本來就不存在，讀不到不算訊號（否則在任何地方都藏）。
    /// </summary>
    /// <param name="inCosmicExploration">宇宙探索畫面（WKSHud）存在＝人在宇宙探索區域。</param>
    public static bool ShouldHideMovementForMecha(MechaSignals signals, bool inCosmicExploration, out string reason)
    {
        if (!inCosmicExploration && signals.ModuleJoined is null)
            signals = signals with { ModuleJoined = false };

        return ShouldHideForMecha(signals, out reason);
    }

    /// <summary>旗標在哪裡。<paramref name="currentTerritory"/> 為 0（還沒進區域）回「不知道」。</summary>
    public static FlagPlace ClassifyFlag(int markerCount, uint flagTerritory, uint currentTerritory)
    {
        if (markerCount <= 0) return FlagPlace.None;
        if (currentTerritory == 0) return FlagPlace.Unknown;
        return flagTerritory == currentTerritory ? FlagPlace.CurrentZone : FlagPlace.OtherZone;
    }

    /// <summary>「飛到旗標」現在不能按的原因；可以按回 <see langword="null"/>。不知道的項目不擋（vnavmesh 沒旗標時自己什麼都不做）。</summary>
    /// <param name="vnavLoaded">vnavmesh 有沒有載入；<see langword="null"/>＝還沒問過。</param>
    /// <param name="navReady">導航網格載完沒；<see langword="null"/>＝問不到。</param>
    public static string? FlyToFlagBlocker(bool? vnavLoaded, bool? navReady, FlagPlace flag) =>
        vnavLoaded switch
        {
            null => "正在確認 vnavmesh 有沒有載入…",
            false => "vnavmesh 沒有安裝或沒有載入",
            _ when navReady == false => "vnavmesh 的導航網格還沒載完，等一下再按",
            _ when flag == FlagPlace.None => "地圖上沒有插旗",
            _ when flag == FlagPlace.OtherZone => "旗標在別的區域（vnavmesh 只能在目前所在的區域裡飛）",
            _ => null,
        };

    private static bool Fits(
        DockPlacement placement, Vector2 anchorPos, Vector2 anchorSize, Vector2 dockSize, float shift, float gap, Vector2 display)
    {
        var pos = Place(placement, anchorPos, anchorSize, dockSize, shift, gap);
        return placement switch
        {
            DockPlacement.Above => pos.Y >= 0,
            DockPlacement.Right => pos.X + dockSize.X <= display.X,
            DockPlacement.Left => pos.X >= 0,
            _ => pos.Y + dockSize.Y <= display.Y,
        };
    }

    private static Vector2 Place(
        DockPlacement placement, Vector2 anchorPos, Vector2 anchorSize, Vector2 dockSize, float shift, float gap) =>
        placement switch
        {
            DockPlacement.Above => new Vector2(anchorPos.X + shift, anchorPos.Y - dockSize.Y - gap),
            DockPlacement.Right => new Vector2(anchorPos.X + anchorSize.X + gap, anchorPos.Y + shift),
            DockPlacement.Left => new Vector2(anchorPos.X - dockSize.X - gap, anchorPos.Y + shift),
            _ => new Vector2(anchorPos.X + shift, anchorPos.Y + anchorSize.Y + gap),
        };

    private static DockPlacement Opposite(DockPlacement placement) => placement switch
    {
        DockPlacement.Above => DockPlacement.Below,
        DockPlacement.Right => DockPlacement.Left,
        DockPlacement.Left => DockPlacement.Right,
        _ => DockPlacement.Above,
    };

    /// <summary>白名單裡與 <paramref name="verb"/> 逐字相同（區分大小寫）的那一份；沒有回 null。</summary>
    private static string? Find(IReadOnlyCollection<string> verbs, ReadOnlySpan<char> verb)
    {
        // 陣列走索引：經介面列舉每次配置一個列舉器。
        if (verbs is string[] array)
        {
            foreach (var v in array)
            {
                if (verb.SequenceEqual(v)) return v;
            }

            return null;
        }

        foreach (var v in verbs)
        {
            if (verb.SequenceEqual(v)) return v;
        }

        return null;
    }
}
