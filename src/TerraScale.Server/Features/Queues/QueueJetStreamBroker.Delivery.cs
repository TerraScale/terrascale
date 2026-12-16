using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using TerraScale.Engine;

namespace TerraScale.Server.Features.Queues;

public sealed partial class QueueJetStreamBroker
{
    public async ValueTask<QueueOutcome> ReceiveAsync(
        string databaseKey,
        ReceiveQueueCommand command,
        int waitMs,
        CancellationToken cancellationToken)
    {
        if (command.Limit is < 1 or > 100 || command.VisibilitySeconds is < 1 or > 3600)
        {
            return new QueueFailure(400, "validation_error", "Use a limit of 1–100 and visibility of 1–3600 seconds.");
        }

        EnsureStarted();
        var channel = GetOrAddChannel(databaseKey, command.Queue);
        Interlocked.Increment(ref channel.Receivers);
        try
        {
            return await ReceiveCoreAsync(databaseKey, command, channel, waitMs, cancellationToken).ConfigureAwait(false);
        }
        finally { Interlocked.Decrement(ref channel.Receivers); }
    }

    private async ValueTask<QueueOutcome> ReceiveCoreAsync(
        string databaseKey,
        ReceiveQueueCommand command,
        QueueChannelState channel,
        int waitMs,
        CancellationToken cancellationToken)
    {
        var started = _time.GetTimestamp();
        var budget = TimeSpan.FromMilliseconds(Math.Max(0, waitMs));
        var staleRounds = 0;
        var orphanChecked = false;
        DateTimeOffset? lastNextDue = null;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var wake = waitMs > 0 ? channel.WakeTask : Task.CompletedTask;
            var pending = FlushOutboxAsync(databaseKey, command.Queue, cancellationToken);
            OutboxFlushResult flush;
            var overlapConsumer = Interlocked.Exchange(ref channel.Publishing, null)
                ?? (!pending.IsCompleted && channel.Consumer is { } readyConsumer
                    && channel.AckWait == ComputeAckWait(channel.LastVisibilitySeconds)
                    ? readyConsumer : null);
            if (!pending.IsCompleted && command.Limit == 1 && Volatile.Read(ref channel.Receivers) == 1
                && overlapConsumer is not null)
            {
                var transfer = await PullDuringHandoffAsync(channel, overlapConsumer, pending, waitMs, cancellationToken).ConfigureAwait(false);
                flush = transfer.Flush;
                if (transfer.Message is { } message)
                {
                    var claim = await ClaimPulledAsync(databaseKey, command.Queue, channel, [message], command.VisibilitySeconds, command.RawBodyOnly, cancellationToken).ConfigureAwait(false);
                    if (claim.Outcome is { } result) { return result; }
                }
            }
            else
            {
                flush = await pending.ConfigureAwait(false);
            }
            if (flush.Failure is { } flushFailure)
            {
                return flushFailure;
            }
            if (flush.StorageFailure is { } flushStorage)
            {
                return flushStorage;
            }

            lastNextDue = flush.NextDueAt;
            if (!flush.QueueExists)
            {
                if (waitMs <= 0)
                {
                    return new QueueReceived([]);
                }
                var remMissing = budget - _time.GetElapsedTime(started);
                if (remMissing <= TimeSpan.Zero)
                {
                    return new QueueReceived([]);
                }
                await WaitChannelWakeAsync(wake, remMissing, cancellationToken).ConfigureAwait(false);
                continue;
            }

            if (_nats is null || _nats.ConnectionState == NatsConnectionState.Reconnecting)
            {
                return BrokerUnavailable();
            }

            INatsJSConsumer consumer;
            try
            {
                using var ensureTimeout = CreateBrokerTimeout(cancellationToken);
                consumer = await EnsureConsumerAsync(channel, flush.VisibilitySeconds, forceUpdate: false, ensureTimeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsTransientBrokerException(ex, cancellationToken))
            {
                InvalidateBrokerOnNotFound(channel, ex);
                LogBrokerWarning(_logger, "ensure_consumer", ex.GetType().Name);
                return BrokerUnavailable();
            }

            List<BrokerMessage> pulled;
            try
            {
                pulled = await FetchNoWaitBatchAsync(channel, consumer, command.Limit, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsTransientBrokerException(ex, cancellationToken))
            {
                InvalidateBrokerOnNotFound(channel, ex);
                LogBrokerWarning(_logger, "fetch_nowait", ex.GetType().Name);
                return BrokerUnavailable();
            }

            if (pulled.Count == 0 && !orphanChecked && flush.HasReadyBrokerRows && !HasLiveInFlightForQueue(databaseKey, command.Queue))
            {
                orphanChecked = true;
                var recovery = await CheckEmptyPullAsync(databaseKey, command.Queue, channel, consumer, cancellationToken).ConfigureAwait(false);
                if (recovery.Outcome is { } failure) { return failure; }
                if (recovery.MadeProgress)
                {
                    continue;
                }
            }

            if (pulled.Count > 0)
            {
                var step = await ClaimPulledAsync(databaseKey, command.Queue, channel, pulled, command.VisibilitySeconds, command.RawBodyOnly, cancellationToken).ConfigureAwait(false);
                if (step.Outcome is { } stepOutcome)
                {
                    return stepOutcome;
                }
                lastNextDue = step.NextDueAt ?? lastNextDue;
                if (step.MadeProgress && staleRounds < MaxStalePullRounds)
                {
                    staleRounds++;
                    continue;
                }
            }

            if (waitMs <= 0)
            {
                return new QueueReceived([], lastNextDue);
            }

            var remaining = budget - _time.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
            {
                return new QueueReceived([], lastNextDue);
            }

            var slice = remaining < MaxNextWaitSlice ? remaining : MaxNextWaitSlice;
            if (lastNextDue is { } due)
            {
                var untilDue = due - _time.GetUtcNow();
                var dueWait = untilDue > TimeSpan.Zero ? untilDue + TimeSpan.FromMilliseconds(15) : TimeSpan.FromMilliseconds(100);
                if (dueWait < slice) { slice = dueWait; }
            }

            if (slice <= TimeSpan.FromSeconds(1))
            {
                await WaitChannelWakeAsync(wake, TimeSpan.FromMilliseconds(Math.Min(100, slice.TotalMilliseconds)), cancellationToken).ConfigureAwait(false);
                continue;
            }

            BrokerMessage? nextMsg;
            try
            {
                nextMsg = await WaitNextMessageAsync(channel, consumer, slice, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsTransientBrokerException(ex, cancellationToken))
            {
                InvalidateBrokerOnNotFound(channel, ex);
                LogBrokerWarning(_logger, "next_wait", ex.GetType().Name);
                return BrokerUnavailable();
            }

            if (nextMsg is null)
            {
                continue;
            }

            List<BrokerMessage> waitedBatch = [nextMsg.Value];
            if (command.Limit > 1)
            {
                try
                {
                    var extra = await FetchNoWaitBatchAsync(channel, consumer, command.Limit - 1, cancellationToken).ConfigureAwait(false);
                    if (extra.Count > 0)
                    {
                        waitedBatch.AddRange(extra);
                    }
                }
                catch (Exception ex) when (IsTransientBrokerException(ex, cancellationToken))
                {
                    LogBrokerWarning(_logger, "fetch_extra", ex.GetType().Name);
                }
            }

            var waitedStep = await ClaimPulledAsync(databaseKey, command.Queue, channel, waitedBatch, command.VisibilitySeconds, command.RawBodyOnly, cancellationToken).ConfigureAwait(false);
            if (waitedStep.Outcome is { } waitedOutcome)
            {
                return waitedOutcome;
            }
            lastNextDue = waitedStep.NextDueAt ?? lastNextDue;
            if (waitedStep.MadeProgress && staleRounds < MaxStalePullRounds)
            {
                staleRounds++;
            }
        }
    }

    public async ValueTask<QueueOutcome> SettleAsync(string databaseKey, SettleQueueCommand command, CancellationToken cancellationToken)
    {
        EnsureStarted();
        var key = new InFlightKey(databaseKey, command.Queue, command.Id, command.Lease);
        var hasActiveHandle = _inFlight.ContainsKey(key);
        var settledOutcome = await _engine.SettleQueueBrokerAsync(databaseKey, command, hasActiveHandle, cancellationToken).ConfigureAwait(false);

        return settledOutcome switch
        {
            QueueFailure failure => failure,
            StorageFailure storage => storage,
            QueueBrokerSettled settled => await FinishSettlementAsync(databaseKey, command, key, settled, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<QueueOutcome> FinishSettlementAsync(
        string databaseKey,
        SettleQueueCommand command,
        InFlightKey key,
        QueueBrokerSettled settled,
        CancellationToken cancellationToken)
    {
        await ApplyBrokerSettlementAsync(databaseKey, command, key, settled, cancellationToken).ConfigureAwait(false);
        return new QueueMutation(settled.Id, settled.ExpiresAt);
    }

    private async Task ApplyBrokerSettlementAsync(
        string databaseKey,
        SettleQueueCommand command,
        InFlightKey key,
        QueueBrokerSettled settled,
        CancellationToken cancellationToken)
    {
        if (command.Action == "extend")
        {
            if (settled.ExpiresAt is { } expires && _inFlight.TryGetValue(key, out var delivery))
            {
                delivery.Extend(expires.ToUnixTimeMilliseconds(), _time.GetUtcNow().ToUnixTimeMilliseconds());
                await SafeAckProgressAsync(delivery.Message, cancellationToken).ConfigureAwait(false);
            }
            return;
        }

        if (settled.UnblockedLane || settled.RequeuedOutbox)
        {
            NotifyOutbox(databaseKey, command.Queue);
        }
        var retire = command.Action == "ack" || settled.DeadLettered || settled.RequeuedOutbox;
        if (_inFlight.TryRemove(key, out var active))
        {
            if (retire)
            {
                await SafeAckAsync(active.Message, doubleAck: true, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await SafeNakAsync(active.Message, settled.RetryDelayMs, cancellationToken).ConfigureAwait(false);
            }
        }
        else if (retire && settled.BrokerSeq > 0)
        {
            await TryDeleteStreamMessageAsync(key, settled, cancellationToken).ConfigureAwait(false);
        }
    }

    private readonly record struct ClaimStepResult(QueueOutcome? Outcome, DateTimeOffset? NextDueAt, bool MadeProgress);

    private async Task<ClaimStepResult> ClaimPulledAsync(
        string databaseKey,
        string queue,
        QueueChannelState channel,
        List<BrokerMessage> pulled,
        int? visibilitySeconds,
        bool rawBodyOnly,
        CancellationToken cancellationToken)
    {
        List<QueueBrokerCandidate> candidates = new(pulled.Count);
        List<BrokerMessage> validMessages = new(pulled.Count);
        var discardedMalformed = false;

        for (var i = 0; i < pulled.Count; i++)
        {
            var msg = pulled[i];
            if (!TryDeserializeEnvelope(msg.Data, out var envelope))
            {
                await SafeAckAsync(msg, doubleAck: false, CancellationToken.None).ConfigureAwait(false);
                discardedMalformed = true;
                continue;
            }
            candidates.Add(new QueueBrokerCandidate(envelope.Id, envelope.DispatchGen, msg.StreamSeq));
            validMessages.Add(msg);
        }

        if (candidates.Count == 0)
        {
            return new ClaimStepResult(null, null, discardedMalformed);
        }

        QueueBrokerClaimOutcome claimOutcome;
        try
        {
            claimOutcome = await _engine.ClaimQueueBrokerMessagesAsync(databaseKey, queue, candidates, visibilitySeconds, rawBodyOnly, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await ReleaseAllPulledAsync(validMessages).ConfigureAwait(false);
            throw;
        }

        return claimOutcome switch
        {
            QueueFailure failure => await FailClaimAsync(validMessages, failure).ConfigureAwait(false),
            StorageFailure storage => await FailClaimAsync(validMessages, storage).ConfigureAwait(false),
            QueueBrokerClaimResult claim => await ApplyClaimDecisionsAsync(databaseKey, queue, channel, candidates, validMessages, claim, discardedMalformed).ConfigureAwait(false),
        };
    }

    private async Task<ClaimStepResult> FailClaimAsync(List<BrokerMessage> messages, QueueOutcome outcome)
    {
        await ReleaseAllPulledAsync(messages).ConfigureAwait(false);
        return new ClaimStepResult(outcome, null, false);
    }

    private async Task<ClaimStepResult> ApplyClaimDecisionsAsync(
        string databaseKey,
        string queue,
        QueueChannelState channel,
        List<QueueBrokerCandidate> candidates,
        List<BrokerMessage> validMessages,
        QueueBrokerClaimResult claim,
        bool discardedMalformed)
    {
        var nowMs = _time.GetUtcNow().ToUnixTimeMilliseconds();
        var ackWait = channel.AckWait > TimeSpan.Zero ? channel.AckWait : ComputeAckWait(claim.QueueVisibilitySeconds);
        var madeProgress = discardedMalformed;

        for (var i = 0; i < claim.Decisions.Count; i++)
        {
            var decision = claim.Decisions[i];
            var candidate = candidates[i];
            var msg = validMessages[i];
            switch (decision.Action)
            {
                case QueueBrokerAction.Claimed:
                    channel.CancelHandedOff(candidate.Id, candidate.DispatchGen);
                    var delivery = decision.Delivery!;
                    var key = new InFlightKey(databaseKey, queue, delivery.Id, delivery.Lease);
                    _inFlight[key] = new InFlightDelivery(msg, delivery.ExpiresAt.ToUnixTimeMilliseconds(), ackWait, nowMs);
                    break;
                case QueueBrokerAction.DiscardAck:
                    channel.CancelHandedOff(candidate.Id, candidate.DispatchGen);
                    madeProgress = true;
                    await SafeAckAsync(msg, doubleAck: false, CancellationToken.None).ConfigureAwait(false);
                    break;
                case QueueBrokerAction.DeadLetterAck:
                    channel.CancelHandedOff(candidate.Id, candidate.DispatchGen);
                    madeProgress = true;
                    await SafeAckAsync(msg, doubleAck: true, CancellationToken.None).ConfigureAwait(false);
                    break;
                case QueueBrokerAction.DeferNak:
                    await SafeNakAsync(msg, decision.DelayMs, CancellationToken.None).ConfigureAwait(false);
                    break;
                case QueueBrokerAction.ReleaseNak:
                    await SafeNakAsync(msg, 0L, CancellationToken.None).ConfigureAwait(false);
                    break;
            }
        }

        if (claim.DeadLetteredAny)
        {
            NotifyOutbox(databaseKey, queue);
        }

        if (claim.Deliveries.Count > 0)
        {
            return new ClaimStepResult(new QueueReceived(claim.Deliveries), null, true);
        }

        return new ClaimStepResult(null, claim.NextDueAt, madeProgress);
    }

    private async ValueTask<(OutboxFlushResult Flush, BrokerMessage? Message)> PullDuringHandoffAsync(
        QueueChannelState channel,
        INatsJSConsumer consumer,
        ValueTask<OutboxFlushResult> pending,
        int waitMs,
        CancellationToken cancellationToken)
    {
        using var pullCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pull = PullSingleDirectAsync(channel, consumer, TimeSpan.FromSeconds(1), pullCts.Token).AsTask();
        var flushed = false;
        try
        {
            var flush = await pending.ConfigureAwait(false);
            flushed = flush.Failure is null && flush.StorageFailure is null && flush.QueueExists && (flush.HasReadyBrokerRows || waitMs > 0);
            if (!flushed)
            {
                await pullCts.CancelAsync().ConfigureAwait(false);
                return (flush, null);
            }
            try
            {
                return (flush, await pull.ConfigureAwait(false));
            }
            catch (Exception ex) when (IsTransientBrokerException(ex, cancellationToken))
            {
                InvalidateBrokerOnNotFound(channel, ex);
                LogBrokerWarning(_logger, "handoff_pull", ex.GetType().Name);
                return (flush with { Failure = BrokerUnavailable() }, null);
            }
        }
        finally
        {
            if (!flushed)
            {
                try
                {
                    if (await pull.ConfigureAwait(false) is { } unused)
                    {
                        await SafeNakAsync(unused, 0L, CancellationToken.None).ConfigureAwait(false);
                    }
                }
                catch (Exception ex) when (ex is OperationCanceledException || IsTransientBrokerException(ex, cancellationToken))
                {
                    if (!pullCts.IsCancellationRequested || cancellationToken.IsCancellationRequested)
                    {
                        LogBrokerWarning(_logger, "handoff_release", ex.GetType().Name);
                    }
                }
            }
        }
    }

    private async Task<List<BrokerMessage>> FetchNoWaitBatchAsync(
        QueueChannelState channel,
        INatsJSConsumer consumer,
        int maxMsgs,
        CancellationToken cancellationToken)
    {
        if (maxMsgs == 1)
        {
            using var singleTimeout = CreateBrokerTimeout(cancellationToken);
            var single = await PullSingleDirectAsync(channel, consumer, null, singleTimeout.Token).ConfigureAwait(false);
            return single is { } msg ? [msg] : [];
        }

        List<BrokerMessage> pulled = [];
        using var timeout = CreateBrokerTimeout(cancellationToken);
        var opts = new NatsJSFetchOpts { MaxMsgs = maxMsgs };
        await foreach (var msg in consumer.FetchNoWaitAsync<byte[]>(
            opts: opts,
            serializer: NatsDefaultSerializer<byte[]>.Default,
            cancellationToken: timeout.Token).ConfigureAwait(false))
        {
            pulled.Add(new BrokerMessage(msg.Data ?? [], msg.ReplyTo, msg.Metadata?.Sequence.Stream ?? 0UL, msg));
        }
        return pulled;
    }

    private ValueTask<BrokerMessage?> WaitNextMessageAsync(
        QueueChannelState channel,
        INatsJSConsumer consumer,
        TimeSpan expires,
        CancellationToken cancellationToken) =>
        PullSingleDirectAsync(channel, consumer, expires, cancellationToken);

    private async Task<ClaimStepResult> CheckEmptyPullAsync(
        string databaseKey,
        string queue,
        QueueChannelState channel,
        INatsJSConsumer consumer,
        CancellationToken cancellationToken)
    {
        await channel.OutboxGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var probe = await _engine.QueueAsync(databaseKey, new ReceiveQueueCommand(queue) { WaitOnly = true }, cancellationToken).ConfigureAwait(false);
            if (probe is QueueReceived next && (next.NextDueAt is null || next.NextDueAt > _time.GetUtcNow()))
            {
                return new ClaimStepResult(null, next.NextDueAt, false);
            }
            using var timeout = CreateBrokerTimeout(cancellationToken);
            await consumer.RefreshAsync(timeout.Token).ConfigureAwait(false);
            if (consumer.Info.NumPending > 0) { return new ClaimStepResult(null, null, true); }
            if (consumer.Info.NumAckPending > 0) { return default; }

            var js = await EnsureStreamAsync(timeout.Token).ConfigureAwait(false);
            var request = new StreamInfoRequest { SubjectsFilter = channel.Subject };
            var stream = await js.GetStreamAsync(StreamName, request, timeout.Token).ConfigureAwait(false);
            if (stream.Info.State.Subjects is { } subjects && subjects.TryGetValue(channel.Subject, out var count) && count > 0)
            {
                return new ClaimStepResult(null, null, true);
            }

            var marked = await FlushPendingHandedOffAsync(databaseKey, queue, channel, CancellationToken.None).ConfigureAwait(false);
            if (marked is QueueFailure markFailure) { return new ClaimStepResult(markFailure, null, false); }
            if (marked is StorageFailure markStorage) { return new ClaimStepResult(markStorage, null, false); }

            var recoverOutcome = await _engine.RecoverOrphanedQueueBrokerRowsAsync(databaseKey, queue, cancellationToken).ConfigureAwait(false);
            return recoverOutcome switch
            {
                QueueBrokerRecovered recovered when recovered.Requeued > 0 || recovered.DeadLetteredAny => MarkOrphansRecovered(channel, queue, recovered.Requeued),
                QueueBrokerRecovered => default,
                QueueFailure failure => new ClaimStepResult(failure, null, false),
                StorageFailure storage => new ClaimStepResult(storage, null, false),
            };
        }
        catch (Exception ex) when (IsTransientBrokerException(ex, cancellationToken))
        {
            InvalidateBrokerOnNotFound(channel, ex);
            LogBrokerWarning(_logger, "orphan_refresh", ex.GetType().Name);
            return new ClaimStepResult(BrokerUnavailable(), null, false);
        }
        finally
        {
            channel.OutboxGate.Release();
        }
    }

    private ClaimStepResult MarkOrphansRecovered(QueueChannelState channel, string queue, int requeued)
    {
        if (requeued > 0)
        {
            LogOrphansRecovered(_logger, requeued, queue);
        }
        Interlocked.Increment(ref channel.DirtyVersion);
        channel.MarkNeedsDbScan();
        channel.Initialized = false;
        return new ClaimStepResult(null, null, true);
    }

    private bool HasLiveInFlightForQueue(string databaseKey, string queue)
    {
        var nowMs = _time.GetUtcNow().ToUnixTimeMilliseconds();
        foreach (var (key, delivery) in _inFlight)
        {
            if (string.Equals(key.DatabaseKey, databaseKey, StringComparison.Ordinal)
                && string.Equals(key.Queue, queue, StringComparison.Ordinal)
                && delivery.ExpiresAtMs > nowMs)
            {
                return true;
            }
        }
        return false;
    }

    private async Task RunLeaseKeeperLoopAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(LeaseKeeperInterval, _time);
        while (true)
        {
            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
                {
                    return;
                }
                foreach (var (chanKey, chan) in _channels)
                {
                    if (stoppingToken.IsCancellationRequested) { return; }
                    if (chan.PendingHandedOffCount > 0 && Volatile.Read(ref chan.Receivers) == 0)
                    {
                        _ = await FlushPendingHandedOffAsync(chanKey.DatabaseKey, chanKey.Queue, chan, stoppingToken).ConfigureAwait(false);
                    }
                }
                if (_inFlight.IsEmpty)
                {
                    continue;
                }

                var nowMs = _time.GetUtcNow().ToUnixTimeMilliseconds();
                foreach (var (key, delivery) in _inFlight)
                {
                    if (stoppingToken.IsCancellationRequested)
                    {
                        return;
                    }
                    if (nowMs >= delivery.ExpiresAtMs)
                    {
                        if (_inFlight.TryRemove(key, out var expired))
                        {
                            await SafeNakAsync(expired.Message, 0L, stoppingToken).ConfigureAwait(false);
                            if (_channels.TryGetValue((key.DatabaseKey, key.Queue), out var expiredChannel))
                            {
                                expiredChannel.PulseWake();
                            }
                        }
                    }
                    else if (nowMs >= delivery.NextHeartbeatMs)
                    {
                        delivery.ScheduleNextHeartbeat(nowMs);
                        await SafeAckProgressAsync(delivery.Message, stoppingToken).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogBrokerWarning(_logger, "lease_keeper", ex.GetType().Name);
            }
        }
    }

    private async Task WaitChannelWakeAsync(Task wake, TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            await wake.WaitAsync(timeout, _time, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }
    }

    private async Task ReleaseAllPulledAsync(List<BrokerMessage> messages)
    {
        for (var i = 0; i < messages.Count; i++)
        {
            await SafeNakAsync(messages[i], 0L, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task TryDeleteStreamMessageAsync(InFlightKey key, QueueBrokerSettled settled, CancellationToken cancellationToken)
    {
        var seq = settled.BrokerSeq;
        if (seq == 0 || _nats is null || _nats.ConnectionState == NatsConnectionState.Reconnecting)
        {
            return;
        }
        try
        {
            using var timeout = CreateBrokerTimeout(cancellationToken);
            var js = await EnsureStreamAsync(timeout.Token).ConfigureAwait(false);
            var stream = await js.GetStreamAsync(StreamName, cancellationToken: timeout.Token).ConfigureAwait(false);
            var stored = (await stream.GetAsync(new StreamMsgGetRequest { Seq = seq }, timeout.Token).ConfigureAwait(false)).Message;
            if (stored.Seq != seq || stored.Subject != GetOrAddChannel(key.DatabaseKey, key.Queue).Subject
                || !TryDeserializeEnvelope(stored.Data.Span, out var envelope)
                || envelope.Id != key.Id || envelope.DispatchGen != settled.DispatchGen)
            {
                return;
            }
            _ = await stream.DeleteMessageAsync(new StreamMsgDeleteRequest { Seq = seq }, timeout.Token).ConfigureAwait(false);
        }
        catch (NatsJSApiException ex) when (ex.Error.Code == 404)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogBrokerWarning(_logger, "delete_msg", ex.GetType().Name);
        }
    }

    private void InvalidateBrokerOnNotFound(QueueChannelState channel, Exception ex)
    {
        if (ex is NatsJSApiException { Error.Code: 404 } or NatsNoReplyException or NatsNoRespondersException or NatsJSException)
        {
            channel.Consumer = null;
            _streamReady = false;
        }
    }
}
