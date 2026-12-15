using NATS.Client.Core;
using NATS.Client.JetStream;
using TerraScale.Engine;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Queues;

public sealed partial class QueueJetStreamBroker
{
    private readonly record struct OutboxFlushResult(
        bool QueueExists,
        int PublishedCount,
        int VisibilitySeconds,
        DateTimeOffset? NextDueAt,
        bool HasReadyBrokerRows,
        QueueFailure? Failure,
        StorageFailure? StorageFailure);

    public void NotifyOutbox(string databaseKey, string queue)
    {
        if (!IsEnabled || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }
        EnsureStarted();
        var channel = GetOrAddChannel(databaseKey, queue);
        Interlocked.Increment(ref channel.DirtyVersion);
        channel.PulseWake();
        if (!_outboxWake.Writer.TryWrite((databaseKey, queue)))
        {
            ScheduleQueueFlush(databaseKey, queue, 0);
        }
    }

    private void ScheduleQueueFlush(string databaseKey, string queue, long dueMs)
    {
        var key = (databaseKey, queue);
        lock (_scheduleLock)
        {
            if (!_scheduledQueues.TryGetValue(key, out var existing) || dueMs < existing)
            {
                _scheduledQueues[key] = dueMs;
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

    private async ValueTask<OutboxFlushResult> FlushOutboxAsync(
        string databaseKey,
        string queue,
        bool force,
        CancellationToken cancellationToken)
    {
        var channel = GetOrAddChannel(databaseKey, queue);
        var nowMs = _time.GetUtcNow().ToUnixTimeMilliseconds();
        if (!force && channel.Initialized)
        {
            var dirty = Volatile.Read(ref channel.DirtyVersion);
            var flushed = Volatile.Read(ref channel.FlushedVersion);
            var nextDue = Volatile.Read(ref channel.NextScheduledDueMs);
            if (flushed >= dirty && (nextDue == 0 || nowMs < nextDue))
            {
                return new OutboxFlushResult(
                    channel.QueueExists,
                    0,
                    channel.LastVisibilitySeconds,
                    nextDue > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(nextDue) : null,
                    channel.LastHasReadyBrokerRows,
                    null,
                    null);
            }
        }

        await channel.OutboxGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var totalPublished = 0;
            for (var round = 0; round < MaxOutboxBatchesPerFlush; round++)
            {
                var targetDirty = Volatile.Read(ref channel.DirtyVersion);
                var prepared = await _engine.PrepareQueueOutboxAsync(databaseKey, queue, OutboxBatchSize, cancellationToken).ConfigureAwait(false);
                switch (prepared)
                {
                    case QueueFailure failure:
                        return new OutboxFlushResult(false, totalPublished, channel.LastVisibilitySeconds, null, false, failure, null);
                    case StorageFailure storage:
                        return new OutboxFlushResult(false, totalPublished, channel.LastVisibilitySeconds, null, false, null, storage);
                    case QueueOutboxBatch batch:
                        channel.QueueExists = batch.QueueExists;
                        channel.LastVisibilitySeconds = batch.VisibilitySeconds;
                        channel.LastHasReadyBrokerRows = batch.HasReadyBrokerRows || totalPublished > 0;
                        channel.Initialized = true;

                        var nextDueMs = batch.NextDueAt?.ToUnixTimeMilliseconds() ?? 0L;
                        Volatile.Write(ref channel.NextScheduledDueMs, nextDueMs);
                        if (nextDueMs > _time.GetUtcNow().ToUnixTimeMilliseconds())
                        {
                            ScheduleQueueFlush(databaseKey, queue, nextDueMs);
                        }
                        else
                        {
                            ClearScheduledQueue(databaseKey, queue);
                        }

                        if (!batch.QueueExists || batch.Items.Count == 0)
                        {
                            Volatile.Write(ref channel.FlushedVersion, targetDirty);
                            return new OutboxFlushResult(
                                batch.QueueExists,
                                totalPublished,
                                batch.VisibilitySeconds,
                                batch.NextDueAt,
                                channel.LastHasReadyBrokerRows,
                                null,
                                null);
                        }

                        if (_nats is null || _nats.ConnectionState == NatsConnectionState.Reconnecting)
                        {
                            return new OutboxFlushResult(
                                true,
                                totalPublished,
                                batch.VisibilitySeconds,
                                batch.NextDueAt,
                                channel.LastHasReadyBrokerRows,
                                BrokerUnavailable(),
                                null);
                        }

                        var (acks, publishError) = await PublishOutboxBatchAsync(channel, batch.VisibilitySeconds, batch.Items, cancellationToken).ConfigureAwait(false);
                        if (acks.Count > 0)
                        {
                            var marked = await _engine.MarkQueueOutboxHandedOffAsync(databaseKey, queue, acks, CancellationToken.None).ConfigureAwait(false);
                            switch (marked)
                            {
                                case QueueBrokerAcked:
                                    totalPublished += acks.Count;
                                    channel.LastHasReadyBrokerRows = true;
                                    break;
                                case QueueFailure markFailure:
                                    return new OutboxFlushResult(true, totalPublished, batch.VisibilitySeconds, batch.NextDueAt, channel.LastHasReadyBrokerRows, markFailure, null);
                                case StorageFailure markStorage:
                                    return new OutboxFlushResult(true, totalPublished, batch.VisibilitySeconds, batch.NextDueAt, channel.LastHasReadyBrokerRows, null, markStorage);
                            }
                        }

                        if (publishError is not null)
                        {
                            ScheduleQueueFlush(databaseKey, queue, _time.GetUtcNow().ToUnixTimeMilliseconds() + 500L);
                            return new OutboxFlushResult(true, totalPublished, batch.VisibilitySeconds, batch.NextDueAt, channel.LastHasReadyBrokerRows, publishError, null);
                        }

                        if (batch.Items.Count < OutboxBatchSize)
                        {
                            Volatile.Write(ref channel.FlushedVersion, targetDirty);
                            return new OutboxFlushResult(
                                true,
                                totalPublished,
                                batch.VisibilitySeconds,
                                batch.NextDueAt,
                                true,
                                null,
                                null);
                        }
                        break;
                }
            }

            return new OutboxFlushResult(
                channel.QueueExists,
                totalPublished,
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
            _ = await EnsureConsumerAsync(channel, visibilitySeconds, forceUpdate: false, timeout.Token).ConfigureAwait(false);

            if (items.Count == 1)
            {
                var item = items[0];
                var payload = SerializeEnvelope(item.Id, item.DispatchGen);
                var msgId = MessageIdFor(channel.DatabaseKey, channel.Queue, item.Id, item.DispatchGen);
                var ack = await js.PublishAsync(
                    channel.Subject,
                    payload,
                    serializer: NatsDefaultSerializer<byte[]>.Default,
                    opts: new NatsJSPubOpts { MsgId = msgId },
                    cancellationToken: timeout.Token).ConfigureAwait(false);
                ack.EnsureSuccess();
                acks.Add(new QueueOutboxAck(item.Id, item.DispatchGen, ack.Seq));
                return (acks, null);
            }

            var tasks = new Task<QueueOutboxAck?>[items.Count];
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                tasks[i] = PublishSingleOutboxItemAsync(js, channel, item, timeout.Token);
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

            return (acks, hadFailure ? BrokerUnavailable() : null);
        }
        catch (Exception ex) when (IsTransientBrokerException(ex, cancellationToken))
        {
            InvalidateBrokerOnNotFound(channel, ex);
            LogBrokerWarning(_logger, "outbox_publish", ex.GetType().Name);
            return (acks, BrokerUnavailable());
        }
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
            var msgId = MessageIdFor(channel.DatabaseKey, channel.Queue, item.Id, item.DispatchGen);
            var ack = await js.PublishAsync(
                channel.Subject,
                payload,
                serializer: NatsDefaultSerializer<byte[]>.Default,
                opts: new NatsJSPubOpts { MsgId = msgId },
                cancellationToken: cancellationToken).ConfigureAwait(false);
            ack.EnsureSuccess();
            return new QueueOutboxAck(item.Id, item.DispatchGen, ack.Seq);
        }
        catch (Exception ex) when (IsTransientBrokerException(ex, cancellationToken))
        {
            InvalidateBrokerOnNotFound(channel, ex);
            LogBrokerWarning(_logger, "outbox_publish_item", ex.GetType().Name);
            return null;
        }
    }

    private async Task RunOutboxAndRecoveryLoopAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(200), _time, stoppingToken).ConfigureAwait(false);
            await SweepLocalDatabasesForRecoveryAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogRecoveryFailed(_logger, ex.GetType().Name);
        }

