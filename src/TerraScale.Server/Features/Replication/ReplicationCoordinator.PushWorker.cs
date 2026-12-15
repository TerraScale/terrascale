using System.Threading.Channels;
using TerraScale.Engine.Replication;

namespace TerraScale.Server.Features.Replication;

public sealed partial class ReplicationCoordinator
{
    private sealed class QueuedPush(ReplicationPushRequest request, long estimatedBytes)
    {
        private readonly Lock _encodeLock = new();
        private EncodedReplicationPayload? _encoded;

        public ReplicationPushRequest Request { get; } = request;

        public long EstimatedBytes { get; } = estimatedBytes;

        public EncodedReplicationPayload GetOrEncodeSingle()
        {
            if (_encoded is { } cached)
            {
                return cached;
            }

            lock (_encodeLock)
            {
                _encoded ??= ReplicationCompression.EncodeJson(Request);
                return _encoded.Value;
            }
        }
    }

    private sealed class PeerPushWorker
    {
        private static readonly TimeSpan PushBurstActivityWindow = TimeSpan.FromMilliseconds(200);
        private static readonly TimeSpan PushCoalesceDelay = TimeSpan.FromMilliseconds(25);
        private const int PushCoalesceTargetEntries = 128;
        private const int PushBurstStreakThreshold = 3;

        private readonly ReplicationCoordinator _owner;
        private readonly Channel<QueuedPush> _channel = Channel.CreateBounded<QueuedPush>(
            new BoundedChannelOptions(PeerOutboundCapacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true,
                SingleWriter = false,
            });
        private PeerDescriptor _peer;
        private long _queuedBytes;
        private QueuedPush? _carryOver;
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

        public bool TryEnqueue(QueuedPush item)
        {
            if (!TryReserveQueueBytes(ref _queuedBytes, item.EstimatedBytes, MaxPeerQueueBytes))
            {
                return false;
            }

            if (_channel.Writer.TryWrite(item))
            {
                return true;
            }

            ReleaseQueueBytes(ref _queuedBytes, item.EstimatedBytes);
            return false;
        }

