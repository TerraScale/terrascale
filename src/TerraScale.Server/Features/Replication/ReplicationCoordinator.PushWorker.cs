using System.Threading.Channels;
using TerraScale.Engine.Replication;
using TerraScale.Server.Infrastructure;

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

                var drained = DrainBatch(reader, maxStoredBytes);
                if (drained.Count == 0)
                {
                    continue;
                }

                try
                {
                    await SendDrainedAsync(peer, drained, cancellationToken);
                }
                finally
                {
                    SignalDatabases(drained);
                }
            }
        }

        private List<QueuedPush> DrainBatch(ChannelReader<QueuedPush> reader, long maxStoredBytes)
        {
            var items = new List<QueuedPush>();
            var indexByKey = new Dictionary<(string DatabaseKey, long RestoreEpoch), int>();
            var totalEntries = 0;
            long totalBytes = 0;

            while (TryTakeNext(reader, out var next))
            {
                var nextEntries = next.Request.Entries.Count;
                var key = (next.Request.DatabaseKey, next.Request.RestoreEpoch);
                if (indexByKey.TryGetValue(key, out var existingIndex))
                {
                    var existing = items[existingIndex];
                    if (CanMerge(existing, next, totalEntries, totalBytes, maxStoredBytes))
                    {
                        items[existingIndex] = Merge(existing, next);
                        totalEntries += nextEntries;
                        totalBytes += next.EstimatedBytes;
                        continue;
                    }

                    _carryOver = next;
                    break;
                }

                if (items.Count > 0
                    && (items.Count >= ReplicationCompression.MaxPushBatchItems
                        || totalEntries + nextEntries > MaxCoalescedEntries
                        || totalBytes + next.EstimatedBytes > maxStoredBytes))
                {
                    _carryOver = next;
                    break;
                }

                indexByKey[key] = items.Count;
                items.Add(next);
                totalEntries += nextEntries;
                totalBytes += next.EstimatedBytes;
            }

            PrioritizeSystemFirst(items);
            return items;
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

        private static bool CanMerge(QueuedPush existing, QueuedPush next, int totalEntries, long totalBytes, long maxStoredBytes)
        {
            var prevEntries = existing.Request.Entries;
            var nextEntries = next.Request.Entries;
            if (prevEntries.Count == 0 || nextEntries.Count == 0)
            {
                return false;
            }

            if (nextEntries[0].Seq <= prevEntries[^1].Seq)
            {
                return false;
            }

            if (prevEntries.Count + nextEntries.Count > MaxCoalescedEntries
                || totalEntries + nextEntries.Count > MaxCoalescedEntries
                || totalBytes + next.EstimatedBytes > maxStoredBytes)
            {
                return false;
            }

            var skipCount = (existing.Request.Skipped?.Count ?? 0) + (next.Request.Skipped?.Count ?? 0);
            return skipCount <= MaxPushSkips;
        }

        private static QueuedPush Merge(QueuedPush existing, QueuedPush next)
        {
            var entries = new List<OpLogEntry>(existing.Request.Entries.Count + next.Request.Entries.Count);
            entries.AddRange(existing.Request.Entries);
            entries.AddRange(next.Request.Entries);
            var skipped = MergeSkips(existing.Request.Skipped, next.Request.Skipped);
            var merged = new ReplicationPushRequest(existing.Request.SourceNode, existing.Request.DatabaseKey, entries)
            {
                RestoreEpoch = existing.Request.RestoreEpoch,
                Skipped = skipped,
            };
            return new QueuedPush(merged, existing.EstimatedBytes + next.EstimatedBytes);
        }

        private static IReadOnlyList<OpLogSkip>? MergeSkips(IReadOnlyList<OpLogSkip>? first, IReadOnlyList<OpLogSkip>? second)
        {
            if (first is not { Count: > 0 })
            {
                return second;
            }

            if (second is not { Count: > 0 })
            {
                return first;
            }

            var merged = new List<OpLogSkip>(first.Count + second.Count);
            var seen = new HashSet<long>();
            for (var i = 0; i < first.Count; i++)
            {
                if (seen.Add(first[i].Seq))
                {
                    merged.Add(first[i]);
                }
            }

            for (var i = 0; i < second.Count; i++)
            {
                if (seen.Add(second[i].Seq))
                {
                    merged.Add(second[i]);
                }
            }

            return merged;
        }

        private static void PrioritizeSystemFirst(List<QueuedPush> items)
        {
            var insertAt = 0;
            for (var i = 0; i < items.Count; i++)
            {
                if (!string.Equals(items[i].Request.DatabaseKey, SystemStore.SystemDb, StringComparison.Ordinal))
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
