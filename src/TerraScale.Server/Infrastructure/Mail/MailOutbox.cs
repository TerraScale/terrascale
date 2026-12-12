using System.Threading.Channels;
using TerraScale.Engine;
using TerraScale.Server.Features.Replication;

namespace TerraScale.Server.Infrastructure.Mail;

public sealed partial class MailOutbox : BackgroundService
{
    public const int MaxBatch = 128;

    public const int Capacity = 4096;

    public const int BulkLimit = 768;

    public const int PruneBatch = 500;

    public const int MaxPruneBatchesPerPass = 20;

    public static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    public static readonly TimeSpan RetentionPeriod = TimeSpan.FromDays(7);

    public static readonly TimeSpan PruneInterval = TimeSpan.FromHours(1);

    public static readonly TimeSpan TakeoverGrace = TimeSpan.FromMinutes(2);

    public static readonly TimeSpan StartupSyncWait = TimeSpan.FromSeconds(15);

    public static readonly TimeSpan RetryAfterCap = TimeSpan.FromHours(1);

    public static readonly TimeSpan DrainBudget = TimeSpan.FromSeconds(5);

    public static readonly TimeSpan CountsRefreshInterval = TimeSpan.FromSeconds(30);

    private const string QueueUnavailableReason = "The email queue is temporarily unavailable. Retry shortly.";

    private static readonly int[] RetryScheduleSeconds = [10, 30, 120, 600, 1800, 7200, 21600, 43200];

