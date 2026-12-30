using TerraScale.Engine.Replication;

namespace TerraScale.Server.Features.Replication;

public sealed partial class ReplicationCoordinator
{
    private sealed partial class PeerPushWorker
    {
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

            public long RestoreEpoch => _first.Request.RestoreEpoch;

            public bool CanAppend(QueuedPush next, int totalEntries, long totalBytes, long maxStoredBytes)
            {
                if (next.Request.RestoreEpoch != RestoreEpoch
                    || !(_first.Request.RelayTargets ?? []).SequenceEqual(next.Request.RelayTargets ?? [], StringComparer.Ordinal))
                {
                    return false;
                }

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
                    RelayTargets = req.RelayTargets,
                    Skipped = _skips,
                };
                return new QueuedPush(merged, _estimatedBytes);
            }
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

            if (items.Exists(static item => item.Request.RelayTargets is not null))
            {
                foreach (var item in items) { await SendSingleWithRetryAsync(peer, item, cancellationToken); }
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

                var payload = remaining[0].GetOrEncodeBatch(_owner._client.SupportsDelta(peer.Node), _owner._config.NodeId, remaining);
                var outcome = await _owner._client.PushBatchEncodedAsync(peer, payload, remaining.Count, cancellationToken);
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

            if (remaining.Count > 0 && Volatile.Read(ref _owner._draining) == 0)
            {
                _owner.OwePeer(peer.Node);
                if (_owner._discovery.IsReachable(peer.Node))
                {
                    _owner.NoteActivity();
                }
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
            if (item.Request.RelayTargets is null) { return await SendPrimaryAsync(peer, item, cancellationToken); }
            var outcome = await _owner._client.PushOpsEncodedAsync(peer, item.GetOrEncodeSingle(_owner._client.SupportsDelta(peer.Node)), cancellationToken);
            if (outcome is ReplicationPushResponse { Relayed: true } response && response.Node == peer.Node
                && response.DatabaseKey == item.Request.DatabaseKey) { return true; }

            await _owner.ForwardAsync(item.Request, false, cancellationToken);
            return outcome is ReplicationPushResponse || await SendPrimaryAsync(peer,
                new QueuedPush(item.Request with { RelayTargets = null }, item.EstimatedBytes), cancellationToken);
        }

        private async ValueTask<bool> SendPrimaryAsync(PeerDescriptor peer, QueuedPush item, CancellationToken cancellationToken)
        {
            var encoded = item.GetOrEncodeSingle(_owner._client.SupportsDelta(peer.Node));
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

            if (Volatile.Read(ref _owner._draining) == 0)
            {
                _owner.OwePeer(peer.Node);
                if (_owner._discovery.IsReachable(peer.Node))
                {
                    _owner.NoteActivity();
                }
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
            Interlocked.Exchange(ref _lastSendTimestamp, 0);
            var droppedCount = 0;
            HashSet<string>? keys = null;
            while (_deferred.First is { } node)
            {
                _deferred.RemoveFirst();
                droppedCount++;
                keys ??= new HashSet<string>(StringComparer.Ordinal);
                keys.Add(node.Value.Request.DatabaseKey);
            }

            _deferredCount = 0;
            _deferredBytes = 0;

            if (_waitWorkTask is { IsCompletedSuccessfully: true } done)
            {
                _waitWorkTask = null;
                if (!done.Result)
                {
                    _queueClosed = true;
                }
            }

            if (!_queueClosed && _waitWorkTask is null)
            {
                while (_pushes.TryDequeue(out var stale))
                {
                    droppedCount++;
                    keys ??= new HashSet<string>(StringComparer.Ordinal);
                    keys.Add(stale.Request.DatabaseKey);
                }
            }

            if (droppedCount > 0 && Volatile.Read(ref _owner._draining) == 0)
            {
                Interlocked.Add(ref _owner._droppedOutboundBatches, droppedCount);
                _owner.OwePeer(Volatile.Read(ref _peer).Node);
            }
            else if (_waitWorkTask is not null && Volatile.Read(ref _owner._draining) == 0)
            {
                _owner.OwePeer(Volatile.Read(ref _peer).Node);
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
