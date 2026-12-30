using System;
using System.Collections.Generic;
using System.Text;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Interface.Utility.Raii;
using TCToolbox.Core;
using TcUiKit;
using GameAchievement = FFXIVClientStructs.FFXIV.Client.Game.UI.Achievement;

namespace TCToolbox.Modules;

// 本檔：批次讀取瀏覽結果中「確認未完成」成就的進度。
// 契約：遊戲只有一組進度欄位，一次只送一筆、等到回應或逾時才送下一筆，絕不平行；
// 逾時、無效回應只記失敗並跳過，不改動已記錄的數字；換區暫停，登出或換角整批作廢；只在按鈕後跑。
public sealed unsafe partial class AchievementProgressTracker
{
    /// <summary>別人的查詢還在途時，最多等它多久就先停下（之後可按「繼續」）。</summary>
    private const int SlotWaitMs = 2_000;

    /// <summary>批次中逐筆寫進記錄的筆數上限；其餘只進結束摘要。</summary>
    private const int BatchLogSamples = 3;

    /// <summary>「完成位元與進度對不上」最多記幾筆（校準用診斷）。</summary>
    private const int BatchMismatchLogLimit = 5;

    private sealed class BatchState
    {
        public required List<uint> Pending;
        public int Next;
        public int Success;
        public int Skipped;
        public readonly List<(uint Id, string Reason)> Failures = [];
        public int Logged;
        public int MismatchLogged;
        public bool TrackedChanged;
    }

    private BatchState? batch;
    private bool batchRunning;
    private uint batchInFlightId;
    private long batchSentAt;
    private bool batchSawPending;
    private bool batchStaleRisk;
    private uint batchLastTimedOutId;
    private long batchSlotWaitStart;
    private long batchLastSendAt;
    private long batchPausedAt;
    private string batchSummary = string.Empty;

    private readonly TextCache<(int, int, int, int, int)> batchProgressText = new();
    private readonly TextCache<int> batchStartLabel = new();
    private readonly TextCache<int> batchResumeLabel = new();
    private readonly TextCache<int> batchRetryLabel = new();

    private int BatchRemaining => batch == null ? 0 : batch.Pending.Count - batch.Next;

    private void StartBatch(List<uint> ids, string what)
    {
        if (batchRunning || queue.IsBusy || ids.Count == 0) return;

        batch = new BatchState { Pending = ids };
        ResumeBatch(what);
    }

    private void ResumeBatch(string what)
    {
        if (batch == null || batchRunning) return;

        batchRunning = true;
        batchInFlightId = 0;
        batchSlotWaitStart = 0;
        batchPausedAt = 0;
        batchSummary = string.Empty;
        Svc.Log.Information(
            $"[{InternalName}] 開始批次讀取進度（{what}）：{BatchRemaining} 筆，一次一筆、" +
            $"間隔 {Math.Max(200, Config.RequestIntervalMs)}ms、每筆最多等 {Math.Max(3_000, Config.ResponseTimeoutMs)}ms。");
    }

    private void RetryFailures()
    {
        if (batch == null || batchRunning || queue.IsBusy || batch.Failures.Count == 0 || BatchRemaining > 0) return;

        var ids = new List<uint>(batch.Failures.Count);
        foreach (var (id, _) in batch.Failures) ids.Add(id);
        StartBatch(ids, "重試失敗項");
    }

    private void StopBatch(string reason)
    {
        if (!batchRunning) return;

        // 已送出但沒等到回應的那一筆算「跳過」，不算成功也不重送。
        if (batchInFlightId != 0 && batch != null) batch.Skipped++;
        batchInFlightId = 0;
        batchRunning = false;
        FinishBatchReport(reason);
    }

    private void AbandonBatch(string reason)
    {
        StopBatch(reason);
        batch = null;
    }

    private void FinishBatchReport(string reason)
    {
        var b = batch;
        if (b == null) return;

        if (b.TrackedChanged)
        {
            Plugin.Instance.Config.Save();
            b.TrackedChanged = false;
        }

        var summary = $"{reason}：成功 {b.Success}、失敗 {b.Failures.Count}、跳過 {b.Skipped}、未執行 {BatchRemaining}。";
        batchSummary = $"上次讀取：{summary}";
        Svc.Log.Information($"[{InternalName}] 批次讀取進度{summary}");
    }