    private readonly MailOutboxStore _store;
    private readonly IMailTransport _transport;
    private readonly MailConfig _config;
    private readonly DocumentEngine _engine;
    private readonly PeerDiscovery _peers;
    private readonly TimeProvider _time;
    private readonly DateTimeOffset _startedAt;
    private readonly ILogger<MailOutbox> _logger;
    private readonly SemaphoreSlim _concurrency;
    private readonly CancellationTokenSource _deliveryCancellation = new();
    private readonly Channel<bool> _wakeup = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true,
        SingleWriter = false,
    });
    private readonly Lock _inFlightGate = new();
    private readonly HashSet<string> _inFlight = new(StringComparer.Ordinal);
    private readonly HashSet<Task> _dispatches = [];
    private int _closed;
    private DateTimeOffset _nextPruneAt = DateTimeOffset.MinValue;
    private DateTimeOffset _nextCountsRefreshAt = DateTimeOffset.MinValue;

    public MailOutbox(
        MailOutboxStore store,
        IMailTransport transport,
        MailConfig config,
        DocumentEngine engine,
        PeerDiscovery peers,
        TimeProvider timeProvider,
        ILogger<MailOutbox> logger)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(peers);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        _store = store;
        _transport = transport;
        _config = config;
        _engine = engine;
        _peers = peers;
        _time = timeProvider;
        _startedAt = timeProvider.GetUtcNow();
        _logger = logger;
        _concurrency = new SemaphoreSlim(config.MaxConcurrency, config.MaxConcurrency);
    }

    public bool IsConfigured => _transport.IsConfigured;

    public TimeSpan LeaseDuration => _config.StepTimeout + _config.StepTimeout + TimeSpan.FromSeconds(30);

    public int PendingCount => _store.CachedCounts.Pending;

    public int RetryingCount => _store.CachedCounts.Retrying;

    public int FailedCount => _store.CachedCounts.Failed;

    public int InFlightCount
    {
        get
        {
            lock (_inFlightGate)
            {
                return _inFlight.Count;
            }
        }
    }

    public int PendingDispatchCount
    {
        get
        {
            lock (_inFlightGate)
            {
                return _dispatches.Count;
            }
        }
    }

    public void Nudge() => _wakeup.Writer.TryWrite(true);

    public async ValueTask<MailEnqueueOutcome> EnqueueAsync(OutgoingMail mail, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(mail);
        if (!IsConfigured)
        {
            return new MailQueueUnavailable("Email delivery is not configured.");
        }

        if (Volatile.Read(ref _closed) != 0)
        {
            LogQueueClosed(_logger);
            return new MailQueueUnavailable("Mail outbox is closed for shutdown.");
        }

        var counts = _store.CachedCounts;
        var open = counts.Pending + counts.Retrying;
        if (open >= Capacity)
        {
            LogQueueBackpressure(_logger, Capacity);
            return new MailQueueUnavailable("Mail queue backlog limit reached.");
        }

        if (mail.Priority == MailPriority.Bulk && open >= BulkLimit)
        {
            LogBulkBackpressure(_logger, BulkLimit);
            return new MailQueueUnavailable("Bulk mail backlog limit reached.");
        }

        var inserted = await _store.InsertAsync(mail, _engine.NodeId, _config.MaxAttempts, cancellationToken);
        return inserted switch
        {
            MailOutboxRecord record => OnEnqueued(record.Id),
            MailOutboxStorageFailure failure => OnEnqueueFailed(failure),
        };
    }

    public bool CanTake(MailOutboxRecord record, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (!IsConfigured || !MailOutboxStatus.IsOpen(record.Status))
        {
            return false;
        }

        var due = record.DueAt ?? record.CreatedAt;
        if (due > now || !IsReadableHere(record) || (due <= now - TakeoverGrace && !HasSettledSinceStart(now)))
        {
            return false;
        }

        var self = _engine.NodeId;
        if (record.LeaseUntil is { } leaseUntil && leaseUntil > now)
        {
            return false;
        }

        return string.Equals(record.OriginNode, self, StringComparison.Ordinal) || MayTakeOver(record, due, now);
    }

    public TimeSpan BackoffFor(int attempt)
    {
        var index = Math.Clamp(attempt - 1, 0, RetryScheduleSeconds.Length - 1);
        var jitter = 0.8 + (Random.Shared.NextDouble() * 0.4);
        var seconds = RetryScheduleSeconds[index] * jitter;
        return TimeSpan.FromSeconds(Math.Max(1, seconds));
    }

    public async ValueTask<MailOutboxPruneOutcome> PruneExpiredAsync(CancellationToken cancellationToken)
    {
        var cutoff = _time.GetUtcNow() - RetentionPeriod;
        switch (await _store.PruneForeignSealedAsync(cutoff, PruneBatch, cancellationToken))
        {
            case int dropped when dropped > 0:
                LogForeignSealedDropped(_logger, dropped);
                break;
            case int:
                break;
            case MailOutboxStorageFailure failure:
                return failure;
        }

        var total = 0;
        for (var batch = 0; batch < MaxPruneBatchesPerPass; batch++)
        {
            var pruned = await _store.PruneExpiredAsync(cutoff, PruneBatch, cancellationToken);
            var removed = pruned switch
            {
                int count => count,
                MailOutboxStorageFailure => -1,
            };
            if (removed < 0)
            {
                return pruned;
            }

            total += removed;
            if (removed < PruneBatch)
            {
                break;
            }
        }

        if (total > 0)
        {
            LogPruned(_logger, total);
        }

        return total;
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        Volatile.Write(ref _closed, 1);
        await base.StopAsync(cancellationToken);
        Task[] pending;
        lock (_inFlightGate)
        {
            pending = [.. _dispatches];
        }

        if (pending.Length == 0)
        {
            return;
        }

        LogDraining(_logger, pending.Length);
        using var budget = new CancellationTokenSource(DrainBudget, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);
        try
        {
            await Task.WhenAll(pending).WaitAsync(linked.Token);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            LogDrainIncomplete(_logger, PendingDispatchCount);
            await _deliveryCancellation.CancelAsync();
        }
    }

    public override void Dispose()
    {
        bool idle;
        lock (_inFlightGate)
        {
            idle = _dispatches.Count == 0;
        }

        _deliveryCancellation.Cancel();
        if (idle)
        {
            _concurrency.Dispose();
            _deliveryCancellation.Dispose();
        }

        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!IsConfigured)
        {
            LogSkipped(_logger, _engine.NodeId);
            return;
        }

        LogStarted(_logger, _engine.NodeId, _config.MaxConcurrency, _transport.Name);

        Task<bool>? wake = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PumpAsync(stoppingToken);
                await PruneIfDueAsync(stoppingToken);
                await RefreshCountsIfDueAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogPumpFailed(_logger, ex);
            }

            wake ??= _wakeup.Reader.WaitToReadAsync(stoppingToken).AsTask();
            using var delayCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            var delay = Task.Delay(PollInterval, _time, delayCancellation.Token);
            var completed = await Task.WhenAny(wake, delay);
            if (ReferenceEquals(completed, wake))
            {
                wake = null;
                while (_wakeup.Reader.TryRead(out _))
                {
                }
            }

            await delayCancellation.CancelAsync();
        }
    }

    private async Task PumpAsync(CancellationToken stoppingToken)
    {
        var now = _time.GetUtcNow();
        var due = await _store.ListDueAsync(now, _engine.NodeId, now - TakeoverGrace, MaxBatch, stoppingToken);
        var records = due switch
        {
            IReadOnlyList<MailOutboxRecord> list => list,
            MailOutboxStorageFailure failure => LogListFailure(failure),
        };
        foreach (var record in records)
        {
            if (!CanTake(record, now) || !TryBeginFlight(record.Id))
            {
                continue;
            }

            if (!_concurrency.Wait(0, stoppingToken))
            {
                EndFlight(record.Id);
                break;
            }

            var token = _deliveryCancellation.Token;
            Track(Task.Run(() => RunAsync(record, token), CancellationToken.None));
        }
    }

    private async Task RunAsync(MailOutboxRecord record, CancellationToken cancellationToken)
    {
        try
        {
            await DispatchAsync(record, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogCrashed(_logger, ex, record.Id);
        }
        finally
        {
            _concurrency.Release();
            EndFlight(record.Id);
            Nudge();
        }
    }

    private async ValueTask DispatchAsync(MailOutboxRecord candidate, CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        if (!CanTake(candidate, now))
        {
            return;
        }

        var claimed = await _store.TryAcquireLeaseAsync(
            candidate.Id,
            _engine.NodeId,
            now + LeaseDuration,
            now,
            cancellationToken);
        switch (claimed)
        {
            case MailOutboxRecord leased:
                await AttemptAsync(leased, cancellationToken);
                break;
            case MailOutboxLeaseConflict:
                break;
            case MailOutboxNotFound:
                break;
            case MailOutboxStorageFailure failure:
                LogStorageFailed(_logger, failure.Message);
                break;
        }
    }

    private async ValueTask AttemptAsync(MailOutboxRecord record, CancellationToken cancellationToken)
    {
        switch (_store.Open(record))
        {
            case OpenedMailBody opened:
                await SendOpenedAsync(record, opened, cancellationToken);
                break;
            case MailUnopenable unopenable:
                await FailUnopenableAsync(record, unopenable.Reason);
                break;
        }
    }

    private async ValueTask SendOpenedAsync(MailOutboxRecord record, OpenedMailBody opened, CancellationToken cancellationToken)
    {
        var mail = new OutgoingMail(
            record.Recipient,
            record.Subject,
            opened.Text,
            opened.Html,
            record.Priority,
            record.IdempotencyKey ?? record.Id,
            opened.ExpiresAt);
        var attempt = record.AttemptCount + 1;
        MailSendOutcome outcome;
        try
        {
            outcome = await _transport.SendAsync(mail, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogCrashed(_logger, ex, record.Id);
            outcome = new MailTransientFailure($"{_transport.Name} crashed {ex.GetType().Name}");
        }

        var now = _time.GetUtcNow();
        var updated = outcome switch
        {
            MailSent sent => await HandleSentAsync(record, attempt, sent, now),
            MailDisabled disabled => await HandleDisabledAsync(record, attempt, disabled, now, opened.ExpiresAt),
            MailRejected rejected => await HandleRejectedAsync(record, attempt, rejected),
            MailAcceptanceUnconfirmed uncertain => await HandleUnconfirmedAsync(record, attempt, uncertain),
            MailTransientFailure transient => await HandleTransientFailureAsync(record, attempt, transient, now, opened.ExpiresAt),
        };
        var failure = updated switch
        {
            MailOutboxRecord => null,
            MailOutboxNotFound => null,
            MailOutboxLeaseConflict => null,
            MailOutboxStorageFailure storage => storage.Message,
        };
        if (failure is not null)
        {
            LogStorageFailed(_logger, failure);
        }
    }

    private async ValueTask<MailOutboxLeaseOutcome> HandleSentAsync(
        MailOutboxRecord record,
        int attempt,
        MailSent sent,
        DateTimeOffset now)
    {
        var updated = await _store.MarkSentAsync(record, attempt, sent.Provider, now, CancellationToken.None);
        if (updated is MailOutboxRecord)
        {
            LogSent(_logger, record.Id, sent.Provider, attempt);
        }
        else
        {
            LogSentUnrecorded(_logger, record.Id, sent.Provider, attempt);
        }

        return updated;
    }

    private async ValueTask<MailOutboxLeaseOutcome> HandleDisabledAsync(
        MailOutboxRecord record,
        int attempt,
        MailDisabled disabled,
        DateTimeOffset now,
        DateTimeOffset? expiresAt)
    {
        var delay = BackoffFor(attempt);
        if (expiresAt is { } deadline && now + delay >= deadline)
        {
            return await HandleRejectedAsync(record, record.AttemptCount, new MailRejected("Email would expire before the next attempt."));
        }

        var released = await _store.MarkRetryAsync(record, record.AttemptCount, now + delay, disabled.Reason, CancellationToken.None);
        if (released is MailOutboxRecord)
        {
            LogDisabled(_logger, record.Id, Math.Round(delay.TotalSeconds, 1));
        }
        return released;
    }

    private async ValueTask<MailOutboxLeaseOutcome> HandleRejectedAsync(
        MailOutboxRecord record,
        int attempt,
        MailRejected rejected)
    {
        var updated = await _store.MarkFailedAsync(record, attempt, rejected.Reason, CancellationToken.None);
        LogRejected(_logger, record.Id, rejected.ProviderSide, rejected.Reason);
        return updated;
    }

    private async ValueTask<MailOutboxLeaseOutcome> HandleUnconfirmedAsync(
        MailOutboxRecord record,
        int attempt,
        MailAcceptanceUnconfirmed uncertain)
    {
        LogUnconfirmed(_logger, record.Id, uncertain.Reason);
        return await _store.MarkFailedAsync(record, attempt, uncertain.Reason, CancellationToken.None);
    }

    private async ValueTask<MailOutboxLeaseOutcome> HandleTransientFailureAsync(
        MailOutboxRecord record,
        int attempt,
        MailTransientFailure transient,
        DateTimeOffset now,
        DateTimeOffset? expiresAt)
    {
        var maxAttempts = record.MaxAttempts > 0 ? record.MaxAttempts : _config.MaxAttempts;
        if (attempt >= maxAttempts)
        {
            var failed = await _store.MarkFailedAsync(record, attempt, transient.Reason, CancellationToken.None);
            LogExhausted(_logger, record.Id, attempt, maxAttempts, transient.Reason);
            return failed;
        }

        var delay = transient.RetryAfter is { } hinted && hinted > TimeSpan.Zero
            ? TimeSpan.FromTicks(Math.Min(hinted.Ticks, RetryAfterCap.Ticks))
            : BackoffFor(attempt);
        var nextAttemptAt = now + delay;
        if (expiresAt is { } deadline && nextAttemptAt >= deadline)
        {
            return await HandleRejectedAsync(record, attempt, new MailRejected("Email would expire before the next attempt."));
        }

        var retried = await _store.MarkRetryAsync(record, attempt, nextAttemptAt, transient.Reason, CancellationToken.None);
        if (retried is MailOutboxRecord)
        {
            LogRetryScheduled(_logger, record.Id, attempt, maxAttempts, Math.Round(delay.TotalSeconds, 1), transient.Reason);
        }
        return retried;
    }

    private async Task PruneIfDueAsync(CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        if (now < _nextPruneAt)
        {
            return;
        }

        var pruned = await PruneExpiredAsync(cancellationToken);
        var (removed, failure) = pruned switch
        {
            int count => (count, (string?)null),
            MailOutboxStorageFailure storage => (0, storage.Message),
        };
        _nextPruneAt = removed >= PruneBatch * MaxPruneBatchesPerPass ? now : now + PruneInterval;
        if (failure is not null)
        {
            LogStorageFailed(_logger, failure);
        }
    }

    private async Task RefreshCountsIfDueAsync(CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        if (now < _nextCountsRefreshAt)
        {
            return;
        }

        _nextCountsRefreshAt = now + CountsRefreshInterval;
        var failure = await _store.GetCountsAsync(cancellationToken) switch
        {
            MailOutboxCounts => null,
            MailOutboxStorageFailure storage => storage.Message,
        };
        if (failure is not null)
        {
            LogStorageFailed(_logger, failure);
        }
    }

    private MailEnqueueOutcome OnEnqueued(string id)
    {
        Nudge();
        return new MailEnqueued(id);
    }

    private MailEnqueueOutcome OnEnqueueFailed(MailOutboxStorageFailure failure)
    {
        LogStorageFailed(_logger, failure.Message);
        return new MailQueueUnavailable(QueueUnavailableReason);
    }

    private MailOutboxRecord[] LogListFailure(MailOutboxStorageFailure failure)
    {
        LogStorageFailed(_logger, failure.Message);
        return [];
    }

    private bool TryBeginFlight(string id)
    {
        lock (_inFlightGate)
        {
            return _inFlight.Add(id);
        }
    }

    private void EndFlight(string id)
    {
        lock (_inFlightGate)
        {
            _inFlight.Remove(id);
        }
    }

    private void Track(Task dispatch)
    {
        lock (_inFlightGate)
        {
            _dispatches.Add(dispatch);
        }

        _ = dispatch.ContinueWith(
            static (completed, state) => ((MailOutbox)state!).Untrack(completed),
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void Untrack(Task dispatch)
    {
        lock (_inFlightGate)
        {
            _dispatches.Remove(dispatch);
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Mail outbox started on node {NodeId} with concurrency {Concurrency} via {Transport}")]
    private static partial void LogStarted(ILogger logger, string nodeId, int concurrency, string transport);

    [LoggerMessage(Level = LogLevel.Information, Message = "Mail outbox idle on node {NodeId}; email delivery is not configured on this node")]
    private static partial void LogSkipped(ILogger logger, string nodeId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Mail {MailId} accepted by {Provider} on attempt {Attempt} but sent status could not be recorded. Delivery may repeat after lease expiry.")]
    private static partial void LogSentUnrecorded(ILogger logger, string mailId, string provider, int attempt);

    [LoggerMessage(Level = LogLevel.Information, Message = "Mail {MailId} accepted by {Provider} on attempt {Attempt}")]
    private static partial void LogSent(ILogger logger, string mailId, string provider, int attempt);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Mail {MailId} deferred because the transport is disabled on this node; retrying in {DelaySeconds}s")]
    private static partial void LogDisabled(ILogger logger, string mailId, double delaySeconds);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Mail {MailId} has an uncertain delivery outcome. {Reason}")]
    private static partial void LogUnconfirmed(ILogger logger, string mailId, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Mail {MailId} permanently rejected (providerSide: {ProviderSide}): {Reason}")]
    private static partial void LogRejected(ILogger logger, string mailId, bool providerSide, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Mail {MailId} attempt {Attempt}/{MaxAttempts} failed; retrying in {DelaySeconds}s: {Reason}")]
    private static partial void LogRetryScheduled(ILogger logger, string mailId, int attempt, int maxAttempts, double delaySeconds, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Mail {MailId} exhausted {Attempt}/{MaxAttempts} attempts: {Reason}")]
    private static partial void LogExhausted(ILogger logger, string mailId, int attempt, int maxAttempts, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Mail outbox closed for shutdown; message not enqueued")]
    private static partial void LogQueueClosed(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Mail outbox backlog limit ({Limit}) reached; message not enqueued")]
    private static partial void LogQueueBackpressure(ILogger logger, int limit);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Mail outbox bulk backlog limit ({Limit}) reached; message not enqueued")]
    private static partial void LogBulkBackpressure(ILogger logger, int limit);

    [LoggerMessage(Level = LogLevel.Information, Message = "Draining {Pending} in-flight transactional emails before shutdown")]
    private static partial void LogDraining(ILogger logger, int pending);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Shutdown drain timed out with {Pending} transactional emails still in flight")]
    private static partial void LogDrainIncomplete(ILogger logger, int pending);

    [LoggerMessage(Level = LogLevel.Information, Message = "Pruned {Count} expired mail outbox entries older than 7 days")]
    private static partial void LogPruned(ILogger logger, int count);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Mail outbox storage failure: {Detail}")]
    private static partial void LogStorageFailed(ILogger logger, string detail);

    [LoggerMessage(Level = LogLevel.Error, Message = "Mail outbox poll failed")]
    private static partial void LogPumpFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Mail {MailId} delivery crashed")]
    private static partial void LogCrashed(ILogger logger, Exception exception, string mailId);
}
