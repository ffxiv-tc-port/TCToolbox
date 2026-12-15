using System;
using System.Collections.Generic;

namespace TCToolbox.Core;

/// <summary>判「僱員容器裡現在是哪一位僱員的資料」：通過才把快照記到那位僱員名下。</summary>
/// <remarks>
/// 契約：純邏輯，只用 BCL（離線探針直接編這個檔）；呼叫端每次觀察傳當幀讀到的值，不保存原生指標。
/// 僱員容器離開僱員後不清空（載入旗標也留著），換下一位的過渡期裡容器可能還是上一位的。所以寧可這次不記，也不記到別人頭上：
/// ① 每次「傳喚出一位僱員」（傳喚出現，或選取的僱員／僱員物件換了）才開始判，插件載入時已經在場的那位不判；
/// ② 容器內容等於上一位在場期間看過的任何一版（載入後還沒傳喚過＝第一次觀察到的那版）＝還是舊的；③ 僱員背包有東西的格數
/// 要等於僱員清單的道具數；②③ 第一次都過＝認定。④ 認定後同一份內容連續 <see cref="StableMs"/> 不變才記，之後的變動照記、
/// 不再比道具數；中間沒傳喚過別人、再傳喚同一位＝沿用認定。
/// </remarks>
public sealed class RetainerSnapshotGate
{
    public const int StableMs = 1_000;

    /// <summary>每次傳喚最多記幾版「上一位看過的內容」（正常只有幾版）；滿了仍會補上最後一版。</summary>
    public const int MaxStale = 1_024;

    /// <param name="Summoned">在傳喚鈴前、而且物件表裡看得到選取的那位僱員。</param>
    /// <param name="Loaded">僱員裝備欄與僱員背包七頁都已載入。</param>
    /// <param name="Fingerprint">僱員裝備欄、背包、出售列表內容的雜湊（含各容器載入與否）。</param>
    /// <param name="BagCount">僱員背包有東西的格數。</param>
    /// <param name="ExpectedBagCount">僱員清單記的這位僱員的道具數；讀不到＝-1（一律不記）。</param>
    public readonly record struct Observation(
        bool Summoned, ulong RetainerId, uint ObjectId, bool Loaded, ulong Fingerprint, int BagCount, int ExpectedBagCount);

    private enum State
    {
        Idle,
        Armed,
        Owned,
    }

    private bool seen;
    private bool summoned;
    private ulong retainerId;
    private uint objectId;
    private State state;

    private HashSet<ulong> stale = [];
    private HashSet<ulong> seenThisSummon = [];

    private bool hasLast;
    private ulong last;

    private bool hasCandidate;
    private ulong candidate;
    private DateTime candidateSince;

    private ulong lastOwned;
    private ulong recordedFor;
    private ulong recordedFingerprint;

    /// <summary>這次傳喚開始判的時間（還沒認定＝有值）。</summary>
    public DateTime? ArmedAt { get; private set; }

    /// <summary>還沒認定的原因（給 log）；認定或沒在判時為空。</summary>
    public string Waiting { get; private set; } = string.Empty;

    public void Reset()
    {
        seen = false;
        state = State.Idle;
        stale = [];
        seenThisSummon = [];
        hasLast = false;
        hasCandidate = false;
        lastOwned = 0;
        recordedFor = 0;
        recordedFingerprint = 0;
        ArmedAt = null;
        Waiting = string.Empty;
    }

    /// <returns>這次要記到誰名下（RetainerId）；不記＝0。</returns>
    public ulong Observe(in Observation o, DateTime now)
    {
        if (!seen)
        {
            seen = true;
            summoned = o.Summoned;
            retainerId = o.RetainerId;
            objectId = o.ObjectId;
            if (o.Loaded) stale.Add(o.Fingerprint);
            if (o.Summoned) Remember(o);
            return 0;
        }

        var arrived = o.Summoned && (!summoned || o.RetainerId != retainerId || o.ObjectId != objectId);
        summoned = o.Summoned;
        retainerId = o.RetainerId;
        objectId = o.ObjectId;

        if (arrived)
        {
            if (seenThisSummon.Count > 0)
            {
                if (hasLast) seenThisSummon.Add(last);
                stale = seenThisSummon;
            }

            seenThisSummon = [];
            hasLast = false;
            hasCandidate = false;
            if (o.RetainerId != 0 && o.RetainerId == lastOwned)
            {
                state = State.Owned;
            }
            else
            {
                state = State.Armed;
                lastOwned = 0;
                ArmedAt = now;
            }
        }
        else if (!o.Summoned)
        {
            state = State.Idle;
            hasCandidate = false;
            ArmedAt = null;
            Waiting = string.Empty;
            return 0;
        }

        Remember(o);
        if (state == State.Idle) return 0;

        if (!o.Loaded || o.RetainerId == 0)
        {
            hasCandidate = false;
            Waiting = "僱員容器還沒載入";
            return 0;
        }

        if (state == State.Armed)
        {
            if (stale.Contains(o.Fingerprint))
            {
                hasCandidate = false;
                Waiting = "容器內容還是上一位的";
                return 0;
            }

            if (o.ExpectedBagCount < 0 || o.BagCount != o.ExpectedBagCount)
            {
                hasCandidate = false;
                Waiting = $"僱員背包 {o.BagCount} 格有東西、僱員清單記 {(o.ExpectedBagCount < 0 ? "?" : o.ExpectedBagCount.ToString())} 件";
                return 0;
            }

            state = State.Owned;
            lastOwned = o.RetainerId;
            ArmedAt = null;
        }

        if (!hasCandidate || candidate != o.Fingerprint)
        {
            hasCandidate = true;
            candidate = o.Fingerprint;
            candidateSince = now;
            Waiting = "等內容穩定";
            return 0;
        }

        if ((now - candidateSince).TotalMilliseconds < StableMs) return 0;

        Waiting = string.Empty;
        if (recordedFor == o.RetainerId && recordedFingerprint == o.Fingerprint) return 0;

        recordedFor = o.RetainerId;
        recordedFingerprint = o.Fingerprint;
        return o.RetainerId;
    }

    private void Remember(in Observation o)
    {
        if (!o.Loaded) return;
        hasLast = true;
        last = o.Fingerprint;
        if (seenThisSummon.Count < MaxStale) seenThisSummon.Add(o.Fingerprint);
    }
}