        public void Complete() => _channel.Writer.TryComplete();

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
                LogPeerPushWorkerCrashed(_owner._logger, Volatile.Read(ref _peer).Node, ex);
                _owner.RemovePeerWorker(Volatile.Read(ref _peer).Node, this);
                Complete();
                DiscardAllQueued();
            }
        }

        private async Task RunAsync(CancellationToken cancellationToken)
        {
            var reader = _channel.Reader;
            var maxStoredBytes = ReplicationCompression.PushBatchStoredBytes(_owner._engine.MaxDocumentBytes);
            while (_carryOver is not null || await reader.WaitToReadAsync(cancellationToken))
            {
                var peer = Volatile.Read(ref _peer);
                if (Volatile.Read(ref _owner._draining) == 0 && !_owner._discovery.IsReachable(peer.Node))
                {
                    DiscardAllQueued();
                    continue;
                }

                var coalesceBurst = BeginBatchAndCheckBurst();
                var drained = await DrainBatchAsync(reader, peer.Node, maxStoredBytes, coalesceBurst, cancellationToken);
                if (drained.Count == 0)
                {
                    continue;
                }

                try
                {
                    await SendDrainedAsync(peer, drained, cancellationToken);
                    _lastSendTimestamp = _owner._timeProvider.GetTimestamp();
                }
                finally
                {
                    SignalDatabases(drained);
                }
            }
        }

        private sealed class PendingDrainBatch(QueuedPush first)
        {
            private readonly QueuedPush _first = first;
            private List<OpLogEntry>? _entries;
            private List<OpLogSkip>? _skips;
            private HashSet<long>? _seenSkipSeqs;
            private long _estimatedBytes = first.EstimatedBytes;
            private long _lastSeq = first.Request.Entries.Count > 0 ? first.Request.Entries[^1].Seq : 0L;
            private int _entryCount = first.Request.Entries.Count;
            private int _skipCount = first.Request.Skipped?.Count ?? 0;

            public bool CanAppend(QueuedPush next, int totalEntries, long totalBytes, long maxStoredBytes)
            {
                var nextEntries = next.Request.Entries;
                if (_entryCount == 0 || nextEntries.Count == 0)
                {
                    return false;
                }

                if (nextEntries[0].Seq <= _lastSeq)
                {
                    return false;
                }

                if (_entryCount + nextEntries.Count > MaxCoalescedEntries
                    || totalEntries + nextEntries.Count > MaxCoalescedEntries
                    || totalBytes + next.EstimatedBytes > maxStoredBytes)
                {
                    return false;
                }

                var nextSkipCount = next.Request.Skipped?.Count ?? 0;
                return _skipCount + nextSkipCount <= MaxPushSkips;
            }

            public void Append(QueuedPush next)
            {
                if (_entries is null)
                {
                    _entries = new List<OpLogEntry>(_entryCount + next.Request.Entries.Count);
                    _entries.AddRange(_first.Request.Entries);
                    if (_first.Request.Skipped is { Count: > 0 } initialSkips)
                    {
                        _skips = new List<OpLogSkip>(initialSkips.Count + (next.Request.Skipped?.Count ?? 0));
                        _seenSkipSeqs = new HashSet<long>(initialSkips.Count);
                        for (var i = 0; i < initialSkips.Count; i++)
                        {
                            if (_seenSkipSeqs.Add(initialSkips[i].Seq))
                            {
                                _skips.Add(initialSkips[i]);
                            }
                        }
                    }
                }

                _entries.AddRange(next.Request.Entries);
                _entryCount += next.Request.Entries.Count;
                _lastSeq = next.Request.Entries[^1].Seq;
                _estimatedBytes += next.EstimatedBytes;

                if (next.Request.Skipped is { Count: > 0 } nextSkips)
                {
                    if (_skips is null)
                    {
                        _skips = new List<OpLogSkip>(nextSkips.Count);
                        _seenSkipSeqs = new HashSet<long>(nextSkips.Count);
                    }

                    for (var i = 0; i < nextSkips.Count; i++)
                    {
                        if (_seenSkipSeqs!.Add(nextSkips[i].Seq))
                        {
                            _skips.Add(nextSkips[i]);
                        }
                    }

                    _skipCount = _skips.Count;
                }
            }

            public QueuedPush Build()
            {
                if (_entries is null)
                {
                    return _first;
                }

                var req = _first.Request;
                var merged = new ReplicationPushRequest(req.SourceNode, req.DatabaseKey, _entries)
                {
                    RestoreEpoch = req.RestoreEpoch,
                    Skipped = _skips,
                };
                return new QueuedPush(merged, _estimatedBytes);
            }
        }

        private bool BeginBatchAndCheckBurst()
        {
            if (_lastSendTimestamp == 0)
            {
                _recentPushStreak = 1;
                return false;
            }

            if (_owner._timeProvider.GetElapsedTime(_lastSendTimestamp) <= PushBurstActivityWindow)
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
            ChannelReader<QueuedPush> reader,
            string peerNode,
            long maxStoredBytes,
            bool coalesceBurst,
            CancellationToken cancellationToken)
        {
            var pending = new List<PendingDrainBatch>();
            var indexByKey = new Dictionary<(string DatabaseKey, long RestoreEpoch), int>();
            var totalEntries = 0;
            long totalBytes = 0;
            var hasPlatform = false;

            DrainAvailable(reader, maxStoredBytes, pending, indexByKey, ref totalEntries, ref totalBytes, ref hasPlatform);

            if (coalesceBurst
                && pending.Count > 0
                && ShouldContinueCoalescing(peerNode, pending.Count, totalEntries, totalBytes, maxStoredBytes, hasPlatform))
            {
                using var window = new CancellationTokenSource(PushCoalesceDelay, _owner._timeProvider);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, window.Token);
                var coalesceToken = linked.Token;
                try
                {
                    while (ShouldContinueCoalescing(peerNode, pending.Count, totalEntries, totalBytes, maxStoredBytes, hasPlatform)
                        && await reader.WaitToReadAsync(coalesceToken))
                    {
                        DrainAvailable(reader, maxStoredBytes, pending, indexByKey, ref totalEntries, ref totalBytes, ref hasPlatform);
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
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
            && _carryOver is null
            && Volatile.Read(ref _owner._draining) == 0
            && _owner._discovery.IsReachable(peerNode)
            && batchCount < ReplicationCompression.MaxPushBatchItems
            && totalEntries < PushCoalesceTargetEntries
            && totalBytes < maxStoredBytes / 2;

        private void DrainAvailable(
            ChannelReader<QueuedPush> reader,
            long maxStoredBytes,
            List<PendingDrainBatch> pending,
            Dictionary<(string DatabaseKey, long RestoreEpoch), int> indexByKey,
            ref int totalEntries,
            ref long totalBytes,
            ref bool hasPlatform)
        {
            while (TryTakeNext(reader, out var next))
            {
                var nextEntries = next.Request.Entries.Count;
                var key = (next.Request.DatabaseKey, next.Request.RestoreEpoch);
                if (indexByKey.TryGetValue(key, out var existingIndex))
                {
                    var existing = pending[existingIndex];
                    if (existing.CanAppend(next, totalEntries, totalBytes, maxStoredBytes))
                    {
                        existing.Append(next);
                        totalEntries += nextEntries;
                        totalBytes += next.EstimatedBytes;
                        continue;
                    }

                    _carryOver = next;
                    break;
                }

                if (pending.Count > 0
                    && (pending.Count >= ReplicationCompression.MaxPushBatchItems
                        || totalEntries + nextEntries > MaxCoalescedEntries
                        || totalBytes + next.EstimatedBytes > maxStoredBytes))
                {
                    _carryOver = next;
                    break;
                }

                if (PlatformReplication.IsStore(next.Request.DatabaseKey))
                {
                    hasPlatform = true;
                }

                indexByKey[key] = pending.Count;
                pending.Add(new PendingDrainBatch(next));
                totalEntries += nextEntries;
                totalBytes += next.EstimatedBytes;
            }
        }

        private bool TryTakeNext(ChannelReader<QueuedPush> reader, out QueuedPush item)
        {
            if (_carryOver is { } carried)
            {
                _carryOver = null;
                item = carried;
                return true;
            }

            if (reader.TryRead(out var read))
            {
                ReleaseQueueBytes(ref _queuedBytes, read.EstimatedBytes);
                item = read;
                return true;
            }

            item = null!;
            return false;
        }

        private static void PrioritizePlatformFirst(List<QueuedPush> items)
        {
            var insertAt = 0;
            for (var i = 0; i < items.Count; i++)
            {
                if (!PlatformReplication.IsStore(items[i].Request.DatabaseKey))
                {
                    continue;
                }

                if (i != insertAt)
                {
                    var sys = items[i];
                    items.RemoveAt(i);
                    items.Insert(insertAt, sys);
                }

                insertAt++;
            }
        }

        private async ValueTask SendDrainedAsync(PeerDescriptor peer, List<QueuedPush> items, CancellationToken cancellationToken)
        {
            if (items.Count == 1)
            {
                await SendSingleWithRetryAsync(peer, items[0], cancellationToken);
                return;
            }

            if (!_owner._client.SupportsBatchPush(peer.Node))
            {
                await SendSequentialFallbackAsync(peer, items, cancellationToken);
                return;
            }

            var remaining = items;
            var delay = PushRetryInitialDelay;
            for (var attempt = 0; attempt <= MaxPushRetries; attempt++)
            {
                if (remaining.Count == 1)
                {
                    await SendSingleWithRetryAsync(peer, remaining[0], cancellationToken);
                    return;
                }

                var batchItems = new List<ReplicationPushBatchItem>(remaining.Count);
                for (var i = 0; i < remaining.Count; i++)
                {
                    var req = remaining[i].Request;
                    batchItems.Add(new ReplicationPushBatchItem(req.DatabaseKey, req.Entries)
                    {
                        RestoreEpoch = req.RestoreEpoch,
                        Skipped = req.Skipped,
                    });
                }

                var batchRequest = new ReplicationPushBatchRequest(_owner._config.NodeId, batchItems);
                var outcome = await _owner._client.PushBatchAsync(peer, batchRequest, cancellationToken);
                switch (outcome)
                {
                    case ReplicationPushBatchResponse response:
                        remaining = CollectRetryableItems(peer, remaining, response);
                        if (remaining.Count == 0)
                        {
                            return;
                        }

                        break;
                    case PeerRouteMissing:
                        await SendSequentialFallbackAsync(peer, remaining, cancellationToken);
                        return;
                    case PeerUnreachable unreachable:
                        _owner.RecordUnreachable(unreachable);
                        break;
                    case PeerRejected { StatusCode: StatusCodes.Status409Conflict }:
                        return;
                    case PeerRejected rejected:
                        _owner.RecordRejected(peer, rejected);
                        if (!IsRetryablePushStatus(rejected.StatusCode))
                        {
                            return;
                        }

                        break;
                }

                if (!await WaitRetryDelayAsync(peer, attempt, delay, cancellationToken))
                {
                    return;
                }

                delay = NextRetryDelay(delay);
            }
        }

        private List<QueuedPush> CollectRetryableItems(
            PeerDescriptor peer,
            List<QueuedPush> sent,
            ReplicationPushBatchResponse response)
        {
            var retry = new List<QueuedPush>();
            var started = _owner._timeProvider.GetTimestamp();
            for (var i = 0; i < sent.Count; i++)
            {
                if (i >= response.Results.Count)
                {
                    retry.Add(sent[i]);
                    continue;
                }

                var result = response.Results[i];
                if (result.StatusCode is >= 200 and < 300 or StatusCodes.Status409Conflict)
                {
                    continue;
                }

                var rejected = new PeerRejected(peer.Node, result.StatusCode, result.ErrorMessage ?? result.ErrorCode ?? "Push item rejected.", started);
                _owner.RecordRejected(peer, rejected);
                if (IsRetryablePushStatus(result.StatusCode))
                {
                    retry.Add(sent[i]);
                }
            }

            return retry;
        }

        private async ValueTask SendSequentialFallbackAsync(PeerDescriptor peer, List<QueuedPush> items, CancellationToken cancellationToken)
        {
            for (var i = 0; i < items.Count; i++)
            {
                var delivered = await SendSingleWithRetryAsync(peer, items[i], cancellationToken);
                if (!delivered && !_owner._discovery.IsReachable(peer.Node))
                {
                    return;
                }
            }
        }

        private async ValueTask<bool> SendSingleWithRetryAsync(PeerDescriptor peer, QueuedPush item, CancellationToken cancellationToken)
        {
            var encoded = item.GetOrEncodeSingle();
            var delay = PushRetryInitialDelay;
            for (var attempt = 0; attempt <= MaxPushRetries; attempt++)
            {
                var outcome = await _owner._client.PushOpsEncodedAsync(peer, encoded, cancellationToken);
                switch (outcome)
                {
                    case ReplicationPushResponse:
                        return true;
                    case PeerUnreachable unreachable:
                        _owner.RecordUnreachable(unreachable);
                        break;
                    case PeerRejected { StatusCode: StatusCodes.Status409Conflict }:
                        return true;
                    case PeerRejected rejected:
                        _owner.RecordRejected(peer, rejected);
                        if (!IsRetryablePushStatus(rejected.StatusCode))
                        {
                            return false;
                        }

                        break;
                }

                if (!await WaitRetryDelayAsync(peer, attempt, delay, cancellationToken))
                {
                    return false;
                }

                delay = NextRetryDelay(delay);
            }

            return false;
        }

        private async ValueTask<bool> WaitRetryDelayAsync(PeerDescriptor peer, int attempt, TimeSpan delay, CancellationToken cancellationToken)
        {
            if (attempt >= MaxPushRetries
                || Volatile.Read(ref _owner._draining) != 0
                || !_owner._discovery.IsReachable(peer.Node)
                || cancellationToken.IsCancellationRequested)
            {
                return false;
            }

            await Task.Delay(delay, _owner._timeProvider, cancellationToken);
            return Volatile.Read(ref _owner._draining) == 0 && _owner._discovery.IsReachable(peer.Node);
        }

        private static TimeSpan NextRetryDelay(TimeSpan current)
        {
            var doubled = TimeSpan.FromTicks(current.Ticks * 2);
            return doubled < PushRetryMaxDelay ? doubled : PushRetryMaxDelay;
        }

        private void SignalDatabases(List<QueuedPush> items)
        {
            if (items.Count == 1)
            {
                _owner.SignalPushCompleted(items[0].Request.DatabaseKey);
                return;
            }

            var signaled = new HashSet<string>(items.Count, StringComparer.Ordinal);
            for (var i = 0; i < items.Count; i++)
            {
                if (signaled.Add(items[i].Request.DatabaseKey))
                {
                    _owner.SignalPushCompleted(items[i].Request.DatabaseKey);
                }
            }
        }

        private void DiscardAllQueued()
        {
            _recentPushStreak = 0;
            _lastSendTimestamp = 0;
            var droppedCount = 0;
            HashSet<string>? keys = null;
            if (_carryOver is { } carried)
            {
                _carryOver = null;
                droppedCount++;
                keys ??= new HashSet<string>(StringComparer.Ordinal);
                keys.Add(carried.Request.DatabaseKey);
            }

            while (_channel.Reader.TryRead(out var stale))
            {
                ReleaseQueueBytes(ref _queuedBytes, stale.EstimatedBytes);
                droppedCount++;
                keys ??= new HashSet<string>(StringComparer.Ordinal);
                keys.Add(stale.Request.DatabaseKey);
            }

            if (droppedCount > 0 && Volatile.Read(ref _owner._draining) == 0)
            {
                Interlocked.Add(ref _owner._droppedOutboundBatches, droppedCount);
            }

            if (keys is not null)
            {
                foreach (var key in keys)
                {
                    _owner.SignalPushCompleted(key);
                }
            }
        }
    }
}
