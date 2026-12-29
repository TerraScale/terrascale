using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Queues;

namespace TerraScale.Server.Features.Analytics;

public sealed partial class MetricsFlushWorker(
    AnalyticsStore store,
    MetricsAggregator aggregator,
    AnalyticsPublisher publisher,
    AnalyticsConfig config,
    TimeProvider timeProvider,
    ILogger<MetricsFlushWorker> logger,
    BillingStore? billing = null,
    BillingEmailService? notices = null,
    QueueMetricsCluster? queueMetrics = null,
    QueueMetricsRecorder? queueRecorder = null) : BackgroundService
{
    private const int MaxBillingAttempts = 5;

    private const int BillingBatch = 500;

    private static readonly TimeSpan PruneInterval = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan BillableMicroFlushInterval = TimeSpan.FromMilliseconds(250);

    private static readonly TimeSpan BillingMeterInterval = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan WalCheckpointInterval = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan ShutdownFlushTimeout = TimeSpan.FromSeconds(5);

    private readonly Dictionary<string, string> _alertProjects = new(StringComparer.Ordinal);
    private DateTimeOffset _nextAlertCheck;

    private readonly SemaphoreSlim _flushGate = new(1, 1);
    private readonly bool _billingQueue = store.EnableBillingQueue(billing is not null);
    private DateTimeOffset _lastPrune = DateTimeOffset.MinValue;
    private string? _legacyCursor = string.Empty;
    private long _flushes;
    private long _billingFailures;
    private long _lastWalCheckpointTick;
    private long _lastMeterTick;
    private bool _walDirty;

    public long Flushes => Interlocked.Read(ref _flushes);

    public long BillingFailures => Interlocked.Read(ref _billingFailures);

    public async ValueTask<AnalyticsFlushOutcome> FlushNowAsync(CancellationToken cancellationToken)
    {
        await _flushGate.WaitAsync(cancellationToken);
        try
        {
            if (queueRecorder is not null)
            {
                store.AttachQueueRecorder(queueRecorder);
            }

            if (queueMetrics is not null)
            {
                await queueMetrics.RefreshActiveGaugesAsync(cancellationToken);
            }

            var queueOutcome = await store.FlushQueuesAsync(cancellationToken);
            if (queueOutcome is AnalyticsStorageFailure queueFailure)
            {
                await FlushFailed(queueFailure);
            }
            else if (queueOutcome is AnalyticsFlushed { Buckets: > 0 })
            {
                _walDirty = true;
            }

            var outcome = await store.FlushAsync(cancellationToken);
            await (outcome switch
            {
                AnalyticsFlushed flushed => AfterFlushAsync(flushed, cancellationToken),
                AnalyticsStorageFailure failure => FlushFailed(failure),
            });
            return outcome;
        }
        finally
        {
            _flushGate.Release();
        }
    }

    private async ValueTask AfterFlushAsync(AnalyticsFlushed flushed, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _flushes);
        if (flushed.Buckets > 0 || flushed.ProjectRequests.Count > 0)
        {
            _walDirty = true;
        }

        await FoldLegacyUsageAsync(cancellationToken);
        await MeterBillingAsync(cancellationToken);
        await publisher.PublishAsync(cancellationToken);
        var remote = aggregator.TakeRemoteRollups();
        if (remote.Count > 0 && notices is not null)
        {
            var period = timeProvider.GetUtcNow().ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture);
            foreach (var projectId in remote.Take(10_000 - _alertProjects.Count))
            {
                _alertProjects[projectId] = period;
            }
        }
        await CheckRequestAlertsAsync(cancellationToken);
        await PruneIfDueAsync(cancellationToken);
        await CheckpointWalIfDueAsync(cancellationToken);
        var changed = new HashSet<string>(flushed.ProjectRequests.Keys, StringComparer.Ordinal);
        changed.UnionWith(remote);
        if (changed.Count > 0)
        {
            aggregator.NotifyFlushed(changed);
        }
    }

    private async ValueTask FlushBillableMicroAsync(CancellationToken cancellationToken)
    {
        if (!_billingQueue || !aggregator.HasPendingBillable)
        {
            return;
        }

        await _flushGate.WaitAsync(cancellationToken);
        try
        {
            var outcome = await store.FlushBillableAsync(cancellationToken);
            switch (outcome)
            {
                case AnalyticsFlushed flushed when flushed.ProjectRequests.Count > 0:
                    _walDirty = true;
                    if (_lastMeterTick == 0 || timeProvider.GetElapsedTime(_lastMeterTick) >= BillingMeterInterval)
                    {
                        await MeterBillingAsync(cancellationToken);
                    }

                    await CheckpointWalIfDueAsync(cancellationToken);
                    break;
                case AnalyticsFlushed:
                    break;
                case AnalyticsStorageFailure failure:
                    await FlushFailed(failure);
                    break;
            }
        }
        finally
        {
            _flushGate.Release();
        }
    }

    private async ValueTask CheckpointWalIfDueAsync(CancellationToken cancellationToken)
    {
        if (!_walDirty)
        {
            return;
        }

        var now = timeProvider.GetTimestamp();
        if (_lastWalCheckpointTick != 0 && timeProvider.GetElapsedTime(_lastWalCheckpointTick, now) < WalCheckpointInterval)
        {
            return;
        }

        _lastWalCheckpointTick = now;
        _walDirty = false;
        await store.CheckpointWalPassiveAsync(cancellationToken);
    }

    private ValueTask FlushFailed(AnalyticsStorageFailure failure)
    {
        LogFlushFailed(logger, failure.Message);
        return ValueTask.CompletedTask;
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        if (queueRecorder is not null)
        {
            store.AttachQueueRecorder(queueRecorder);
        }

        if (_billingQueue)
        {
            await MeterBillingAsync(cancellationToken, recover: true);
        }

        await base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        using var timeout = new CancellationTokenSource(ShutdownFlushTimeout, timeProvider);
        try
        {
            var outcome = await FlushNowAsync(timeout.Token);
            AnalyticsFlushed? persisted = outcome switch
            {
                AnalyticsFlushed flushed => flushed,
                AnalyticsStorageFailure => null,
            };
            if (persisted is { } done)
            {
                LogShutdownFlush(logger, done.Requests, done.Buckets);
                await publisher.PublishFinalAsync(timeout.Token);
            }
        }
        catch (OperationCanceledException)
        {
            LogShutdownFlushTimedOut(logger);
        }
    }

    public override void Dispose()
    {
        _flushGate.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        LogStarted(logger, (int)config.FlushInterval.TotalSeconds, store.DatabasePath, billing is not null);
        var tickInterval = _billingQueue && config.FlushInterval > BillableMicroFlushInterval
            ? BillableMicroFlushInterval
            : config.FlushInterval;
        var lastFullFlush = timeProvider.GetTimestamp();
        using var timer = new PeriodicTimer(tickInterval, timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    var now = timeProvider.GetTimestamp();
                    if (timeProvider.GetElapsedTime(lastFullFlush, now) >= config.FlushInterval)
                    {
                        lastFullFlush = now;
                        await FlushNowAsync(stoppingToken);
                    }
                    else
                    {
                        await FlushBillableMicroAsync(stoppingToken);
                    }
                }
                catch (Exception ex) when (ex is not OutOfMemoryException && !(ex is OperationCanceledException && stoppingToken.IsCancellationRequested))
                {
                    LogFlushCrashed(logger, ex);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            LogStopping(logger);
        }
    }

    private async ValueTask MeterBillingAsync(CancellationToken cancellationToken, bool recover = false)
    {
        if (billing is not { } meter)
        {
            return;
        }

        _lastMeterTick = timeProvider.GetTimestamp();
        while (true)
        {
            var failures = BillingFailures;
            var claimed = await store.ClaimPendingBillingAsync(BillingBatch, cancellationToken);
            await (claimed switch
            {
                IReadOnlyList<PendingBillingDelta> pending => SettleBillingAsync(meter, pending, cancellationToken),
                AnalyticsStorageFailure failure => Failed(failure),
            });
            if (!recover || claimed is not IReadOnlyList<PendingBillingDelta> { Count: BillingBatch } || BillingFailures != failures)
            {
                return;
            }
        }
    }

    private async ValueTask SettleBillingAsync(BillingStore meter, IReadOnlyList<PendingBillingDelta> pending, CancellationToken cancellationToken)
    {
        foreach (var delta in pending)
        {
            var applied = await meter.ApplyRequestBatchAsync(delta.ProjectId, delta.Period, delta.Batch, delta.Usage, cancellationToken);
            var settled = applied switch
            {
                MonthlyRequestsRecorded => await CompleteAsync(delta, cancellationToken),
                RequestsProjectGone => await DropAsync(delta, cancellationToken),
                RequestsRejected rejected => await DeadLetterAsync(delta, rejected.Reason, cancellationToken),
                BillingStorageError error => await DeferAsync(delta, error.Message, cancellationToken),
            };
            await (settled switch
            {
                AnalyticsFlushed => ValueTask.CompletedTask,
                AnalyticsStorageFailure failure => Failed(failure),
            });
        }
    }

    private ValueTask Failed(AnalyticsStorageFailure failure)
    {
        Interlocked.Increment(ref _billingFailures);
        LogFlushFailed(logger, failure.Message);
        return ValueTask.CompletedTask;
    }

    private async ValueTask<AnalyticsFlushOutcome> CompleteAsync(PendingBillingDelta delta, CancellationToken cancellationToken)
    {
        if (notices is not null && delta.Requests > 0 && _alertProjects.Count < 10_000)
        {
            _alertProjects[delta.ProjectId] = delta.Period;
        }

        return await store.CompleteBillingAsync(delta, cancellationToken);
    }

    private async ValueTask CheckRequestAlertsAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        if (_alertProjects.Count == 0 || billing is null || notices is null || now < _nextAlertCheck)
        {
            return;
        }

        HashSet<string> owners = new(StringComparer.Ordinal);
        foreach (var (projectId, period) in _alertProjects.Take(BillingBatch).ToArray())
        {
            _alertProjects.Remove(projectId);
            string? ownerId = await billing.ResolveProjectOwnerAsync(projectId, cancellationToken) switch
            {
                ProjectOwner owner => owner.OwnerId,
                BillingNotFound or BillingStorageError => null,
            };
            if (ownerId is not null && owners.Add(ownerId))
            {
                await billing.CheckRequestAlertAsync(ownerId, period, notices, cancellationToken);
            }
        }

        _nextAlertCheck = _alertProjects.Count == 0 ? now.Add(config.UsageAlertInterval) : now;
    }

    private async ValueTask<AnalyticsFlushOutcome> DropAsync(PendingBillingDelta delta, CancellationToken cancellationToken)
    {
        LogBillingProjectGone(logger, delta.ProjectId, delta.Period, delta.Requests);
        return await store.DropBillingAsync(delta, cancellationToken);
    }

    private async ValueTask<AnalyticsFlushOutcome> DeadLetterAsync(PendingBillingDelta delta, string reason, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _billingFailures);
        LogBillingRejected(logger, delta.ProjectId, delta.Period, delta.Requests, reason);
        return await store.CompleteBillingAsync(delta, cancellationToken);
    }

    private async ValueTask FoldLegacyUsageAsync(CancellationToken cancellationToken)
    {
        if (billing is null || _legacyCursor is not { } cursor)
        {
            return;
        }

        var folded = await billing.FoldLegacyUsagePageAsync(cursor, cancellationToken);
        _legacyCursor = folded switch
        {
            LegacyUsageFolded page => Advance(page),
            BillingStorageError error => Retry(error, cursor),
        };
    }

    private string? Advance(LegacyUsageFolded page)
    {
        if (page.Failure is { } skipped)
        {
            LogLegacyRowSkipped(logger, skipped);
        }

        return page.NextCursor;
    }

    private string Retry(BillingStorageError error, string cursor)
    {
        LogLegacyFoldFailed(logger, error.Message);
        return cursor;
    }

    private async ValueTask<AnalyticsFlushOutcome> DeferAsync(PendingBillingDelta delta, string failure, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _billingFailures);
        var attempts = delta.Attempts + 1;
        if (attempts % MaxBillingAttempts == 0)
        {
            LogBillingStillFailing(logger, delta.ProjectId, delta.Requests, attempts, failure);
        }
        else
        {
            LogBillingDeferred(logger, delta.ProjectId, delta.Requests, attempts, failure);
        }

        return await store.DeferBillingAsync(delta, cancellationToken);
    }

    private async ValueTask PruneIfDueAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        if (now - _lastPrune < PruneInterval)
        {
            return;
        }

        _lastPrune = now;
        var pruned = await store.PruneAsync(cancellationToken);
        var (removed, failure) = pruned switch
        {
            AnalyticsFlushed flushed => (flushed.Buckets, (string?)null),
            AnalyticsStorageFailure failed => (0, failed.Message),
        };
        if (failure is not null)
        {
            LogFlushFailed(logger, failure);
        }
        else if (removed > 0)
        {
            LogPruned(logger, removed);
        }
    }

    [LoggerMessage(EventId = 7600, Level = LogLevel.Information, Message = "Metrics flush worker started: interval {IntervalSeconds}s, store {Path}, billing metering {Billing}")]
    private static partial void LogStarted(ILogger logger, int intervalSeconds, string path, bool billing);

    [LoggerMessage(EventId = 7601, Level = LogLevel.Warning, Message = "Metrics flush failed: {Reason}")]
    private static partial void LogFlushFailed(ILogger logger, string reason);

    [LoggerMessage(EventId = 7602, Level = LogLevel.Error, Message = "Metrics flush crashed")]
    private static partial void LogFlushCrashed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 7603, Level = LogLevel.Information, Message = "Metrics shutdown flush persisted {Requests} requests across {Buckets} buckets")]
    private static partial void LogShutdownFlush(ILogger logger, long requests, int buckets);

    [LoggerMessage(EventId = 7604, Level = LogLevel.Warning, Message = "Metrics shutdown flush timed out")]
    private static partial void LogShutdownFlushTimedOut(ILogger logger);

    [LoggerMessage(EventId = 7605, Level = LogLevel.Warning, Message = "Billing request metering deferred for project {ProjectId} ({Requests} requests, attempt {Attempt}): {Reason}")]
    private static partial void LogBillingDeferred(ILogger logger, string projectId, long requests, int attempt, string reason);

    [LoggerMessage(EventId = 7606, Level = LogLevel.Error, Message = "Billing request metering still failing for project {ProjectId} ({Requests} requests kept after {Attempt} attempts): {Reason}")]
    private static partial void LogBillingStillFailing(ILogger logger, string projectId, long requests, int attempt, string reason);

    [LoggerMessage(EventId = 7607, Level = LogLevel.Information, Message = "Metrics retention pruned {Rows} rollup rows")]
    private static partial void LogPruned(ILogger logger, int rows);

    [LoggerMessage(EventId = 7608, Level = LogLevel.Information, Message = "Metrics flush worker stopping")]
    private static partial void LogStopping(ILogger logger);

    [LoggerMessage(EventId = 7619, Level = LogLevel.Warning, Message = "Legacy usage fold page failed and will be retried: {Reason}")]
    private static partial void LogLegacyFoldFailed(ILogger logger, string reason);

    [LoggerMessage(EventId = 7625, Level = LogLevel.Warning, Message = "Legacy usage fold left a row in place until the next start; the quota and usage still count it: {Reason}")]
    private static partial void LogLegacyRowSkipped(ILogger logger, string reason);

    [LoggerMessage(EventId = 7615, Level = LogLevel.Information, Message = "Billing request metering dropped {Requests} requests for deleted project {ProjectId} in {Period}")]
    private static partial void LogBillingProjectGone(ILogger logger, string projectId, string period, long requests);

    [LoggerMessage(EventId = 7616, Level = LogLevel.Error, Message = "Billing request metering dead-lettered a batch of {Requests} requests for project {ProjectId} in {Period}: {Reason}")]
    private static partial void LogBillingRejected(ILogger logger, string projectId, string period, long requests, string reason);
}
