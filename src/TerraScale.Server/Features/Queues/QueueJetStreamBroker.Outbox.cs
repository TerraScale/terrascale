using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using TerraScale.Engine;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Queues;

public sealed partial class QueueJetStreamBroker
{
    private readonly record struct OutboxFlushResult(
        bool QueueExists,
        int VisibilitySeconds,
        DateTimeOffset? NextDueAt,
        bool HasReadyBrokerRows,
        QueueFailure? Failure,
        StorageFailure? StorageFailure);

    public void NotifyOutbox(string databaseKey, string queue, IReadOnlyList<QueueOutboxItem>? hints = null)
    {
        if (!IsEnabled || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }
        EnsureStarted();
        var channel = GetOrAddChannel(databaseKey, queue);
        channel.EnqueueHints(hints);
        Interlocked.Increment(ref channel.DirtyVersion);
        channel.PulseWake();
        RequestFlush(databaseKey, queue);
    }

    private void RequestFlush(string databaseKey, string? queue)
    {
        var key = (databaseKey, queue);
        lock (_scheduleLock)
        {
            if (_requested.ContainsKey(key))
            {
                _requested[key] = true;
                return;
            }
            if (_outboxWake.Writer.TryWrite(key))
            {
                _requested[key] = false;
                return;
            }
        }
        ScheduleFlush(databaseKey, queue, _time.GetUtcNow().ToUnixTimeMilliseconds() + 50L);
    }

    private void ScheduleFlush(string databaseKey, string? queue, long dueMs)
    {
        var key = (databaseKey, queue);
        lock (_scheduleLock)
        {
            if (!_scheduledQueues.TryGetValue(key, out var existing) || dueMs < existing)
            {
                _scheduledQueues[key] = dueMs;
                if (dueMs < _nextWakeMs)
                {
                    _nextWakeMs = dueMs;
                    _scheduleChanged.Writer.TryWrite(true);
                }
            }
        }
    }

    private void ClearScheduledQueue(string databaseKey, string queue)
    {
        lock (_scheduleLock)
        {
            _scheduledQueues.Remove((databaseKey, queue));
        }
    }

    private bool TryReadFlushed(QueueChannelState channel, out OutboxFlushResult result)
    {
        result = default;
        if (!channel.Initialized || Volatile.Read(ref channel.FlushedVersion) < Volatile.Read(ref channel.DirtyVersion))
        {
            return false;
        }
        var nextDue = Volatile.Read(ref channel.NextScheduledDueMs);
        if (nextDue > 0 && nextDue <= _time.GetUtcNow().ToUnixTimeMilliseconds())
        {
            return false;
        }
        result = new OutboxFlushResult(
            channel.QueueExists,
            channel.LastVisibilitySeconds,
            nextDue > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(nextDue) : null,
            channel.LastHasReadyBrokerRows,
            null,
            null);
        return true;
    }

