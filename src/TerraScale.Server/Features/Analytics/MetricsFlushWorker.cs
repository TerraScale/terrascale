using System.Globalization;
using TerraScale.Server.Features.Billing;

namespace TerraScale.Server.Features.Analytics;

public sealed partial class MetricsFlushWorker(
    AnalyticsStore store,
    MetricsAggregator aggregator,
    AnalyticsConfig config,
    TimeProvider timeProvider,
    ILogger<MetricsFlushWorker> logger,
    BillingStore? billing = null) : BackgroundService
{
    private const int MaxBillingAttempts = 5;

    private static readonly TimeSpan PruneInterval = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan ShutdownFlushTimeout = TimeSpan.FromSeconds(5);

    private readonly SemaphoreSlim _flushGate = new(1, 1);
    private readonly Dictionary<string, PendingBilling> _billingBacklog = new(StringComparer.Ordinal);
    private DateTimeOffset _lastPrune = DateTimeOffset.MinValue;
    private long _flushes;
    private long _billedRequests;
    private long _billingFailures;

    public long Flushes => Interlocked.Read(ref _flushes);

    public long BilledRequests => Interlocked.Read(ref _billedRequests);

    public long BillingFailures => Interlocked.Read(ref _billingFailures);

    public bool BillingEnabled => billing is not null;

    public async ValueTask<AnalyticsFlushOutcome> FlushNowAsync(CancellationToken cancellationToken)
    {
        await _flushGate.WaitAsync(cancellationToken);
        try
        {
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
        await MeterBillingAsync(flushed.ProjectRequests, cancellationToken);
        await PruneIfDueAsync(cancellationToken);
        if (flushed.ProjectRequests.Count > 0)
        {
            aggregator.NotifyFlushed(flushed.ProjectRequests.Keys);
        }
    }

    private ValueTask FlushFailed(AnalyticsStorageFailure failure)
    {
        LogFlushFailed(logger, failure.Message);
        return ValueTask.CompletedTask;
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
        using var timer = new PeriodicTimer(config.FlushInterval, timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await FlushNowAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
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

    private async ValueTask MeterBillingAsync(IReadOnlyDictionary<string, long> projectRequests, CancellationToken cancellationToken)
    {
        if (billing is null)
        {
            return;
        }

        foreach (var (projectId, requests) in projectRequests)
        {
            if (requests <= 0)
            {
                continue;
            }

            var pending = _billingBacklog.GetValueOrDefault(projectId);
            _billingBacklog[projectId] = pending with { Requests = pending.Requests + requests };
        }

        if (_billingBacklog.Count == 0)
        {
            return;
        }

        var period = timeProvider.GetUtcNow().ToString("yyyy-MM", CultureInfo.InvariantCulture);
        foreach (var (projectId, pending) in _billingBacklog.ToArray())
        {
            var recorded = await billing.IncrementMonthlyRequestsAsync(projectId, period, pending.Requests, cancellationToken);
            var failure = recorded switch
            {
                MonthlyRequestsRecorded => null,
                BillingStorageError error => error.Message,
            };
            if (failure is null)
            {
                _billingBacklog.Remove(projectId);
                Interlocked.Add(ref _billedRequests, pending.Requests);
                continue;
            }

            Interlocked.Increment(ref _billingFailures);
            RetainOrDrop(projectId, pending, failure);
        }
    }

    private void RetainOrDrop(string projectId, PendingBilling pending, string reason)
    {
        var attempts = pending.Attempts + 1;
        if (attempts >= MaxBillingAttempts)
        {
            _billingBacklog.Remove(projectId);
            LogBillingDropped(logger, projectId, pending.Requests, attempts, reason);
            return;
        }

        _billingBacklog[projectId] = pending with { Attempts = attempts };
        LogBillingDeferred(logger, projectId, pending.Requests, attempts, reason);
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

    private readonly record struct PendingBilling(long Requests, int Attempts);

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

    [LoggerMessage(EventId = 7606, Level = LogLevel.Error, Message = "Billing request metering dropped for project {ProjectId} ({Requests} requests after {Attempt} attempts): {Reason}")]
    private static partial void LogBillingDropped(ILogger logger, string projectId, long requests, int attempt, string reason);

    [LoggerMessage(EventId = 7607, Level = LogLevel.Information, Message = "Metrics retention pruned {Rows} rollup rows")]
    private static partial void LogPruned(ILogger logger, int rows);

    [LoggerMessage(EventId = 7608, Level = LogLevel.Information, Message = "Metrics flush worker stopping")]
    private static partial void LogStopping(ILogger logger);
}
