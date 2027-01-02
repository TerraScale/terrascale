using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Webhooks;

public sealed partial class WebhookEventBridge
{
    public static readonly TimeSpan BehindLogInterval = TimeSpan.FromMinutes(5);

    private const int MaxCommittedMarksTracked = 4096;

    private sealed record PendingAdvance(
        string DatabaseKey,
        LocalConsumerMark? Expected,
        long RestoreEpoch,
        long Seq,
        string? OpId,
        string State);

    private readonly Dictionary<string, (long RestoreEpoch, long Seq)> _ahead = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _pendingSince = new(StringComparer.Ordinal);
    private readonly Lock _advanceGate = new();
    private readonly Dictionary<string, PendingAdvance> _pendingAdvances = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingAdvance> _inflightAdvances = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LocalConsumerMark> _lastCommittedMarks = new(StringComparer.Ordinal);
    private readonly CoalescingSignal _advanceWake = new(singleReader: true);
    private TaskCompletionSource? _advanceDrainWaiter;
    private DateTimeOffset _behindLoggedAt = DateTimeOffset.MinValue;

    private long? AheadOf(LocalConsumerPosition position, bool rewinding)
    {
        if (rewinding || takeover.IsSettled())
        {
            _ahead.Remove(position.DatabaseKey);
            return null;
        }

        if (_ahead.TryGetValue(position.DatabaseKey, out var ahead)
            && ahead.RestoreEpoch == position.RestoreEpoch
            && ahead.Seq > (position.Mark?.Seq ?? 0))
        {
            return ahead.Seq;
        }

        _ahead.Remove(position.DatabaseKey);
        return null;
    }

    private static void Own(List<NewWebhookDelivery> deliveries, Dictionary<string, int> entryOf, int from, int entry)
    {
        for (var i = from; i < deliveries.Count; i++)
        {
            entryOf[deliveries[i].Id] = entry;
        }
    }

    private async ValueTask<OutboxStep> QueueScannedAsync(
        LocalConsumerPosition position,
        IReadOnlyList<OpLogEntry> entries,
        List<NewWebhookDelivery> deliveries,
        Dictionary<string, int> entryOf,
        string state,
        bool hasMore,
        bool ahead,
        bool rewinding,
        CancellationToken cancellationToken,
        long tailSeq = 0)
    {
        if (await DropRecordedAsync(deliveries, _bridgeStartedAt, cancellationToken) is { } dropFailure)
        {
            return RetryLater("drop_recorded", position.DatabaseKey, dropFailure.Message);
        }

        var cutoff = time.GetUtcNow() - WebhookTakeover.Grace;
        int? held = null;
        if (deliveries.Count > 0 && !takeover.IsSettled())
        {
            foreach (var delivery in deliveries)
            {
                if (Ulid.Parse(delivery.Id).Time <= cutoff && entryOf[delivery.Id] is var entry && (held is not { } first || entry < first))
                {
                    held = entry;
                }
            }
        }

        if (held is null && !ahead)
        {
            if (deliveries.Count > 0)
            {
                var queued = await PersistDeliveriesAsync(deliveries, cancellationToken);
                if (queued is WebhookStorageFailure failed)
                {
                    return RetryLater("persist_deliveries", position.DatabaseKey, failed.Message);
                }
            }

            var effective = EffectiveMark(position, out _);
            var currentSeq = effective?.Seq ?? 0;
            var useTail = !hasMore && tailSeq > (entries.Count > 0 ? entries[^1].Seq : currentSeq);
            var stateChanged = !hasMore && entries.Count == 0 && !string.Equals(effective?.State, state, StringComparison.Ordinal);
            if (!useTail && !stateChanged && entries.Count == 0)
            {
                return new OutboxDone();
            }

            var targetSeq = entries.Count > 0 && !useTail ? entries[^1].Seq : Math.Max(tailSeq, currentSeq);
            var targetOpId = entries.Count > 0 && !useTail ? entries[^1].OpId : null;
            if (deliveries.Count > 0 || HasPendingAdvance(position.DatabaseKey))
            {
                QueuePendingAdvance(position, targetSeq, targetOpId, state);
                return hasMore ? new OutboxMore() : new OutboxDone();
            }

            return await AdvanceToAsync(position, targetSeq, targetOpId, state, hasMore, cancellationToken);
        }

        List<NewWebhookDelivery> fresh = held is null ? deliveries : [.. deliveries.Where(delivery => Ulid.Parse(delivery.Id).Time > cutoff)];
        if (await EnqueueScannedAsync(fresh, cancellationToken) is { } freshFailure)
        {
            return RetryLater("enqueue_fresh", position.DatabaseKey, freshFailure.Message);
        }

        if (!ahead && held is { } boundary && boundary > 0)
        {
            OutboxStep? stop = await AdvanceCursorAsync(position, [.. entries.Take(boundary)], state, false, cancellationToken) switch
            {
                OutboxDone => null,
                OutboxMore more => more,
                OutboxRetry retry => retry,
            };
            if (stop is { } stopped)
            {
                return stopped;
            }
        }

        var reached = entries.Count > 0 ? entries[^1].Seq : tailSeq;
        if (reached > (position.Mark?.Seq ?? 0))
        {
            _ahead[position.DatabaseKey] = (position.RestoreEpoch, reached);
        }

        if (hasMore && !(rewinding && held == 0))
        {
            return new OutboxMore();
        }

        return new OutboxRetry();
    }