    /// <summary>framework tick 上推進一步；擲例外由呼叫端收成停止。</summary>
    private void BatchStep()
    {
        var b = batch!;
        var now = Environment.TickCount64;

        if (Svc.Condition[ConditionFlag.BetweenAreas] || Svc.Condition[ConditionFlag.BetweenAreas51])
        {
            if (batchPausedAt == 0) batchPausedAt = now;
            return;
        }

        if (batchPausedAt != 0)
        {
            // 換區期間不計時：把等待起點往後推，回來接著等。
            var paused = now - batchPausedAt;
            batchSentAt += paused;
            if (batchSlotWaitStart != 0) batchSlotWaitStart += paused;
            batchPausedAt = 0;
        }

        var achievement = TryGetAchievement(out var problem);
        if (achievement == null)
        {
            StopBatch($"已停止：{problem}");
            return;
        }

        if (batchInFlightId != 0)
        {
            WaitForResponse(b, achievement, now);
            return;
        }

        if (b.Next >= b.Pending.Count)
        {
            batchRunning = false;
            FinishBatchReport("完成");
            return;
        }

        if (now - batchLastSendAt < Math.Max(200, Config.RequestIntervalMs)) return;

        // 遊戲只有一組進度欄位：別人的查詢（成就視窗、其他功能）還在途就先等；自己上一筆逾時留下的不算。
        if (achievement->ProgressRequestState == GameAchievement.AchievementState.Requested &&
            !(batchLastTimedOutId != 0 && achievement->ProgressAchievementId == batchLastTimedOutId))
        {
            if (batchSlotWaitStart == 0) batchSlotWaitStart = now;
            if (now - batchSlotWaitStart < SlotWaitMs) return;

            batchSlotWaitStart = 0;
            StopBatch("已暫停：遊戲的進度查詢一直被別的查詢占著，稍後按「繼續」接著讀");
            return;
        }

        batchSlotWaitStart = 0;

        if (GameAchievement.MemberFunctionPointers.RequestAchievementProgress == null)
        {
            StopBatch("已停止：這一版遊戲找不到查詢成就進度的函式");
            return;
        }

        var target = b.Pending[b.Next++];
        batchStaleRisk = achievement->ProgressRequestState == GameAchievement.AchievementState.Loaded &&
                         achievement->ProgressAchievementId == target;
        batchSawPending = false;
        achievement->RequestAchievementProgress(target);
        batchInFlightId = target;
        batchSentAt = now;
        batchLastSendAt = now;
    }

    private void WaitForResponse(BatchState b, GameAchievement* achievement, long now)
    {
        var state = achievement->ProgressRequestState;
        var id = achievement->ProgressAchievementId;
        if (state != GameAchievement.AchievementState.Loaded || id != batchInFlightId) batchSawPending = true;

        // 送出前欄位裡已經是同一筆的舊答案時，要先看到它離開「已載入」才採信，否則會讀到上一次的數字。
        if (state == GameAchievement.AchievementState.Loaded && id == batchInFlightId && (batchSawPending || !batchStaleRisk))
        {
            var current = achievement->ProgressCurrent;
            var max = achievement->ProgressMax;
            var target = batchInFlightId;
            batchInFlightId = 0;
            batchLastTimedOutId = 0;

            if (max == 0)
            {
                b.Failures.Add((target, $"伺服器回了無效的進度（{current}/0）"));
                return;
            }

            RecordBatchProgress(b, target, current, max);
            return;
        }

        if (now - batchSentAt <= Math.Max(3_000, Config.ResponseTimeoutMs)) return;

        b.Failures.Add((batchInFlightId, "等待回應逾時"));
        Svc.Log.Information($"[{InternalName}] 批次讀取：#{batchInFlightId} 等待回應逾時（欄位狀態 {state}、編號 {id}），跳過。");
        batchLastTimedOutId = batchInFlightId;
        batchInFlightId = 0;
    }

