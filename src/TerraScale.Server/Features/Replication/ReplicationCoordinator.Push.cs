using System.Text;
using TerraScale.Engine.Replication;

namespace TerraScale.Server.Features.Replication;

public sealed partial class ReplicationCoordinator
{
    private const int PeerOutboundCapacity = 2048;
    private const long MaxOutboundQueueBytes = 64L * 1024 * 1024;
    private const long MaxPeerQueueBytes = 32L * 1024 * 1024;
    private const int MaxPushRetries = 2;
    private const int EntryEstimateOverheadBytes = 256;

    private static readonly TimeSpan PushRetryInitialDelay = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan PushRetryMaxDelay = TimeSpan.FromMilliseconds(200);

    private readonly Lock _peerWorkersLock = new();
    private readonly Dictionary<string, PeerPushWorker> _peerWorkers = new(StringComparer.Ordinal);
    private long _outboundQueuedBytes;
    private long _peerWorkersVersion = -1;

    public bool HasPeersConfigured => _discovery.IsConfigured;

    private readonly record struct OutboundBatchItem(CommittedOpBatch Batch, long EstimatedBytes);

    public async Task PushLoopAsync(CancellationToken cancellationToken)
    {
        var reader = _outbound.Reader;
        var maxStoredBytes = ReplicationCompression.PushBatchStoredBytes(_engine.MaxDocumentBytes);
        while (await reader.WaitToReadAsync(cancellationToken))
        {
            var pending = new Dictionary<(string DatabaseKey, long RestoreEpoch), List<OpLogEntry>>();
            var order = new List<(string DatabaseKey, long RestoreEpoch)>();
            var drainedEntries = 0;
            long drainedBytes = 0;
            while (reader.TryRead(out var item))
            {
                ReleaseQueueBytes(ref _outboundQueuedBytes, item.EstimatedBytes);
                var batch = item.Batch;
                var key = (batch.DatabaseKey, batch.RestoreEpoch);
                if (!pending.TryGetValue(key, out var entries))
                {
                    entries = [];
                    pending[key] = entries;
                    order.Add(key);
                }

                entries.AddRange(batch.Entries);
                drainedEntries += batch.Entries.Count;
                drainedBytes += item.EstimatedBytes;
                if (drainedEntries >= MaxCoalescedEntries || drainedBytes >= maxStoredBytes)
                {
                    break;
                }
            }

            var stores = PlatformReplication.Stores;
            for (var s = 0; s < stores.Count; s++)
            {
                if (pending.Remove((stores[s], 0L), out var platformEntries) && platformEntries.Count > 0)
                {
                    await DispatchDatabaseEntriesAsync(stores[s], 0L, platformEntries, maxStoredBytes, cancellationToken);
                }
            }

            for (var i = 0; i < order.Count; i++)
            {
                var key = order[i];
                if (pending.Remove(key, out var entries) && entries.Count > 0)
                {
                    await DispatchDatabaseEntriesAsync(key.DatabaseKey, key.RestoreEpoch, entries, maxStoredBytes, cancellationToken);
                }
            }

            ReconcilePeerWorkersIfChanged();
        }

        await DrainPeerWorkersAsync(cancellationToken);
        _pushLoopDrained.TrySetResult();
    }

    private async ValueTask DispatchDatabaseEntriesAsync(
        string databaseKey,
        long restoreEpoch,
        List<OpLogEntry> entries,
        long maxStoredBytes,
        CancellationToken cancellationToken)
    {
        var index = 0;
        while (index < entries.Count)
        {
            var chunkEnd = index;
            long chunkBytes = 0;
            while (chunkEnd < entries.Count && chunkEnd - index < MaxCoalescedEntries)
            {
                var entryBytes = EstimateEntryStoredBytes(entries[chunkEnd]);
                if (chunkEnd > index && chunkBytes + entryBytes > maxStoredBytes)
                {
                    break;
                }

                chunkBytes += entryBytes;
                chunkEnd++;
            }

            var chunk = index == 0 && chunkEnd == entries.Count
                ? entries
                : entries.GetRange(index, chunkEnd - index);
            index = chunkEnd;

            if (await BuildPushRequestAsync(databaseKey, restoreEpoch, chunk, cancellationToken) is { } request)
            {
                await EnqueueToPeersAsync(request, chunkBytes, cancellationToken);
            }
            else
            {
                SignalPushCompleted(databaseKey);
            }
        }
    }

    private async ValueTask EnqueueToPeersAsync(ReplicationPushRequest request, long estimatedBytes, CancellationToken cancellationToken)
    {
        var allPeers = _discovery.GetPeers();
        ReconcilePeerWorkersIfChanged(allPeers);
        var peers = await FilterPeersForDatabaseAsync(request.DatabaseKey, allPeers, cancellationToken);
        if (peers.Count == 0)
        {
            SignalPushCompleted(request.DatabaseKey);
            return;
        }

        var queued = new QueuedPush(request, estimatedBytes);
        var enqueuedAny = false;
        for (var i = 0; i < peers.Count; i++)
        {
            var peer = peers[i];
            if (!_discovery.IsReachable(peer.Node))
            {
                continue;
            }

            var worker = GetOrCreatePeerWorker(peer, cancellationToken);
            if (worker is null)
            {
                continue;
            }

            if (worker.TryEnqueue(queued))
            {
                enqueuedAny = true;
            }
            else if (Volatile.Read(ref _draining) == 0)
            {
                var dropped = Interlocked.Increment(ref _droppedOutboundBatches);
                LogPeerOutboundDropped(_logger, peer.Node, request.Entries.Count, request.DatabaseKey, dropped);
            }
        }

        if (!enqueuedAny)
        {
            SignalPushCompleted(request.DatabaseKey);
        }
    }