    private bool HasPendingAdvance(string databaseKey)
    {
        lock (_advanceGate)
        {
            return _pendingAdvances.ContainsKey(databaseKey) || _inflightAdvances.ContainsKey(databaseKey);
        }
    }

    private bool TryGetPendingSeq(string databaseKey, long restoreEpoch, string state, out long seq, out bool mismatch)
    {
        lock (_advanceGate)
        {
            PendingAdvance? current = null;
            if (_pendingAdvances.TryGetValue(databaseKey, out var pending))
            {
                current = pending;
            }
            else if (_inflightAdvances.TryGetValue(databaseKey, out var inflight))
            {
                current = inflight;
            }

            if (current is null)
            {
                seq = 0;
                mismatch = false;
                return false;
            }

            if (current.RestoreEpoch != restoreEpoch || !string.Equals(current.State, state, StringComparison.Ordinal))
            {
                seq = 0;
                mismatch = true;
                return false;
            }

            seq = current.Seq;
            mismatch = false;
            return true;
        }
    }

    private LocalConsumerMark? EffectiveMark(LocalConsumerPosition position, out bool mismatch)
    {
        lock (_advanceGate)
        {
            PendingAdvance? current = null;
            if (_pendingAdvances.TryGetValue(position.DatabaseKey, out var pending))
            {
                current = pending;
            }
            else if (_inflightAdvances.TryGetValue(position.DatabaseKey, out var inflight))
            {
                current = inflight;
            }

            if (current is null)
            {
                mismatch = false;
                return position.Mark;
            }

            if (current.RestoreEpoch != position.RestoreEpoch)
            {
                mismatch = true;
                return position.Mark;
            }

            mismatch = false;
            var seq = Math.Max(current.Seq, position.Mark?.Seq ?? 0);
            var startedAt = position.Mark?.StartedAt ?? _outboxStartedAt;
            return new LocalConsumerMark(seq, current.RestoreEpoch, current.State, startedAt);
        }
    }

    private void ClearLastCommittedMark(string databaseKey)
    {
        lock (_advanceGate)
        {
            _lastCommittedMarks.Remove(databaseKey);
        }
    }

    private void QueuePendingAdvance(LocalConsumerPosition position, long seq, string? opId, string state)
    {
        lock (_advanceGate)
        {
            if (_pendingAdvances.TryGetValue(position.DatabaseKey, out var existing))
            {
                _pendingAdvances[position.DatabaseKey] = existing with { RestoreEpoch = position.RestoreEpoch, Seq = seq, OpId = opId, State = state };
            }
            else
            {
                var expected = position.Mark;
                if (!_inflightAdvances.ContainsKey(position.DatabaseKey)
                    && _lastCommittedMarks.TryGetValue(position.DatabaseKey, out var committed)
                    && committed.RestoreEpoch == position.RestoreEpoch
                    && (expected is null
                        || committed.Seq > expected.Seq
                        || (committed.Seq == expected.Seq && !string.Equals(committed.State, expected.State, StringComparison.Ordinal))))
                {
                    expected = committed;
                }

                _pins.Hold(position.DatabaseKey);
                _pendingAdvances[position.DatabaseKey] = new PendingAdvance(position.DatabaseKey, expected, position.RestoreEpoch, seq, opId, state);
            }
        }

        _advanceWake.Set();
    }