    private async ValueTask<OutboxFlushResult> FlushOutboxAsync(
        string databaseKey,
        string queue,
        CancellationToken cancellationToken)
    {
        var channel = GetOrAddChannel(databaseKey, queue);
        if (TryReadFlushed(channel, out var cached))
        {
            return cached;
        }

        await channel.OutboxGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (TryReadFlushed(channel, out cached))
            {
                return cached;
            }
            var targetDirty = Volatile.Read(ref channel.DirtyVersion);
            var nowMs = _time.GetUtcNow().ToUnixTimeMilliseconds();
            var nextDue = Volatile.Read(ref channel.NextScheduledDueMs);
            if ((nextDue == 0 || nextDue > nowMs) && channel.TryTakeHints(OutboxBatchSize, out var hintedItems, out var moreHints))
            {
                if (hintedItems is null || hintedItems.Count == 0)
                {
                    Volatile.Write(ref channel.FlushedVersion, targetDirty);
                    return new OutboxFlushResult(
                        channel.QueueExists,
                        channel.LastVisibilitySeconds,
                        nextDue > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(nextDue) : null,
                        channel.LastHasReadyBrokerRows,
                        null,
                        null);
                }

                if (_nats is null || _nats.ConnectionState == NatsConnectionState.Reconnecting)
                {
                    channel.MarkNeedsDbScan();
                    ScheduleFlush(databaseKey, queue, nowMs + 500L);
                    return new OutboxFlushResult(
                        true,
                        channel.LastVisibilitySeconds,
                        nextDue > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(nextDue) : null,
                        channel.LastHasReadyBrokerRows,
                        BrokerUnavailable(),
                        null);
                }

                var (hintAcks, hintError) = await PublishOutboxBatchAsync(channel, channel.LastVisibilitySeconds, hintedItems, cancellationToken).ConfigureAwait(false);
                if (hintAcks.Count > 0)
                {
                    channel.RecordHandedOff(hintAcks);
                    channel.LastHasReadyBrokerRows = true;
                }
                if (hintError is not null)
                {
                    channel.MarkNeedsDbScan();
                    ScheduleFlush(databaseKey, queue, _time.GetUtcNow().ToUnixTimeMilliseconds() + 500L);
                    return new OutboxFlushResult(
                        true,
                        channel.LastVisibilitySeconds,
                        nextDue > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(nextDue) : null,
                        channel.LastHasReadyBrokerRows,
                        hintError,
                        null);
                }
                if (!moreHints)
                {
                    Volatile.Write(ref channel.FlushedVersion, targetDirty);
                    if (channel.PendingHandedOffCount >= HandedOffFlushThreshold && Volatile.Read(ref channel.Receivers) == 0)
                    {
                        _ = await FlushPendingHandedOffAsync(databaseKey, queue, channel, CancellationToken.None).ConfigureAwait(false);
                    }
                    return new OutboxFlushResult(
                        true,
                        channel.LastVisibilitySeconds,
                        nextDue > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(nextDue) : null,
                        true,
                        null,
                        null);
                }
                Interlocked.Increment(ref channel.DirtyVersion);
                RequestFlush(databaseKey, queue);
                return new OutboxFlushResult(
                    true,
                    channel.LastVisibilitySeconds,
                    nextDue > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(nextDue) : null,
                    true,
                    null,
                    null);
            }

            var markOutcome = await FlushPendingHandedOffAsync(databaseKey, queue, channel, CancellationToken.None).ConfigureAwait(false);
            if (markOutcome is QueueFailure preMarkFailure)
            {
                return new OutboxFlushResult(channel.QueueExists, channel.LastVisibilitySeconds, null, channel.LastHasReadyBrokerRows, preMarkFailure, null);
            }
            if (markOutcome is StorageFailure preMarkStorage)
            {
                return new OutboxFlushResult(channel.QueueExists, channel.LastVisibilitySeconds, null, channel.LastHasReadyBrokerRows, null, preMarkStorage);
            }

            channel.Initialized = false;
            var prepared = await _engine.PrepareQueueOutboxAsync(databaseKey, queue, OutboxBatchSize, cancellationToken).ConfigureAwait(false);
            switch (prepared)
            {
                case QueueFailure failure:
                    return new OutboxFlushResult(false, channel.LastVisibilitySeconds, null, false, failure, null);
                case StorageFailure storage:
                    return new OutboxFlushResult(false, channel.LastVisibilitySeconds, null, false, null, storage);
                case QueueOutboxBatch batch:
                    channel.QueueExists = batch.QueueExists;
                    channel.LastVisibilitySeconds = batch.VisibilitySeconds;
                    channel.LastHasReadyBrokerRows = batch.HasReadyJobs;

                    var nextDueMs = batch.NextDueAt?.ToUnixTimeMilliseconds() ?? 0L;
                    Volatile.Write(ref channel.NextScheduledDueMs, nextDueMs);
                    if (nextDueMs > 0)
                    {
                        ScheduleFlush(databaseKey, queue, nextDueMs);
                    }
                    else
                    {
                        ClearScheduledQueue(databaseKey, queue);
                    }

                    if (!batch.QueueExists || batch.Items.Count == 0)
                    {
                        Volatile.Write(ref channel.FlushedVersion, targetDirty);
                        channel.MarkDbScanCleanIfUnchanged(targetDirty);
                        channel.Initialized = true;
                        return new OutboxFlushResult(
                            batch.QueueExists,
                            batch.VisibilitySeconds,
                            batch.NextDueAt,
                            channel.LastHasReadyBrokerRows,
                            null,
                            null);
                    }

                    if (_nats is null || _nats.ConnectionState == NatsConnectionState.Reconnecting)
                    {
                        ScheduleFlush(databaseKey, queue, _time.GetUtcNow().ToUnixTimeMilliseconds() + 500L);
                        return new OutboxFlushResult(
                            true,
                            batch.VisibilitySeconds,
                            batch.NextDueAt,
                            channel.LastHasReadyBrokerRows,
                            BrokerUnavailable(),
                            null);
                    }

                    var (acks, publishError) = await PublishOutboxBatchAsync(channel, batch.VisibilitySeconds, batch.Items, cancellationToken).ConfigureAwait(false);
                    if (acks.Count > 0)
                    {
                        channel.RecordHandedOff(acks);
                        channel.LastHasReadyBrokerRows = true;
                    }

                    if (publishError is not null)
                    {
                        ScheduleFlush(databaseKey, queue, _time.GetUtcNow().ToUnixTimeMilliseconds() + 500L);
                        return new OutboxFlushResult(true, batch.VisibilitySeconds, batch.NextDueAt, channel.LastHasReadyBrokerRows, publishError, null);
                    }

                    if (batch.Items.Count < OutboxBatchSize)
                    {
                        Volatile.Write(ref channel.FlushedVersion, targetDirty);
                        channel.MarkDbScanCleanIfUnchanged(targetDirty);
                        channel.Initialized = true;
                        if (channel.PendingHandedOffCount >= HandedOffFlushThreshold && Volatile.Read(ref channel.Receivers) == 0)
                        {
                            _ = await FlushPendingHandedOffAsync(databaseKey, queue, channel, CancellationToken.None).ConfigureAwait(false);
                        }
                        return new OutboxFlushResult(
                            true,
                            batch.VisibilitySeconds,
                            batch.NextDueAt,
                            true,
                            null,
                            null);
                    }
                    break;
            }

            Interlocked.Increment(ref channel.DirtyVersion);
            RequestFlush(databaseKey, queue);
            return new OutboxFlushResult(
                channel.QueueExists,
                channel.LastVisibilitySeconds,
                channel.NextScheduledDueMs > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(channel.NextScheduledDueMs) : null,
                channel.LastHasReadyBrokerRows,
                null,
                null);
        }
        finally
        {
            channel.OutboxGate.Release();
        }
    }

    private async ValueTask<QueueBrokerAckOutcome> FlushPendingHandedOffAsync(
        string databaseKey,
        string queue,
        QueueChannelState channel,
        CancellationToken cancellationToken)
    {
        var pending = channel.TakePendingHandedOff();
        if (pending is null || pending.Count == 0)
        {
            return new QueueBrokerAcked(0);
        }
        try
        {
            var marked = await _engine.MarkQueueOutboxHandedOffAsync(databaseKey, queue, pending, cancellationToken).ConfigureAwait(false);
            if (marked is StorageFailure)
            {
                channel.RestorePendingHandedOff(pending);
            }
            return marked;
        }
        catch
        {
            channel.RestorePendingHandedOff(pending);
            throw;
        }
    }

    private async Task FlushAllPendingHandedOffAsync(CancellationToken cancellationToken)
    {
        foreach (var (key, channel) in _channels)
        {
            if (channel.PendingHandedOffCount == 0) { continue; }
            try
            {
                _ = await FlushPendingHandedOffAsync(key.DatabaseKey, key.Queue, channel, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogBrokerWarning(_logger, "flush_handed_off", ex.GetType().Name);
            }
        }
    }

    private async Task<(List<QueueOutboxAck> Acks, QueueFailure? Error)> PublishOutboxBatchAsync(
        QueueChannelState channel,
        int visibilitySeconds,
        IReadOnlyList<QueueOutboxItem> items,
        CancellationToken cancellationToken)
    {
        List<QueueOutboxAck> acks = new(items.Count);
        try
        {
            using var timeout = CreateBrokerTimeout(cancellationToken);
            var js = await EnsureStreamAsync(timeout.Token).ConfigureAwait(false);
            var consumer = EnsureConsumerAsync(channel, visibilitySeconds, forceUpdate: false, timeout.Token);
            if (consumer.IsCompletedSuccessfully)
            {
                Volatile.Write(ref channel.Publishing, consumer.Result);
                var succeeded = await PublishWindowAsync(js, channel, items, acks, timeout.Token).ConfigureAwait(false);
                return (acks, succeeded ? null : BrokerUnavailable());
            }

            var initialization = consumer.AsTask();
            var dispatch = PublishWindowAsync(js, channel, items, acks, timeout.Token);
            await Task.WhenAll(initialization, dispatch).ConfigureAwait(false);
            return (acks, dispatch.Result ? null : BrokerUnavailable());
        }
        catch (Exception ex) when (IsTransientBrokerException(ex, cancellationToken))
        {
            InvalidateBrokerOnNotFound(channel, ex);
            LogBrokerWarning(_logger, "outbox_publish", ex.GetType().Name);
            return (acks, BrokerUnavailable());
        }
        finally
        {
            Volatile.Write(ref channel.Publishing, null);
        }
    }

    private async Task<bool> PublishWindowAsync(
        INatsJSContext js,
        QueueChannelState channel,
        IReadOnlyList<QueueOutboxItem> items,
        List<QueueOutboxAck> acks,
        CancellationToken cancellationToken)
    {
        if (items.Count == 1)
        {
            var item = items[0];
            var payload = SerializeEnvelope(item.Id, item.DispatchGen);
            var msgId = channel.MessageIdFor(item);
            var ack = await js.PublishAsync(
                channel.Subject,
                payload,
                serializer: NatsDefaultSerializer<byte[]>.Default,
                opts: new NatsJSPubOpts { MsgId = msgId },
                cancellationToken: cancellationToken).ConfigureAwait(false);
            acks.Add(ConfirmDispatch(item, ack));
            return true;
        }

        var tasks = new Task<QueueOutboxAck?>[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            tasks[i] = PublishSingleOutboxItemAsync(js, channel, item, cancellationToken);
        }

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        var hadFailure = false;
        for (var i = 0; i < results.Length; i++)
        {
            if (results[i] is { } ack)
            {
                acks.Add(ack);
            }
            else
            {
                hadFailure = true;
            }
        }

        return !hadFailure;
    }

    private static QueueOutboxAck ConfirmDispatch(QueueOutboxItem item, PubAckResponse ack)
    {
        if (ack.Error is { } error) { throw new NatsJSApiException(error); }
        if (ack.Stream != StreamName || ack.Seq == 0)
        {
            throw new IOException("JetStream did not confirm the queue stream and sequence.");
        }
        return new QueueOutboxAck(item.Id, item.DispatchGen, ack.Seq, item.JobSequence);
    }

    private async Task<QueueOutboxAck?> PublishSingleOutboxItemAsync(
        INatsJSContext js,
        QueueChannelState channel,
        QueueOutboxItem item,
        CancellationToken cancellationToken)
    {
        try
        {
            var payload = SerializeEnvelope(item.Id, item.DispatchGen);
            var msgId = channel.MessageIdFor(item);
            var ack = await js.PublishAsync(
                channel.Subject,
                payload,
                serializer: NatsDefaultSerializer<byte[]>.Default,
                opts: new NatsJSPubOpts { MsgId = msgId },
                cancellationToken: cancellationToken).ConfigureAwait(false);
            return ConfirmDispatch(item, ack);
        }
        catch (Exception ex) when (IsTransientBrokerException(ex, cancellationToken))
        {
            InvalidateBrokerOnNotFound(channel, ex);
            LogBrokerWarning(_logger, "outbox_publish_item", ex.GetType().Name);
            return null;
        }
    }

    private Task RunOutboxAndRecoveryLoopAsync(CancellationToken stoppingToken)
    {
        var tasks = new Task[MaxOutboxWorkers + 1];
        for (var i = 0; i < MaxOutboxWorkers; i++)
        {
            tasks[i] = RunOutboxWorkerAsync(stoppingToken);
        }
        tasks[^1] = RunRecoverySchedulerAsync(stoppingToken);
        return Task.WhenAll(tasks);
    }

    private async Task RunOutboxWorkerAsync(CancellationToken stoppingToken)
    {
        await foreach (var request in _outboxWake.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
        {
            if (stoppingToken.IsCancellationRequested) { return; }
            var (databaseKey, queue) = request;
            lock (_scheduleLock) { _requested[request] = false; }
            try
            {
                if (queue is null)
                {
                    await SweepDatabaseOutboxAsync(databaseKey, stoppingToken).ConfigureAwait(false);
                }
                else
                {
                    _ = await FlushOutboxAsync(databaseKey, queue, stoppingToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogRecoveryFailed(_logger, ex.GetType().Name);
                ScheduleFlush(databaseKey, queue, _time.GetUtcNow().ToUnixTimeMilliseconds() + 1000L);
            }
            finally
            {
                bool repeat;
                lock (_scheduleLock) { _requested.Remove(request, out repeat); }
                if (repeat && !stoppingToken.IsCancellationRequested) { RequestFlush(databaseKey, queue); }
            }
        }
    }

    private async Task RunRecoverySchedulerAsync(CancellationToken stoppingToken)
    {
        var nextSweepAtMs = _time.GetUtcNow().ToUnixTimeMilliseconds() + 200L;
        var batch = new HashSet<(string DatabaseKey, string? Queue)>();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var nowMs = _time.GetUtcNow().ToUnixTimeMilliseconds();
                if (nowMs >= nextSweepAtMs)
                {
                    nextSweepAtMs = nowMs + (long)RecoverySweepInterval.TotalMilliseconds;
                    if (_nats is { ConnectionState: not NatsConnectionState.Reconnecting })
                    {
                        foreach (var (dbKey, _) in _engine.EnumerateDatabaseFiles())
                        {
                            if (stoppingToken.IsCancellationRequested) { return; }
                            RequestFlush(dbKey, null);
                        }
                    }
                }
                batch.Clear();
                var nextWake = CollectDueScheduledQueues(nowMs, batch, nextSweepAtMs);
                foreach (var (dbKey, queue) in batch)
                {
                    RequestFlush(dbKey, queue);
                }

                var waitMs = Math.Max(1L, nextWake - _time.GetUtcNow().ToUnixTimeMilliseconds());
                using var delayCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(waitMs), _time);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, delayCts.Token);
                await _scheduleChanged.Reader.ReadAsync(linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                if (stoppingToken.IsCancellationRequested) { return; }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogRecoveryFailed(_logger, ex.GetType().Name);
                await Task.Delay(TimeSpan.FromSeconds(1), _time, stoppingToken).ConfigureAwait(false);
            }
        }
    }

    private long CollectDueScheduledQueues(long nowMs, HashSet<(string DatabaseKey, string? Queue)> due, long nextWake)
    {
        lock (_scheduleLock)
        {
            List<(string DatabaseKey, string? Queue)>? ready = null;
            foreach (var (key, dueMs) in _scheduledQueues)
            {
                if (dueMs <= nowMs)
                {
                    (ready ??= []).Add(key);
                }
                else if (dueMs < nextWake)
                {
                    nextWake = dueMs;
                }
            }
            if (ready is not null)
            {
                for (var i = 0; i < ready.Count; i++)
                {
                    _scheduledQueues.Remove(ready[i]);
                    due.Add(ready[i]);
                }
            }
            _nextWakeMs = nextWake;
            return nextWake;
        }
    }

    private async Task SweepDatabaseOutboxAsync(string databaseKey, CancellationToken cancellationToken)
    {
        if (!TieredStorageService.TryParseDatabaseKey(databaseKey, out var projectId, out var databaseName))
        {
            return;
        }

        const int pageSize = 64;
        var pending = await _engine.ListPendingQueueOutboxAsync(databaseKey, pageSize, cancellationToken).ConfigureAwait(false);
        if (pending is not QueuePendingList list)
        {
            return;
        }

        if (list.NextDueAt is { } nextDue)
        {
            ScheduleFlush(databaseKey, null, nextDue.ToUnixTimeMilliseconds());
        }
        if (list.DueQueues.Count == 0) { return; }

        var lookup = await _systemStore.GetDatabaseByNameAsync(projectId, databaseName, cancellationToken).ConfigureAwait(false);
        if (lookup is not DatabaseInfo database)
        {
            return;
        }

        if (!await _authority.IsLocalAsync(database, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        foreach (var queue in list.DueQueues)
        {
            if (cancellationToken.IsCancellationRequested) { return; }
            NotifyOutbox(databaseKey, queue);
        }
        if (list.DueQueues.Count == pageSize)
        {
            ScheduleFlush(databaseKey, null, _time.GetUtcNow().ToUnixTimeMilliseconds() + 500L);
        }
    }
}
