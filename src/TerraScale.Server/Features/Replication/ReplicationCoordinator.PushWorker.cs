using TerraScale.Engine.Replication;

namespace TerraScale.Server.Features.Replication;

public sealed partial class ReplicationCoordinator
{
    private sealed class QueuedPush(ReplicationPushRequest request, long estimatedBytes) : IReplicationQueueItem
    {
        private readonly Lock _encodeLock = new();
        private EncodedReplicationPayload? _encoded;
        private EncodedReplicationPayload? _delta;
        private WeakReference<SharedBatch>? _batch;

        private sealed record SharedBatch(bool Delta, ReplicationPushRequest[] Requests, EncodedReplicationPayload Payload)
        {
            public bool Matches(List<QueuedPush> items)
            {
                if (Requests.Length != items.Count) { return false; }
                for (var i = 0; i < Requests.Length; i++)
                {
                    if (!ReferenceEquals(Requests[i], items[i].Request)) { return false; }
                }

                return true;
            }
        }

        public EncodedReplicationPayload GetOrEncodeBatch(bool delta, string sourceNode, List<QueuedPush> items)
        {
            lock (_encodeLock)
            {
                if (_batch is not null && _batch.TryGetTarget(out var cached) && cached.Delta == delta && cached.Matches(items))
                {
                    return cached.Payload;
                }

                var requests = new ReplicationPushRequest[items.Count];
                var batch = new ReplicationPushBatchItem[items.Count];
                for (var i = 0; i < items.Count; i++)
                {
                    var item = items[i].Request;
                    requests[i] = item;
                    batch[i] = new ReplicationPushBatchItem(item.DatabaseKey, item.Entries)
                    {
                        RestoreEpoch = item.RestoreEpoch,
                        Skipped = item.Skipped,
                    };
                }

                var payload = ReplicationCompression.EncodeJson(new ReplicationPushBatchRequest(sourceNode, batch), delta: delta);
                _batch = new WeakReference<SharedBatch>(new SharedBatch(delta, requests, payload));
                return payload;
            }
        }

        public ReplicationPushRequest Request { get; } = request;

        public long EstimatedBytes { get; } = estimatedBytes;

        public EncodedReplicationPayload GetOrEncodeSingle(bool delta)
        {
            if (delta && Request.Entries.Count > 1 && EstimatedBytes >= ReplicationDelta.MinimumFrameBytes)
            {
                lock (_encodeLock)
                {
                    return _delta ??= ReplicationCompression.EncodeJson(Request, delta: true);
                }
            }

            if (Volatile.Read(ref _encoded) is { } cached)
            {
                return cached;
            }

            lock (_encodeLock)
            {
                if (_encoded is { } existing) { return existing; }
                var payload = ReplicationCompression.EncodeJson(Request);
                Volatile.Write(ref _encoded, payload);
                return payload;
            }
        }
    }

    private sealed partial class PeerPushWorker
    {
        private static readonly TimeSpan PushBurstActivityWindow = TimeSpan.FromMilliseconds(200);
        private static readonly TimeSpan PushCoalesceDelay = TimeSpan.FromMilliseconds(2);
        private const int PushCoalesceTargetEntries = 128;
        private const int PushBurstStreakThreshold = 3;
        private const int MaxInFlightPushes = 4;

        private readonly ReplicationCoordinator _owner;
        private readonly ReplicationQueue<QueuedPush> _pushes = new(PeerOutboundCapacity, MaxPeerQueueBytes);
        private readonly Lock _inFlightLock = new();
        private readonly HashSet<string> _inFlightDatabases = new(StringComparer.Ordinal);
        private readonly LinkedList<QueuedPush> _deferred = new();
        private TaskCompletionSource _inFlightChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Task<bool>? _waitWorkTask;
        private bool _queueClosed;
        private int _inFlightCount;
        private int _deferredCount;
        private long _deferredBytes;
        private PeerDescriptor _peer;
        private long _lastSendTimestamp;
        private int _recentPushStreak;

        public PeerPushWorker(ReplicationCoordinator owner, PeerDescriptor peer, CancellationToken cancellationToken)
        {
            _owner = owner;
            _peer = peer;
            Completion = RunGuardedAsync(cancellationToken);
        }

        public Task Completion { get; }

        public void UpdateDescriptor(PeerDescriptor peer) => Volatile.Write(ref _peer, peer);

        public bool TryEnqueue(QueuedPush item) => _pushes.TryEnqueue(item);

        public void Complete() => _pushes.Complete();

        private async Task RunGuardedAsync(CancellationToken cancellationToken)
        {
            try
            {
                await RunAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                DiscardAllQueued();
            }
            catch (Exception ex)
            {
                var node = Volatile.Read(ref _peer).Node;
                LogPeerPushWorkerCrashed(_owner._logger, node, ex);
                _owner.OwePeerAndWake(node);
                _owner.RemovePeerWorker(node, this);
                Complete();
                DiscardAllQueued();
            }
        }