    private async ValueTask FlushPendingAdvanceAsync(string databaseKey, CancellationToken cancellationToken)
    {
        while (true)
        {
            Task wait;
            lock (_advanceGate)
            {
                if (!_pendingAdvances.ContainsKey(databaseKey) && !_inflightAdvances.ContainsKey(databaseKey))
                {
                    return;
                }

                _advanceDrainWaiter ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                wait = _advanceDrainWaiter.Task;
            }

            _advanceWake.Set();
            await wait.WaitAsync(cancellationToken);
        }
    }

    private async Task RunAdvanceSyncLoopAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                if (!await FlushAdvanceBatchAsync(stoppingToken))
                {
                    if (!await _advanceWake.WaitForSignalAsync(stoppingToken))
                    {
                        break;
                    }

                    _advanceWake.Drain();
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }

        try
        {
            await FlushAdvanceBatchAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogProcessFailed(logger, ex);
        }
    }

    private async ValueTask<bool> FlushAdvanceBatchAsync(CancellationToken cancellationToken)
    {
        List<PendingAdvance> batch;
        lock (_advanceGate)
        {
            if (_pendingAdvances.Count == 0)
            {
                return false;
            }

            batch = new List<PendingAdvance>(_pendingAdvances.Count);
            foreach (var item in _pendingAdvances.Values)
            {
                batch.Add(item);
                _inflightAdvances[item.DatabaseKey] = item;
            }

            _pendingAdvances.Clear();
        }

        WebhookStorageFailure? syncFailure;
        try
        {
            syncFailure = await store.SyncDeliveriesToDiskAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            RestoreInflightOnCancel(batch);
            throw;
        }

        if (syncFailure is { } failed)
        {
            ReportStorageFailure("sync_deliveries", batch[0].DatabaseKey, failed.Message);
            DropInflightAndNotify(batch);
            if (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(OutboxRetryDelay, time, cancellationToken);
                for (var i = 0; i < batch.Count; i++)
                {
                    MarkDirty(batch[i].DatabaseKey);
                }
            }

            for (var i = 0; i < batch.Count; i++)
            {
                _pins.Release(batch[i].DatabaseKey, IsHeldNeeded);
            }

            return true;
        }

        List<string>? retry = null;
        for (var i = 0; i < batch.Count; i++)
        {
            var item = batch[i];
            LocalConsumerAdvanceOutcome advanced;
            try
            {
                advanced = await engine.AdvanceLocalConsumerAsync(
                    new LocalConsumerAdvance(item.DatabaseKey, OutboxConsumer, item.Expected, item.RestoreEpoch, item.Seq, item.OpId, item.State, _outboxStartedAt),
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                RestoreInflightOnCancel(batch.GetRange(i, batch.Count - i));
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogProcessFailed(logger, ex);
                advanced = new TerraScale.Engine.StorageFailure(ex.Message);
            }

            switch (advanced)
            {
                case LocalConsumerAdvanced:
                    ClearContention(item.DatabaseKey);
                    CompleteInflightSuccess(item);
                    _pins.Release(item.DatabaseKey, IsHeldNeeded);
                    break;
                case LocalConsumerMoved:
                    ClearContention(item.DatabaseKey);
                    ClearInflightKey(item.DatabaseKey);
                    MarkDirty(item.DatabaseKey);
                    _pins.Release(item.DatabaseKey, IsHeldNeeded);
                    break;
                case DatabaseNotLocal:
                    ClearContention(item.DatabaseKey);
                    ClearInflightKey(item.DatabaseKey);
                    _pins.Release(item.DatabaseKey, IsHeldNeeded);
                    break;
                case TerraScale.Engine.StorageFailure failure:
                    ReportStorageFailure("advance_cursor", item.DatabaseKey, failure.Detail, failure.Kind is StorageContended);
                    ClearInflightKey(item.DatabaseKey);
                    (retry ??= []).Add(item.DatabaseKey);
                    break;
            }
        }

        if (retry is { Count: > 0 })
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(OutboxRetryDelay, time, cancellationToken);
                for (var i = 0; i < retry.Count; i++)
                {
                    MarkDirty(retry[i]);
                }
            }

            for (var i = 0; i < retry.Count; i++)
            {
                _pins.Release(retry[i], IsHeldNeeded);
            }
        }

        return true;
    }

    private void CompleteInflightSuccess(PendingAdvance item)
    {
        TaskCompletionSource? waiter;
        lock (_advanceGate)
        {
            _inflightAdvances.Remove(item.DatabaseKey);
            var committed = new LocalConsumerMark(item.Seq, item.RestoreEpoch, item.State, _outboxStartedAt);
            if (_lastCommittedMarks.Count >= MaxCommittedMarksTracked && !_lastCommittedMarks.ContainsKey(item.DatabaseKey))
            {
                _lastCommittedMarks.Clear();
            }

            _lastCommittedMarks[item.DatabaseKey] = committed;
            if (_pendingAdvances.TryGetValue(item.DatabaseKey, out var next) && next.RestoreEpoch == item.RestoreEpoch)
            {
                _pendingAdvances[item.DatabaseKey] = next with
                {
                    Expected = committed,
                };
            }

            waiter = _advanceDrainWaiter;
            _advanceDrainWaiter = null;
        }

        waiter?.TrySetResult();
    }

    private void ClearInflightKey(string databaseKey)
    {
        TaskCompletionSource? waiter;
        lock (_advanceGate)
        {
            _inflightAdvances.Remove(databaseKey);
            _pendingAdvances.Remove(databaseKey);
            _lastCommittedMarks.Remove(databaseKey);
            waiter = _advanceDrainWaiter;
            _advanceDrainWaiter = null;
        }

        waiter?.TrySetResult();
    }

    private void DropInflightAndNotify(List<PendingAdvance> batch)
    {
        TaskCompletionSource? waiter;
        lock (_advanceGate)
        {
            for (var i = 0; i < batch.Count; i++)
            {
                _inflightAdvances.Remove(batch[i].DatabaseKey);
                _pendingAdvances.Remove(batch[i].DatabaseKey);
                _lastCommittedMarks.Remove(batch[i].DatabaseKey);
            }

            waiter = _advanceDrainWaiter;
            _advanceDrainWaiter = null;
        }

        waiter?.TrySetResult();
    }

    private void RestoreInflightOnCancel(List<PendingAdvance> remaining)
    {
        TaskCompletionSource? waiter;
        lock (_advanceGate)
        {
            for (var i = 0; i < remaining.Count; i++)
            {
                var item = remaining[i];
                _inflightAdvances.Remove(item.DatabaseKey);
                if (!_pendingAdvances.ContainsKey(item.DatabaseKey))
                {
                    _pendingAdvances[item.DatabaseKey] = item;
                }
            }

            waiter = _advanceDrainWaiter;
            _advanceDrainWaiter = null;
        }

        waiter?.TrySetResult();
    }

    private async ValueTask<WebhookStorageFailure?> EnqueueScannedAsync(List<NewWebhookDelivery> deliveries, CancellationToken cancellationToken)
    {
        if (deliveries.Count == 0)
        {
            return null;
        }

        return await PersistDeliveriesAsync(deliveries, cancellationToken) switch
        {
            WebhookDeliveriesInserted => store.SyncDeliveriesToDisk(),
            WebhookStorageFailure failure => failure,
        };
    }

    private void NoteProgress(string databaseKey, OutboxStep step, DateTimeOffset now)
    {
        _ = step switch
        {
            OutboxDone => _pendingSince.Remove(databaseKey),
            OutboxMore => _pendingSince.TryAdd(databaseKey, now),
            OutboxRetry => _pendingSince.TryAdd(databaseKey, now),
        };
    }

    private void WarnIfBehind(DateTimeOffset now)
    {
        var limit = ReplayMargin / 2;
        if (now - _behindLoggedAt < BehindLogInterval)
        {
            return;
        }

        var behind = _pendingSince.Where(pair => now - pair.Value >= limit).OrderBy(static pair => pair.Value).ToArray();
        if (behind.Length == 0)
        {
            return;
        }

        _behindLoggedAt = now;
        LogOutboxBehind(logger, behind.Length, behind[0].Key, behind[0].Value, ReplayMargin);
    }

    [LoggerMessage(EventId = 7729, Level = LogLevel.Warning, Message = "Webhook outbox has been held or behind on {Count} databases, the oldest {Database} since {Since}; if this node fails for good while an event waits longer than {Margin}, no peer queues a delivery for it")]
    private static partial void LogOutboxBehind(ILogger logger, int count, string database, DateTimeOffset since, TimeSpan margin);
}