        var nextSweepAtMs = _time.GetUtcNow().ToUnixTimeMilliseconds() + (long)RecoverySweepInterval.TotalMilliseconds;
        var batch = new HashSet<(string DatabaseKey, string Queue)>();

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                batch.Clear();
                for (var i = 0; i < 4096 && _outboxWake.Reader.TryRead(out var item); i++)
                {
                    batch.Add(item);
                }

                var nowMs = _time.GetUtcNow().ToUnixTimeMilliseconds();
                CollectDueScheduledQueues(nowMs, batch, out var earliestScheduledMs);

                if (batch.Count > 0)
                {
                    foreach (var (dbKey, queue) in batch)
                    {
                        if (stoppingToken.IsCancellationRequested) { return; }
                        _ = await FlushOutboxAsync(dbKey, queue, force: false, stoppingToken).ConfigureAwait(false);
                    }
                    continue;
                }

                if (nowMs >= nextSweepAtMs)
                {
                    await SweepLocalDatabasesForRecoveryAsync(stoppingToken).ConfigureAwait(false);
                    nextSweepAtMs = _time.GetUtcNow().ToUnixTimeMilliseconds() + (long)RecoverySweepInterval.TotalMilliseconds;
                    continue;
                }

                var waitMs = Math.Max(10L, nextSweepAtMs - nowMs);
                if (earliestScheduledMs > 0)
                {
                    var untilScheduled = Math.Max(10L, earliestScheduledMs - nowMs);
                    if (untilScheduled < waitMs) { waitMs = untilScheduled; }
                }