        private async Task RunAsync(CancellationToken cancellationToken)
        {
            var maxStoredBytes = ReplicationCompression.PushBatchStoredBytes(_owner._engine.MaxDocumentBytes);
            using var inFlightSlots = new SemaphoreSlim(MaxInFlightPushes, MaxInFlightPushes);
            try
            {
                while (true)
                {
                    var peer = Volatile.Read(ref _peer);
                    if (Volatile.Read(ref _owner._draining) == 0 && !_owner._discovery.IsReachable(peer.Node))
                    {
                        DiscardAllQueued();
                    }

                    if (!HasReadyDeferred() && !HasImmediateQueueWork())
                    {
                        if (_queueClosed && _deferred.Count == 0)
                        {
                            break;
                        }

                        if (!await WaitForProgressAsync(cancellationToken))
                        {
                            if (_queueClosed && _deferred.Count == 0)
                            {
                                break;
                            }

                            continue;
                        }
                    }

                    await inFlightSlots.WaitAsync(cancellationToken);

                    peer = Volatile.Read(ref _peer);
                    if (Volatile.Read(ref _owner._draining) == 0 && !_owner._discovery.IsReachable(peer.Node))
                    {
                        inFlightSlots.Release();
                        DiscardAllQueued();
                        continue;
                    }

                    var coalesceBurst = BeginBatchAndCheckBurst();
                    List<QueuedPush> drained;
                    try
                    {
                        drained = await DrainBatchAsync(peer.Node, maxStoredBytes, coalesceBurst, cancellationToken);
                    }
                    catch
                    {
                        inFlightSlots.Release();
                        throw;
                    }

                    if (drained.Count == 0)
                    {
                        inFlightSlots.Release();
                        if (_queueClosed && _deferred.Count == 0)
                        {
                            break;
                        }

                        if (_deferred.Count > 0)
                        {
                            await WaitForProgressAsync(cancellationToken);
                        }

                        continue;
                    }

                    StartInFlightSend(peer, drained, inFlightSlots, cancellationToken);
                }
            }
            finally
            {
                await WaitAllInFlightAsync();
            }
        }

        private void StartInFlightSend(PeerDescriptor peer, List<QueuedPush> drained, SemaphoreSlim inFlightSlots, CancellationToken cancellationToken)
        {
            lock (_inFlightLock)
            {
                for (var i = 0; i < drained.Count; i++)
                {
                    _inFlightDatabases.Add(drained[i].Request.DatabaseKey);
                }

                _inFlightCount++;
            }

            _ = RunInFlightSendAsync(peer, drained, inFlightSlots, cancellationToken);
        }

        private async Task RunInFlightSendAsync(PeerDescriptor peer, List<QueuedPush> drained, SemaphoreSlim inFlightSlots, CancellationToken cancellationToken)
        {
            try
            {
                await SendDrainedAsync(peer, drained, cancellationToken);
                Interlocked.Exchange(ref _lastSendTimestamp, _owner._timeProvider.GetTimestamp());
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                LogPeerPushWorkerCrashed(_owner._logger, peer.Node, ex);
                _owner.OwePeerAndWake(peer.Node);
            }
            finally
            {
                SignalDatabases(drained);
                inFlightSlots.Release();
                TaskCompletionSource changed;
                lock (_inFlightLock)
                {
                    for (var i = 0; i < drained.Count; i++)
                    {
                        _inFlightDatabases.Remove(drained[i].Request.DatabaseKey);
                    }

                    _inFlightCount--;
                    changed = _inFlightChanged;
                    _inFlightChanged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                }

                changed.TrySetResult();
            }
        }

        private async Task WaitAllInFlightAsync()
        {
            while (true)
            {
                Task wait;
                lock (_inFlightLock)
                {
                    if (_inFlightCount == 0)
                    {
                        return;
                    }

                    wait = _inFlightChanged.Task;
                }

                await wait;
            }
        }

        private bool IsDatabaseInFlight(string databaseKey)
        {
            lock (_inFlightLock)
            {
                return _inFlightDatabases.Contains(databaseKey);
            }
        }

