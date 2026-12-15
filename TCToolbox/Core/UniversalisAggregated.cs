using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace TCToolbox.Core;

/// <summary>一次聚合查詢（一個世界、最多 <see cref="UniversalisAggregated.BatchSize"/> 件物品）的結果。</summary>
/// <param name="Error"><c>null</c>＝成功；非 null 時 <paramref name="Items"/> 是空的，<paramref name="Requested"/> 全部算失敗。</param>
internal sealed record AggregatedBatch(
    uint WorldId,
    uint[] Requested,
    IReadOnlyDictionary<uint, WorldItemMarket> Items,
    IReadOnlyList<uint> Failed,
    long FetchedAtUnixMs,
    string? Error);

/// <summary>
/// 向 Universalis 的聚合端點批次查「某世界、多件物品」的最低掛單、成交均價、日銷量。
/// </summary>
/// <remarks>
/// 🔴 紅線：純顯示。只送 HTTP GET，網址只有世界編號與物品編號（不送角色名等任何個資）；每一次都必須是使用者當下按的，這裡不排程。
/// 🔴 抓取跑在背景執行緒、不碰 Dalamud 服務（<c>Svc.Log</c> 是 Serilog，執行緒安全）；結果經佇列交給主執行緒，主執行緒用 <see cref="TryTake"/> 取走。
/// HTTP 走 <see cref="UniversalisHub"/> 的互動通道（節奏、重試、每小時上限都在那裡）；整輪標成一段互動工作，期間背景查價讓路。
/// 結果寫進共用表；單件 400 才算「Universalis 查無」，多件 400 整批算失敗。
/// </remarks>
internal sealed class UniversalisAggregated : IDisposable
{
    /// <summary>聚合端點一次最多 100 件。</summary>
    public const int BatchSize = UniversalisAgg.MaxItemsPerRequest;

    private readonly UniversalisHub hub;
    private readonly ConcurrentQueue<AggregatedBatch> results = new();
    private CancellationTokenSource? cts = new();
    private int inFlight;
    private int done;
    private int total;

    public UniversalisAggregated(UniversalisHub hub) => this.hub = hub;

    public bool IsFetching => Volatile.Read(ref inFlight) != 0;

    /// <summary>這一輪已完成／總共的請求數。</summary>
    public (int Done, int Total) Progress => (Volatile.Read(ref done), Volatile.Read(ref total));

    /// <summary>排一輪查詢；已有一輪在路上時回 false。</summary>
    /// <param name="work">每個世界要查的物品（呼叫端已去重）。</param>
    public bool TryStart(IReadOnlyList<(uint WorldId, uint[] ItemIds)> work)
    {
        var tokenSource = cts;
        if (tokenSource == null || work.Count == 0) return false;
        if (Interlocked.CompareExchange(ref inFlight, 1, 0) != 0) return false;

        var batches = new List<(uint WorldId, uint[] Items)>();
        foreach (var (worldId, items) in work)
        {
            for (var i = 0; i < items.Length; i += BatchSize)
                batches.Add((worldId, items.Skip(i).Take(BatchSize).ToArray()));
        }

        Volatile.Write(ref done, 0);
        Volatile.Write(ref total, batches.Count);
        var token = tokenSource.Token;
        _ = Task.Run(() => RunAll(batches, token), token);
        return true;
    }

    /// <summary>取走一批已完成的結果。<b>只在主執行緒呼叫。</b></summary>
    public bool TryTake(out AggregatedBatch batch) => results.TryDequeue(out batch!);

    private async Task RunAll(List<(uint WorldId, uint[] Items)> batches, CancellationToken token)
    {
        try
        {
            using var demand = hub.BeginInteractive();
            for (var i = 0; i < batches.Count; i++)
            {
                var (worldId, items) = batches[i];
                results.Enqueue(await FetchWithRetry(worldId, items, token).ConfigureAwait(false));
                Interlocked.Increment(ref done);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException && token.IsCancellationRequested)
        {
            // 停用／卸載途中，不是錯誤。
        }
        catch (Exception ex)
        {
            Svc.Log.Information($"[VentureValue] 查價中斷：{ex.GetType().Name} {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref inFlight, 0);
        }
    }

    private async Task<AggregatedBatch> FetchWithRetry(uint worldId, uint[] items, CancellationToken token)
    {
        var url = $"https://universalis.app/api/v2/aggregated/{worldId}/{string.Join(',', items)}";
        var reply = await hub.SendAsync(
            UniversalisLane.Interactive, url, "[VentureValue]", $"世界 {worldId}，{items.Length} 件", token).ConfigureAwait(false);
        var now = hub.Clock();
        if (reply.Payload == null)
        {
            if (reply.Status != 400 || items.Length != 1) return Failure(worldId, items, reply.Error ?? "未知錯誤");
            hub.RecordNotListed(worldId, items[0], now);
            return new AggregatedBatch(worldId, items, new Dictionary<uint, WorldItemMarket>(), items, now, null);
        }

        if (!hub.RecordAggregated(worldId, items, reply.Payload, now, out var results, out var failed))
            return Failure(worldId, items, "回應形狀不對");

        var parsed = new Dictionary<uint, WorldItemMarket>(results.Count);
        foreach (var e in results) parsed[e.ItemId] = VentureValueMath.Project(e.Raw, worldId);
        return new AggregatedBatch(worldId, items, parsed, failed, now, null);
    }

    private static AggregatedBatch Failure(uint worldId, uint[] items, string error) =>
        new(worldId, items, new Dictionary<uint, WorldItemMarket>(), [], DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), error);

    public void Dispose()
    {
        Interlocked.Exchange(ref cts, null)?.Cancel();
        while (results.TryDequeue(out _)) { }
    }
}
