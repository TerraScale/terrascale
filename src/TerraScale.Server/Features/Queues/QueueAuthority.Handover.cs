using System.Collections.Concurrent;
using System.Security.Cryptography;
using NATS.Client.Core;
using NATS.Client.KeyValueStore;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Queues;

public sealed partial class QueueAuthority
{
    private const int MaxHandoverConcurrency = 256;
    private static readonly TimeSpan HandoverDeadline = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan HandoverOpenPortsBudget = TimeSpan.FromSeconds(7);
    private static readonly TimeSpan HandoverCallsMaySaveBudget = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan HandoverSwapBudget = TimeSpan.FromSeconds(9);
    private static readonly TimeSpan HandoverConfirmBudget = TimeSpan.FromSeconds(8);

    private readonly Lock _handoverLock = new();
    private Task? _handoverTask;

    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async Task StoppingAsync(CancellationToken cancellationToken)
    {
        if (_nats is null) { return; }
        try { await StartPlannedHandover().WaitAsync(HandoverOpenPortsBudget, _time, cancellationToken).ConfigureAwait(false); }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException) { }
    }

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private Task StartPlannedHandover()
    {
        lock (_handoverLock)
        {
            return _handoverTask ??= Task.Run(ExecutePlannedHandoverAsync, CancellationToken.None);
        }
    }

    private async Task ExecutePlannedHandoverAsync()
    {
        if (_nats is null) { return; }
        Interlocked.Exchange(ref _handingOver, 1);
        var started = _time.GetTimestamp();
        using var overall = new CancellationTokenSource(HandoverDeadline, _time);
        var ct = overall.Token;

        await Task.WhenAny(_retirementHandover, Task.Delay(HandoverSwapBudget, _time, ct)).ConfigureAwait(false);
        var owned = OwnedDatabases();
        if (owned.Count == 0)
        {
            Interlocked.Exchange(ref _stopping, 1);
            if (await DrainAllActiveOpsAsync(ct).ConfigureAwait(false)
                && OwnedDatabases().Count == 0
                && !HasUnfinishedMovesOwnedBySelf())
            {
                await MarkLeaseStoppedAsync(ct).ConfigureAwait(false);
            }
            ExpireLease(Volatile.Read(ref _leaseGeneration));
            return;
        }

        var result = await HandOverAsync(owned, started, ct).ConfigureAwait(false);
        Interlocked.Exchange(ref _stopping, 1);
        if (result is { } done
            && done.Skipped == 0
            && done.Unconfirmed == 0
            && done.HandedOver + done.SingleServer == owned.Count
            && await DrainAllActiveOpsAsync(ct).ConfigureAwait(false)
            && !HasUnfinishedMovesOwnedBySelf()
            && !HasUnexpectedOwnedDatabases(done.SingleServerKeys))
        {
            await MarkLeaseStoppedAsync(ct).ConfigureAwait(false);
        }
        ExpireLease(Volatile.Read(ref _leaseGeneration));
    }

    private bool HasUnexpectedOwnedDatabases(HashSet<string> singleServerKeys)
    {
        foreach (var (dbKey, entry) in _dbOwners)
        {
            if (string.Equals(entry.Payload.Owner, _config.Node, StringComparison.Ordinal)
                && QueueOwnerEncoding.IsServing(entry.Payload)
                && !singleServerKeys.Contains(dbKey))
            {
                return true;
            }
        }
        return false;
    }

    private async ValueTask<bool> DrainAllActiveOpsAsync(CancellationToken ct)
    {
        while (true)
        {
            var pending = false;
            foreach (var (_, counter) in _activeOps)
            {
                if (counter.WaitDrained() is { } drained)
                {
                    pending = true;
                    try { await drained.WaitAsync(ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return false; }
                }
            }
            if (!pending) { return true; }
        }
    }

    private bool HasUnfinishedMovesOwnedBySelf()
    {
        foreach (var (_, entry) in _dbOwners)
        {
            if (string.Equals(entry.Payload.Owner, _config.Node, StringComparison.Ordinal) && !QueueOwnerEncoding.IsServing(entry.Payload))
            {
                return true;
            }
        }
        return false;
    }

    private List<(string DbKey, CachedOwner Entry)> OwnedDatabases()
    {
        var owned = new List<(string DbKey, CachedOwner Entry)>();
        foreach (var (dbKey, entry) in _dbOwners)
        {
            if (string.Equals(entry.Payload.Owner, _config.Node, StringComparison.Ordinal) && QueueOwnerEncoding.IsServing(entry.Payload))
            {
                owned.Add((dbKey, entry));
            }
        }
        return owned;
    }

    private async Task<List<PeerDescriptor>> PeersThatTakeQueuesAsync(CancellationToken ct)
    {
        var peers = _discovery.GetPeers();
        var answers = await Task.WhenAll(peers.Select(peer => IsQueuePeerAnsweringAsync(peer, ct))).ConfigureAwait(false);
        return [.. peers.Where((_, index) => answers[index])];
    }

    private readonly record struct HandoverResult(int HandedOver, int Skipped, int SingleServer, int Unconfirmed, HashSet<string> SingleServerKeys);

    private async Task<HandoverResult?> HandOverAsync(List<(string DbKey, CachedOwner Entry)> owned, long started, CancellationToken ct)
    {
        List<PeerDescriptor> reachablePeers;
        try { reachablePeers = await PeersThatTakeQueuesAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return null; }
        if (reachablePeers.Count == 0)
        {
            LogNobodyTakesQueues(_logger, owned.Count);
            return null;
        }

        var byTarget = new ConcurrentDictionary<string, ConcurrentBag<string>>(StringComparer.Ordinal);
        var handedOver = new ConcurrentBag<string>();
        var singleServerKeys = new ConcurrentBag<string>();
        var skipped = 0;
        var skippedSingleServer = 0;
        var rr = 0;

        INatsKVStore store;
        string bucketId;
        try
        {
            using var storeLimit = new CancellationTokenSource(TimeSpan.FromMilliseconds(3000), _time);
            using var storeLinked = CancellationTokenSource.CreateLinkedTokenSource(ct, storeLimit.Token);
            (store, bucketId) = await EnsureStoreAndBucketAsync(storeLinked.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is NatsException or TimeoutException or IOException or OperationCanceledException)
        {
            LogUnavailable(_logger, ex.GetType().Name);
            return null;
        }

        var swapBudgetLeft = HandoverSwapBudget - _time.GetElapsedTime(started);
        if (swapBudgetLeft > TimeSpan.Zero)
        {
            using var swapCts = new CancellationTokenSource(swapBudgetLeft, _time);
            using var swapLinked = CancellationTokenSource.CreateLinkedTokenSource(ct, swapCts.Token);
            var saveBudgetLeft = HandoverCallsMaySaveBudget - _time.GetElapsedTime(started);
            using var maySave = new CancellationTokenSource(saveBudgetLeft > TimeSpan.Zero ? saveBudgetLeft : TimeSpan.Zero, _time);
            var options = new ParallelOptions { MaxDegreeOfParallelism = MaxHandoverConcurrency, CancellationToken = swapLinked.Token };
            try
            {
                await Parallel.ForEachAsync(owned, options, async (item, token) =>
                {
                    if (item.Entry.Payload.ProjectId is not { Length: > 0 } pid || item.Entry.Payload.DatabaseName is not { Length: > 0 } dbName || item.Entry.Payload.DatabaseId is not { Length: > 0 } dbId)
                    {
                        Interlocked.Increment(ref skipped);
                        return;
                    }
                    var dbLookup = await _systemStore.GetDatabaseByNameAsync(pid, dbName, token).ConfigureAwait(false);
                    if (dbLookup is not DatabaseInfo info || !string.Equals(info.Id, dbId, StringComparison.Ordinal))
                    {
                        if (dbLookup is SystemStorageError) { Interlocked.Increment(ref skipped); }
                        return;
                    }
                    var target = PickHandoverTarget(reachablePeers, info.Regions, ref rr);
                    if (target is null)
                    {
                        if (IsSingleServerDatabase(info))
                        {
                            singleServerKeys.Add(item.DbKey);
                            Interlocked.Increment(ref skippedSingleServer);
                        }
                        else { Interlocked.Increment(ref skipped); }
                        return;
                    }
                    RefuseNewCalls(item.DbKey);
                    await WaitForRunningCallsAsync(item.DbKey, maySave.Token).ConfigureAwait(false);
                    MarkDraining(item.DbKey);
                    if (!await WaitForRunningCallsAsync(item.DbKey, token).ConfigureAwait(false))
                    {
                        Interlocked.Increment(ref skipped);
                        return;
                    }
                    var engineKey = SystemStore.ResolveEngineKey(pid, dbName);
                    long lastSeq;
                    long restoreEpoch;
                    if (!_replication.TryGetLocalQueueWatermarkFast(engineKey, out lastSeq, out restoreEpoch))
                    {
                        var wm = await _replication.GetLocalQueueWatermarkAsync(engineKey, token).ConfigureAwait(false);
                        if (wm is not { } read)
                        {
                            Interlocked.Increment(ref skipped);
                            return;
                        }
                        lastSeq = read.LastSeq;
                        restoreEpoch = read.RestoreEpoch;
                    }
                    var moveId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
                    var released = item.Entry.Payload with
                    {
                        State = QueueOwnerStates.Released,
                        BucketId = bucketId,
                        ToNode = target.Node,
                        ToRegion = target.Region,
                        MoveId = moveId,
                        LastSeq = lastSeq,
                        RestoreEpoch = restoreEpoch,
                    };
                    try
                    {
                        var swapped = await store.TryUpdateAsync(item.DbKey, QueueOwnerEncoding.Serialize(released), item.Entry.Revision, cancellationToken: token).ConfigureAwait(false);
                        if (swapped.Success)
                        {
                            ApplyOwner(item.DbKey, released, swapped.Value, bucketId, fromNatsDirect: true);
                            byTarget.GetOrAdd(target.Node, static _ => []).Add(item.DbKey);
                            handedOver.Add(item.DbKey);
                        }
                        else
                        {
                            Interlocked.Increment(ref skipped);
                        }
                    }
                    catch (Exception ex) when (!token.IsCancellationRequested && ex is NatsException or TimeoutException or IOException or OperationCanceledException)
                    {
                        Interlocked.Increment(ref skipped);
                    }
                }).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }

        var unconfirmed = 0;
        if (!byTarget.IsEmpty)
        {
            await Task.WhenAll(byTarget.Select(pair => NotifyHandoverTargetAsync(pair.Key, [.. pair.Value], ct))).ConfigureAwait(false);
            var waitUntil = started + ToTicks(HandoverConfirmBudget);
            while (true)
            {
                unconfirmed = 0;
                foreach (var dbKey in handedOver)
                {
                    if (_dbOwners.TryGetValue(dbKey, out var cur)
                        && string.Equals(cur.Payload.Owner, _config.Node, StringComparison.Ordinal)
                        && string.Equals(cur.Payload.State, QueueOwnerStates.Released, StringComparison.Ordinal))
                    {
                        unconfirmed++;
                    }
                }
                if (unconfirmed == 0 || _time.GetTimestamp() >= waitUntil || ct.IsCancellationRequested) { break; }
                try { await Task.Delay(TimeSpan.FromMilliseconds(50), _time, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
        else
        {
            unconfirmed = handedOver.Count;
        }

        LogHandoverFinished(_logger, handedOver.Count, owned.Count, skippedSingleServer, (long)_time.GetElapsedTime(started).TotalMilliseconds);
        return new HandoverResult(handedOver.Count, skipped, skippedSingleServer, unconfirmed, new HashSet<string>(singleServerKeys, StringComparer.Ordinal));
    }

    private void RefuseNewCalls(string dbKey)
    {
        while (_dbOwners.TryGetValue(dbKey, out var cur) && !cur.Draining && !_dbOwners.TryUpdate(dbKey, WithTimes(cur, cur with { Draining = true }), cur)) { }
    }

    private async ValueTask<bool> WaitForRunningCallsAsync(string dbKey, CancellationToken ct)
    {
        while (_activeOps.TryGetValue(dbKey, out var running) && running.WaitDrained() is { } drained)
        {
            try { await drained.WaitAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return false; }
        }
        return true;
    }

    private PeerDescriptor? PickHandoverTarget(List<PeerDescriptor> reachablePeers, IReadOnlyList<string> regions, ref int roundRobin)
    {
        var count = reachablePeers.Count;
        var start = Interlocked.Increment(ref roundRobin);
        PeerDescriptor? live = null;
        PeerDescriptor? fallback = null;
        for (var i = 0; i < count; i++)
        {
            var peer = reachablePeers[(start + i) % count];
            if (!DatabaseRegions.AllowsRegion(regions, peer.Region)) { continue; }
            if (IsNodeLeaseLive(peer.Node))
            {
                if (string.Equals(peer.Region, _config.Region, StringComparison.OrdinalIgnoreCase)) { return peer; }
                live ??= peer;
            }
            fallback ??= peer;
        }
        return live ?? fallback;
    }

    private async Task NotifyHandoverTargetAsync(string targetNode, List<string> keys, CancellationToken ct)
    {
        if (_discovery.Find(targetNode) is not { } peer || keys.Count == 0) { return; }
        if (IsPeerKnownLegacy(targetNode))
        {
            var opts = new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = ct };
            try { await Parallel.ForEachAsync(keys, opts, async (key, _) => await SendRefreshQuietlyAsync(targetNode, key).ConfigureAwait(false)).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            return;
        }
        for (var offset = 0; offset < keys.Count; offset += ProgressBatchSize)
        {
            var batch = keys.GetRange(offset, Math.Min(ProgressBatchSize, keys.Count - offset));
            try
            {
                using var timer = new CancellationTokenSource(PeerProbeTimeout, _time);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timer.Token);
                using var request = CreatePeerPost(peer, "internal/queues/refresh-batch", new QueueRefreshBatchRequest(batch));
                using var response = await _internalHttp.SendAsync(request, linked.Token).ConfigureAwait(false);
                if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    RecordPeerLeaseVersion(peer.Node, 0);
                    var opts = new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = ct };
                    await Parallel.ForEachAsync(batch, opts, async (key, _) => await SendRefreshQuietlyAsync(targetNode, key).ConfigureAwait(false)).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException or OperationCanceledException) { }
        }
    }
}