        private bool HasReadyDeferred()
        {
            if (_deferred.Count == 0)
            {
                return false;
            }

            lock (_inFlightLock)
            {
                for (var node = _deferred.First; node is not null; node = node.Next)
                {
                    if (!_inFlightDatabases.Contains(node.Value.Request.DatabaseKey))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private bool HasImmediateQueueWork() =>
            !_queueClosed && _waitWorkTask is { IsCompleted: true };

        private async ValueTask<bool> WaitForProgressAsync(CancellationToken cancellationToken)
        {
            Task inFlightChanged;
            int inFlightCount;
            lock (_inFlightLock)
            {
                inFlightChanged = _inFlightChanged.Task;
                inFlightCount = _inFlightCount;
            }

            if (HasReadyDeferred())
            {
                return true;
            }

            if (_queueClosed)
            {
                if (inFlightCount == 0)
                {
                    return false;
                }

                await inFlightChanged.WaitAsync(cancellationToken);
                return true;
            }

            _waitWorkTask ??= _pushes.WaitForWorkAsync(cancellationToken).AsTask();
            if (_waitWorkTask.IsCompleted)
            {
                return await ConsumeWaitWorkAsync();
            }

            if (inFlightCount == 0 || _deferred.Count == 0)
            {
                return await ConsumeWaitWorkAsync();
            }

            var completed = await Task.WhenAny(_waitWorkTask, inFlightChanged);
            if (ReferenceEquals(completed, _waitWorkTask))
            {
                return await ConsumeWaitWorkAsync();
            }

            cancellationToken.ThrowIfCancellationRequested();
            return true;
        }

        private async ValueTask<bool> WaitForMoreQueueWorkAsync(TimeSpan delay, CancellationToken cancellationToken)
        {
            if (_queueClosed)
            {
                return false;
            }

            _waitWorkTask ??= _pushes.WaitForWorkAsync(cancellationToken).AsTask();
            if (_waitWorkTask.IsCompleted)
            {
                return await ConsumeWaitWorkAsync();
            }

            using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var delayTask = Task.Delay(delay, _owner._timeProvider, delayCts.Token);
            var completed = await Task.WhenAny(_waitWorkTask, delayTask);
            await delayCts.CancelAsync();
            if (ReferenceEquals(completed, _waitWorkTask))
            {
                return await ConsumeWaitWorkAsync();
            }

            cancellationToken.ThrowIfCancellationRequested();
            return false;
        }

        private async ValueTask<bool> ConsumeWaitWorkAsync()
        {
            var task = _waitWorkTask!;
            _waitWorkTask = null;
            var more = await task;
            if (!more)
            {
                _queueClosed = true;
            }

            return more;
        }

        private bool BeginBatchAndCheckBurst()
        {
            var last = Interlocked.Read(ref _lastSendTimestamp);
            if (last == 0)
            {
                _recentPushStreak = 1;
                return false;
            }

            if (_owner._timeProvider.GetElapsedTime(last) <= PushBurstActivityWindow)
            {
                if (_recentPushStreak < PushBurstStreakThreshold)
                {
                    _recentPushStreak++;
                }

                return Volatile.Read(ref _owner._draining) == 0 && _recentPushStreak >= PushBurstStreakThreshold;
            }

            _recentPushStreak = 1;
            return false;
        }

        private async ValueTask<List<QueuedPush>> DrainBatchAsync(
            string peerNode,
            long maxStoredBytes,
            bool coalesceBurst,
            CancellationToken cancellationToken)
        {
            var pending = new List<PendingDrainBatch>();
            var indexByDb = new Dictionary<string, int>(StringComparer.Ordinal);
            var blockedDatabases = new HashSet<string>(StringComparer.Ordinal);
            var totalEntries = 0;
            long totalBytes = 0;
            var hasPlatform = false;
            var batchFull = false;

            DrainAvailable(maxStoredBytes, pending, indexByDb, blockedDatabases, ref totalEntries, ref totalBytes, ref hasPlatform, ref batchFull);

            if (coalesceBurst
                && pending.Count > 0
                && !batchFull
                && ShouldContinueCoalescing(peerNode, pending.Count, totalEntries, totalBytes, maxStoredBytes, hasPlatform))
            {
                var started = _owner._timeProvider.GetTimestamp();
                while (!batchFull
                    && ShouldContinueCoalescing(peerNode, pending.Count, totalEntries, totalBytes, maxStoredBytes, hasPlatform))
                {
                    var remaining = PushCoalesceDelay - _owner._timeProvider.GetElapsedTime(started);
                    if (remaining <= TimeSpan.Zero)
                    {
                        break;
                    }

                    if (!await WaitForMoreQueueWorkAsync(remaining, cancellationToken))
                    {
                        break;
                    }

                    DrainAvailable(maxStoredBytes, pending, indexByDb, blockedDatabases, ref totalEntries, ref totalBytes, ref hasPlatform, ref batchFull);
                }
            }

            var items = new List<QueuedPush>(pending.Count);
            for (var i = 0; i < pending.Count; i++)
            {
                items.Add(pending[i].Build());
            }

            PrioritizePlatformFirst(items);
            return items;
        }

        private bool ShouldContinueCoalescing(
            string peerNode,
            int batchCount,
            int totalEntries,
            long totalBytes,
            long maxStoredBytes,
            bool hasPlatform) =>
            !hasPlatform
            && Volatile.Read(ref _owner._draining) == 0
            && _owner._discovery.IsReachable(peerNode)
            && batchCount < ReplicationCompression.MaxPushBatchItems
            && totalEntries < PushCoalesceTargetEntries
            && totalBytes < maxStoredBytes / 2;

        private void DrainAvailable(
            long maxStoredBytes,
            List<PendingDrainBatch> pending,
            Dictionary<string, int> indexByDb,
            HashSet<string> blockedDatabases,
            ref int totalEntries,
            ref long totalBytes,
            ref bool hasPlatform,
            ref bool batchFull)
        {
            var node = _deferred.First;
            while (node is not null && !batchFull)
            {
                var nextNode = node.Next;
                var item = node.Value;
                var dbKey = item.Request.DatabaseKey;
                if (blockedDatabases.Contains(dbKey) || IsDatabaseInFlight(dbKey))
                {
                    blockedDatabases.Add(dbKey);
                    node = nextNode;
                    continue;
                }

                if (TryAddToBatch(item, maxStoredBytes, pending, indexByDb, ref totalEntries, ref totalBytes, ref hasPlatform, out var hitBatchLimit))
                {
                    _deferred.Remove(node);
                    _deferredCount--;
                    _deferredBytes = Math.Max(0L, _deferredBytes - item.EstimatedBytes);
                }
                else if (hitBatchLimit)
                {
                    batchFull = true;
                }
                else
                {
                    blockedDatabases.Add(dbKey);
                }

                node = nextNode;
            }

            if (batchFull)
            {
                return;
            }

            if (_waitWorkTask is { IsCompletedSuccessfully: true } done)
            {
                _waitWorkTask = null;
                if (!done.Result)
                {
                    _queueClosed = true;
                }
            }

            if (_queueClosed || _waitWorkTask is not null)
            {
                return;
            }

            while (!batchFull && _pushes.TryDequeue(out var next))
            {
                var dbKey = next.Request.DatabaseKey;
                if (blockedDatabases.Contains(dbKey) || IsDatabaseInFlight(dbKey))
                {
                    blockedDatabases.Add(dbKey);
                    EnqueueDeferred(next);
                    if (_deferredCount >= PeerOutboundCapacity || _deferredBytes >= MaxPeerQueueBytes)
                    {
                        break;
                    }

                    continue;
                }

                if (!TryAddToBatch(next, maxStoredBytes, pending, indexByDb, ref totalEntries, ref totalBytes, ref hasPlatform, out var hitBatchLimit))
                {
                    EnqueueDeferred(next);
                    if (hitBatchLimit)
                    {
                        batchFull = true;
                    }
                    else
                    {
                        blockedDatabases.Add(dbKey);
                        if (_deferredCount >= PeerOutboundCapacity || _deferredBytes >= MaxPeerQueueBytes)
                        {
                            break;
                        }
                    }
                }
            }
        }

        private static bool TryAddToBatch(
            QueuedPush next,
            long maxStoredBytes,
            List<PendingDrainBatch> pending,
            Dictionary<string, int> indexByDb,
            ref int totalEntries,
            ref long totalBytes,
            ref bool hasPlatform,
            out bool hitBatchLimit)
        {
            hitBatchLimit = false;
            var dbKey = next.Request.DatabaseKey;
            var nextEntries = next.Request.Entries.Count;
            if (indexByDb.TryGetValue(dbKey, out var existingIndex))
            {
                var existing = pending[existingIndex];
                if (existing.CanAppend(next, totalEntries, totalBytes, maxStoredBytes))
                {
                    existing.Append(next);
                    totalEntries += nextEntries;
                    totalBytes += next.EstimatedBytes;
                    return true;
                }

                return false;
            }

            if (pending.Count > 0
                && (pending.Count >= ReplicationCompression.MaxPushBatchItems
                    || totalEntries + nextEntries > MaxCoalescedEntries
                    || totalBytes + next.EstimatedBytes > maxStoredBytes))
            {
                hitBatchLimit = true;
                return false;
            }

            if (PlatformReplication.IsStore(dbKey))
            {
                hasPlatform = true;
            }

            indexByDb[dbKey] = pending.Count;
            pending.Add(new PendingDrainBatch(next));
            totalEntries += nextEntries;
            totalBytes += next.EstimatedBytes;
            return true;
        }

        private void EnqueueDeferred(QueuedPush item)
        {
            _deferred.AddLast(item);
            _deferredCount++;
            _deferredBytes += item.EstimatedBytes;
        }
    }
}
