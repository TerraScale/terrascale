using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Observe.Analytics;

internal sealed partial class AppAnalyticsWorker(
    AppAnalyticsConfig config,
    AppAnalyticsAggregator aggregator,
    AppAnalyticsStore store,
    AppAnalyticsKeyStore keys,
    DocumentEngine engine,
    HostingDatabase database,
    TimeProvider timeProvider,
    ILogger<AppAnalyticsWorker> logger) : BackgroundService
{
    private DateTimeOffset _nextFlush;
    private DateTimeOffset _nextPrune;
    private DateTimeOffset _nextReconcile;
    private string _activeDay = string.Empty;
    private IDisposable? _localListener;
    private IDisposable? _remoteListener;

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        _activeDay = AppAnalyticsWindow.FormatDay(now);
        _nextFlush = now + config.FlushInterval;
        _nextPrune = now + config.PruneInterval;
        _nextReconcile = now + TimeSpan.FromSeconds(10);
        _localListener = engine.AddLocalCommitListener(OnCommit);
        _remoteListener = engine.AddRemoteApplyListener(OnCommit);
        return base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250), timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                aggregator.DrainQueue();
                var now = timeProvider.GetUtcNow();
                await RotateDayIfNeededAsync(now, stoppingToken).ConfigureAwait(false);

                if (now >= _nextReconcile)
                {
                    _nextReconcile = now + TimeSpan.FromSeconds(10);
                    _ = await keys.ReconcileWithPeersAsync(AppAnalyticsWindow.FormatDay(now), stoppingToken).ConfigureAwait(false);
                }

                if (now >= _nextFlush)
                {
                    _nextFlush = now + config.FlushInterval;
                    var flushed = await store.FlushAsync(stoppingToken).ConfigureAwait(false);
                    if (flushed is AppAnalyticsStorageFailure failure)
                    {
                        LogFlushFailed(logger, failure.Message);
                    }
                }

                if (now >= _nextPrune)
                {
                    _nextPrune = now + config.PruneInterval;
                    var pruned = await store.PruneAsync(stoppingToken).ConfigureAwait(false);
                    if (pruned is AppAnalyticsStorageFailure pruneFailure)
                    {
                        LogPruneFailed(logger, pruneFailure.Message);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _localListener?.Dispose();
        _remoteListener?.Dispose();
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            aggregator.DrainQueue();
            _ = await store.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogFlushFailed(logger, ex.Message);
        }
    }

    private async Task RotateDayIfNeededAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var day = AppAnalyticsWindow.FormatDay(now);
        if (string.Equals(day, _activeDay, StringComparison.Ordinal))
        {
            return;
        }

        if (config.KeyRolloverGrace > TimeSpan.Zero)
        {
            var dayStart = new DateTimeOffset(DateTime.SpecifyKind(now.UtcDateTime.Date, DateTimeKind.Utc));
            if (now - dayStart < config.KeyRolloverGrace)
            {
                return;
            }
        }

        _activeDay = day;
        aggregator.PurgeExpiredDays(day);
        try
        {
            _ = keys.DestroyExpiredKeys(now);
            _ = await keys.GetOrCreateKeyAsync(day, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
        {
            LogKeyRotationFailed(logger, ex.Message);
        }
    }

    private void OnCommit(CommittedOpBatch batch)
    {
        if (!string.Equals(batch.DatabaseKey, database.DatabaseKey, StringComparison.Ordinal))
        {
            return;
        }

        for (var i = 0; i < batch.Entries.Count; i++)
        {
            var entry = batch.Entries[i];
            if (!string.Equals(entry.Kind, OpLogKinds.DocumentDelete, StringComparison.Ordinal)
                || string.IsNullOrEmpty(entry.DocId))
            {
                continue;
            }

            if (string.Equals(entry.Collection, HostingSchema.Apps, StringComparison.Ordinal))
            {
                var sep = entry.DocId.IndexOf('_');
                if (sep > 0 && sep < entry.DocId.Length - 1)
                {
                    var key = new AppKey(entry.DocId[..sep], entry.DocId[(sep + 1)..]);
                    _ = store.DeleteAppAsync(key, CancellationToken.None).AsTask();
                }
            }
            else if (string.Equals(entry.Collection, "projects", StringComparison.Ordinal))
            {
                _ = store.DeleteProjectAsync(entry.DocId, CancellationToken.None).AsTask();
            }
        }
    }

    [LoggerMessage(EventId = 7490, Level = LogLevel.Warning, Message = "App analytics flush failed: {Reason}")]
    private static partial void LogFlushFailed(ILogger logger, string reason);

    [LoggerMessage(EventId = 7491, Level = LogLevel.Warning, Message = "App analytics prune failed: {Reason}")]
    private static partial void LogPruneFailed(ILogger logger, string reason);

    [LoggerMessage(EventId = 7492, Level = LogLevel.Warning, Message = "App analytics daily key rotation failed: {Reason}")]
    private static partial void LogKeyRotationFailed(ILogger logger, string reason);
}