                using var delayCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(waitMs), _time);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, delayCts.Token);
                try
                {
                    if (await _outboxWake.Reader.WaitToReadAsync(linked.Token).ConfigureAwait(false))
                    {
                        continue;
                    }
                    return;
                }
                catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
                {
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogRecoveryFailed(_logger, ex.GetType().Name);
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), _time, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    private void CollectDueScheduledQueues(long nowMs, HashSet<(string DatabaseKey, string Queue)> due, out long earliestFutureMs)
    {
        earliestFutureMs = 0;
        lock (_scheduleLock)
        {
            if (_scheduledQueues.Count == 0) { return; }
            List<(string DatabaseKey, string Queue)>? ready = null;
            foreach (var (key, dueMs) in _scheduledQueues)
            {
                if (dueMs <= nowMs)
                {
                    (ready ??= []).Add(key);
                }
                else if (earliestFutureMs == 0 || dueMs < earliestFutureMs)
                {
                    earliestFutureMs = dueMs;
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
        }
    }

    private async Task SweepLocalDatabasesForRecoveryAsync(CancellationToken cancellationToken)
    {
        if (_nats is null || _nats.ConnectionState == NatsConnectionState.Reconnecting)
        {
            return;
        }

        foreach (var (dbKey, _) in _engine.EnumerateDatabaseFiles())
        {
            if (cancellationToken.IsCancellationRequested) { return; }
            await SweepDatabaseOutboxAsync(dbKey, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task SweepDatabaseOutboxAsync(string databaseKey, CancellationToken cancellationToken)
    {
        if (!TieredStorageService.TryParseDatabaseKey(databaseKey, out var projectId, out var databaseName))
        {
            return;
        }

        var pending = await _engine.ListPendingQueueOutboxAsync(databaseKey, 64, cancellationToken).ConfigureAwait(false);
        if (pending is not QueuePendingList list || list.DueQueues.Count == 0)
        {
            return;
        }

        var lookup = await _systemStore.GetDatabaseByNameAsync(projectId, databaseName, cancellationToken).ConfigureAwait(false);
        if (lookup is not DatabaseInfo database)
        {
            return;
        }

        if (!await _authority.IsLocalAsync(database, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        for (var i = 0; i < list.DueQueues.Count; i++)
        {
            if (cancellationToken.IsCancellationRequested) { return; }
            var queue = list.DueQueues[i];
            var channel = GetOrAddChannel(databaseKey, queue);
            Interlocked.Increment(ref channel.DirtyVersion);
            _ = await FlushOutboxAsync(databaseKey, queue, force: true, cancellationToken).ConfigureAwait(false);
        }

        if (list.NextDueAt is { } nextDue && list.DueQueues.Count > 0)
        {
            var dueMs = nextDue.ToUnixTimeMilliseconds();
            for (var i = 0; i < list.DueQueues.Count; i++)
            {
                ScheduleQueueFlush(databaseKey, list.DueQueues[i], dueMs);
            }
        }
    }
}
