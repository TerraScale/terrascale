namespace TerraScale.Server.Features.Hosting.Observe.Traces;

internal sealed partial class AppTraceWorker(
    AppTraceConfig config,
    AppTraceStore store,
    TimeProvider timeProvider,
    ILogger<AppTraceWorker> logger) : BackgroundService
{
    private long _nextPruneAt;

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await store.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogFlushFailed(logger, ex.Message);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _nextPruneAt = timeProvider.GetUtcNow().ToUnixTimeSeconds() + (long)config.PruneInterval.TotalSeconds;
        using var timer = new PeriodicTimer(config.FlushInterval, timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                await RunTickAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async ValueTask RunTickAsync(CancellationToken cancellationToken)
    {
        switch (await store.FlushAsync(cancellationToken).ConfigureAwait(false))
        {
            case AppTraceFlushed:
                break;
            case AppTraceStorageFailure failure:
                LogFlushFailed(logger, failure.Message);
                break;
        }

        var now = timeProvider.GetUtcNow().ToUnixTimeSeconds();
        if (now >= _nextPruneAt)
        {
            _nextPruneAt = now + (long)config.PruneInterval.TotalSeconds;
            switch (await store.PruneAsync(cancellationToken).ConfigureAwait(false))
            {
                case AppTraceFlushed:
                    break;
                case AppTraceStorageFailure failure:
                    LogPruneFailed(logger, failure.Message);
                    break;
            }

            await store.MigrateLegacyRowsAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    [LoggerMessage(EventId = 7520, Level = LogLevel.Warning, Message = "App trace flush failed: {Detail}")]
    private static partial void LogFlushFailed(ILogger logger, string detail);

    [LoggerMessage(EventId = 7521, Level = LogLevel.Warning, Message = "App trace prune failed: {Detail}")]
    private static partial void LogPruneFailed(ILogger logger, string detail);
}