    private PeerPushWorker? GetOrCreatePeerWorker(PeerDescriptor peer, CancellationToken loopToken)
    {
        lock (_peerWorkersLock)
        {
            if (Volatile.Read(ref _draining) != 0 && !_peerWorkers.ContainsKey(peer.Node))
            {
                return null;
            }

            if (_peerWorkers.TryGetValue(peer.Node, out var existing))
            {
                existing.UpdateDescriptor(peer);
                return existing;
            }

            var worker = new PeerPushWorker(this, peer, loopToken);
            _peerWorkers[peer.Node] = worker;
            return worker;
        }
    }

    private void ReconcilePeerWorkersIfChanged(IReadOnlyList<PeerDescriptor>? currentPeers = null)
    {
        var version = _discovery.Version;
        if (version == Interlocked.Read(ref _peerWorkersVersion))
        {
            return;
        }

        var peers = currentPeers ?? _discovery.GetPeers();
        var byNode = new Dictionary<string, PeerDescriptor>(peers.Count, StringComparer.Ordinal);
        for (var i = 0; i < peers.Count; i++)
        {
            byNode[peers[i].Node] = peers[i];
        }

        List<PeerPushWorker>? removed = null;
        lock (_peerWorkersLock)
        {
            List<string>? deadKeys = null;
            foreach (var (node, worker) in _peerWorkers)
            {
                if (byNode.TryGetValue(node, out var active))
                {
                    worker.UpdateDescriptor(active);
                }
                else
                {
                    deadKeys ??= [];
                    deadKeys.Add(node);
                    removed ??= [];
                    removed.Add(worker);
                }
            }

            if (deadKeys is not null)
            {
                for (var i = 0; i < deadKeys.Count; i++)
                {
                    _peerWorkers.Remove(deadKeys[i]);
                }
            }

            Interlocked.Exchange(ref _peerWorkersVersion, version);
        }

        if (removed is not null)
        {
            for (var i = 0; i < removed.Count; i++)
            {
                removed[i].Complete();
            }
        }
    }

    private void RemovePeerWorker(string peerNode, PeerPushWorker worker)
    {
        lock (_peerWorkersLock)
        {
            if (_peerWorkers.TryGetValue(peerNode, out var existing) && ReferenceEquals(existing, worker))
            {
                _peerWorkers.Remove(peerNode);
            }
        }
    }

    private async Task DrainPeerWorkersAsync(CancellationToken cancellationToken)
    {
        PeerPushWorker[] snapshot;
        lock (_peerWorkersLock)
        {
            snapshot = [.. _peerWorkers.Values];
            _peerWorkers.Clear();
        }

        if (snapshot.Length == 0)
        {
            return;
        }

        var tasks = new Task[snapshot.Length];
        for (var i = 0; i < snapshot.Length; i++)
        {
            snapshot[i].Complete();
            tasks[i] = snapshot[i].Completion;
        }

        await Task.WhenAll(tasks).WaitAsync(cancellationToken);
    }

    private static bool TryReserveQueueBytes(ref long counter, long bytes, long limit)
    {
        while (true)
        {
            var current = Volatile.Read(ref counter);
            if (current > 0 && current + bytes > limit)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref counter, current + bytes, current) == current)
            {
                return true;
            }
        }
    }

    private static void ReleaseQueueBytes(ref long counter, long bytes)
    {
        var remaining = Interlocked.Add(ref counter, -bytes);
        if (remaining < 0)
        {
            Interlocked.CompareExchange(ref counter, 0, remaining);
        }
    }

    private static long EstimateBatchBytes(CommittedOpBatch batch)
    {
        long total = 0;
        for (var i = 0; i < batch.Entries.Count; i++)
        {
            total += EstimateEntryStoredBytes(batch.Entries[i]);
        }

        return Math.Max(1L, total);
    }

    private static long EstimateEntryStoredBytes(OpLogEntry entry) =>
        Encoding.UTF8.GetByteCount(entry.Payload) + EntryEstimateOverheadBytes;

    private static bool IsRetryablePushStatus(int statusCode) =>
        statusCode is 0 or StatusCodes.Status429TooManyRequests or >= StatusCodes.Status500InternalServerError;

    [LoggerMessage(EventId = 7180, Level = LogLevel.Warning, Message = "Replication peer {PeerNode} outbound queue full; dropped push of {Count} op(s) for {DatabaseKey} (total dropped {Dropped}); anti-entropy will deliver them")]
    private static partial void LogPeerOutboundDropped(ILogger logger, string peerNode, int count, string databaseKey, long dropped);

    [LoggerMessage(EventId = 7181, Level = LogLevel.Error, Message = "Replication push worker for peer {PeerNode} crashed")]
    private static partial void LogPeerPushWorkerCrashed(ILogger logger, string peerNode, Exception exception);
}
