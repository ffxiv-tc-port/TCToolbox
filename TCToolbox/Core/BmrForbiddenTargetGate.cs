using System;

namespace TCToolbox.Core;

/// <summary>
/// 自動選中目標讀 Bossmod Reborn「不要打」清單的純邏輯（不碰 Dalamud），<see cref="Modules.AutoRetarget"/> 與離線探針共用。
/// 契約：<c>BossMod.Hints.ForbiddenTargets</c>（實例 id＝EntityId）與 <c>BossMod.Hints.ForbiddenTargetPriorities</c> 同一拍讀、逐項對應，
/// 只有優先度 ≤ <see cref="PriorityForbidden"/> 的才跳過；-3（Undesirable）含所有還沒跟我方開打的怪，擋了就選不到怪。
/// 讀不到（沒載入、沒端點、型別或長度對不上）＝這一拍不過濾，每種原因只記一次，之後隔 <see cref="RetryMs"/> 才再問。
/// </summary>
internal sealed class BmrForbiddenTargetGate
{
    /// <summary>BMR <c>AIHints.Enemy.PriorityForbidden</c>。</summary>
    internal const int PriorityForbidden = -4;
    internal const long RetryMs = 30_000;

    internal enum FetchKind { Ok, NotReady, TypeMismatch, Error }

    /// <param name="Detail">失敗時的例外型別名，只進 log。</param>
    internal readonly record struct Fetch(FetchKind Kind, ulong[]? Ids, int[]? Priorities, string? Detail = null);

    /// <summary>只在讀到的那一拍內用，不存起來。default＝不過濾。</summary>
    internal readonly struct Snapshot
    {
        private readonly ulong[]? _ids;
        private readonly int[]? _priorities;

        internal Snapshot(ulong[] ids, int[] priorities)
        {
            _ids = ids;
            _priorities = priorities;
        }

        internal bool IsForbidden(ulong entityId, out int priority)
        {
            priority = 0;
            if (_ids == null || _priorities == null)
                return false;
            for (var i = 0; i < _ids.Length; ++i)
            {
                if (_ids[i] != entityId)
                    continue;
                priority = _priorities[i];
                return priority <= PriorityForbidden;
            }
            return false;
        }
    }

    /// <summary>最近一次讀取失敗的原因；成功或還沒讀過＝null。給設定頁顯示用。</summary>
    internal string? LastFailure { get; private set; }

    private long _retryAtMs;
    private int _failuresLogged;
    private bool _connectedLogged;
    private bool _skipLogged;

    /// <summary>每拍都呼叫：離開戰鬥後下一段戰鬥的「跳過」再記一次。</summary>
    internal void NoteCombat(bool inCombat)
    {
        if (!inCombat)
            _skipLogged = false;
    }

    /// <summary><paramref name="log"/> 非 null 時寫一行 Information。</summary>
    internal Snapshot Read(long nowMs, Func<Fetch> fetch, out string? log)
    {
        log = null;
        if (nowMs < _retryAtMs)
            return default;
        var f = fetch();
        var reason = f.Kind switch
        {
            FetchKind.NotReady => "Bossmod Reborn 沒載入或版本沒有 BossMod.Hints.ForbiddenTargets／ForbiddenTargetPriorities",
            FetchKind.TypeMismatch => $"Bossmod Reborn 的「不要打」端點型別對不上（{f.Detail ?? "?"}）",
            FetchKind.Error => $"讀 Bossmod Reborn 的「不要打」清單失敗（{f.Detail ?? "?"}）",
            _ when f.Ids == null || f.Priorities == null || f.Ids.Length != f.Priorities.Length =>
                $"Bossmod Reborn 的「不要打」清單與優先度長度對不上（{f.Ids?.Length.ToString() ?? "null"}／{f.Priorities?.Length.ToString() ?? "null"}）",
            _ => null,
        };
        LastFailure = reason;
        if (reason != null)
        {
            _retryAtMs = nowMs + RetryMs;
            // Kind 為 Ok 卻走到這裡＝長度對不上，正好用 Ok 那一位元。
            var bit = 1 << (int)f.Kind;
            if ((_failuresLogged & bit) == 0)
            {
                _failuresLogged |= bit;
                log = reason + "：照舊自動選目標、不過濾";
            }
            return default;
        }
        if (!_connectedLogged)
        {
            _connectedLogged = true;
            log = "已讀到 Bossmod Reborn 的「不要打」清單：只跳過優先度 ≤ -4（打了可能滅團）的敵人";
        }
        return new Snapshot(f.Ids!, f.Priorities!);
    }

    /// <summary>真的跳過一個範圍內的敵人時呼叫；回非 null＝寫一行 Information（每段戰鬥一次）。</summary>
    internal string? NoteSkipped(string name, ulong entityId, int priority)
    {
        if (_skipLogged)
            return null;
        _skipLogged = true;
        return $"跳過 Bossmod Reborn 標成不要打的敵人：{name}（{entityId:X8}，優先度 {priority}）";
    }
}