    private void RecordBatchProgress(BatchState b, uint id, uint current, uint max)
    {
        b.Success++;
        sessionProgress[id] = new ProgressSample(current, max, DateTime.UtcNow.Ticks);

        foreach (var entry in Config.Tracked)
        {
            if (entry.Id != id) continue;
            entry.Current = current;
            entry.Max = max;
            entry.UpdatedAtUtcTicks = DateTime.UtcNow.Ticks;
            b.TrackedChanged = true;
        }

        if (b.Logged < BatchLogSamples)
        {
            b.Logged++;
            Svc.Log.Information($"[{InternalName}] 批次讀取：#{id}「{DisplayNameOf(id)}」{current}/{max}");
        }

        // 校準用：完成位元說「未完成」但進度已滿（或反過來），代表其中一份資料讀錯了。
        var state = CompletionOf(id);
        var full = current >= max;
        if (b.MismatchLogged < BatchMismatchLogLimit &&
            ((state == Completion.Incomplete && full) || (state == Completion.Complete && !full)))
        {
            b.MismatchLogged++;
            Svc.Log.Information(
                $"[{InternalName}] 完成狀態與進度對不上：#{id}「{DisplayNameOf(id)}」完成位元＝{state}、進度 {current}/{max}。");
        }
    }

    private void DrawBatchControls()
    {
        if (batchRunning && batch is { } running)
        {
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(TcUi.ToneColor(TcTone.Caution),
                batchProgressText.Get((running.Next, running.Pending.Count, running.Success, running.Failures.Count, running.Skipped),
                    static k => $"讀取中 {k.Item1}/{k.Item2}（成功 {k.Item3}、失敗 {k.Item4}、跳過 {k.Item5}）"));
            ImGui.SameLine();
            if (ImGui.Button("停止讀取")) StopBatch("已由使用者停止");
            return;
        }

        var busy = queue.IsBusy;
        var disabled = busy || !completionLoaded || browseIncompleteCount == 0;
        if (disabled) ImGui.BeginDisabled();
        var start = ImGui.Button(batchStartLabel.Get(browseIncompleteCount, static n => $"讀取結果中未完成項的進度（{n} 筆）###achBatchStart"));
        if (disabled) ImGui.EndDisabled();
        if (TcUi.Hovered())
        {
            TcUi.Tooltip(busy
                ? "追蹤清單正在查詢，等它結束再按。"
                : !completionLoaded
                    ? $"完成狀態不知道（{completionProblem}），所以分不出哪些是未完成的。"
                    : browseIncompleteCount == 0
                        ? "目前的結果裡沒有確認未完成的成就。"
                        : "向伺服器依序查詢目前結果中每一筆確認未完成成就的進度：一次一筆、等到回應才查下一筆，可以隨時停止。");
        }

        if (start && !disabled)
        {
            var ids = new List<uint>(browseIncompleteCount);
            foreach (var row in browseResults)
            {
                if (CompletionOf(row.Id) == Completion.Incomplete) ids.Add(row.Id);
            }

            StartBatch(ids, "目前的瀏覽結果");
        }

        if (batch is not { } last) return;

        var remaining = BatchRemaining;
        if (remaining > 0)
        {
            ImGui.SameLine();
            using (ImRaii.Disabled(busy))
            {
                if (ImGui.Button(batchResumeLabel.Get(remaining, static n => $"繼續未執行項（{n}）###achBatchResume")))
                    ResumeBatch("繼續未執行項");
            }
        }

        if (last.Failures.Count > 0)
        {
            ImGui.SameLine();
            // 先把未執行的讀完再重試：重試會開新的一批，舊的未執行項就不再保留。
            using (ImRaii.Disabled(busy || remaining > 0))
            {
                if (ImGui.Button(batchRetryLabel.Get(last.Failures.Count, static n => $"重試失敗項（{n}）###achBatchRetry")))
                    RetryFailures();
            }

            if (TcUi.Hovered()) DrawFailureTooltip(last, remaining > 0);
        }

        if (batchSummary.Length > 0)
        {
            var tone = last.Failures.Count > 0 ? TcTone.Warning : TcTone.Unknown;
            TcUi.Status(tone, batchSummary);
        }
    }

    private void DrawFailureTooltip(BatchState b, bool resumeFirst)
    {
        var text = new StringBuilder(resumeFirst ? "先按「繼續未執行項」讀完，才能重試失敗項。\n\n失敗明細：" : "失敗明細：");
        var shown = 0;
        foreach (var (id, reason) in b.Failures)
        {
            if (shown++ >= 20)
            {
                text.Append($"\n…另有 {b.Failures.Count - 20} 筆");
                break;
            }

            text.Append($"\n#{id}「{DisplayNameOf(id)}」：{reason}");
        }

        TcUi.Tooltip(text.ToString());
    }
}
