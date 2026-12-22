using TerraScale.Storage;

namespace TerraScale.Server.Features.Tiering;

public sealed partial class TieredEvictionWorker(
    TieredStorageService tiering,
    ObjectStoreClient s3,
    ILogger<TieredEvictionWorker> logger) : BackgroundService
{
    private static readonly TimeSpan ContinuationPaceDelay = TimeSpan.FromSeconds(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!s3.IsEnabled)
        {
            LogDisabled(logger);
            return;
        }

        if (!tiering.IsEnabled)
        {
            LogDisabled(logger);
        }

        var nextDelay = tiering.Config.ScanInterval;
        while (!stoppingToken.IsCancellationRequested)
        {
            await tiering.WaitForWorkAsync(nextDelay, stoppingToken);
            if (stoppingToken.IsCancellationRequested)
            {
                return;
            }

            try
            {
                var hasMore = await RunPassAsync(stoppingToken);
                nextDelay = hasMore ? ContinuationPaceDelay : tiering.Config.ScanInterval;
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                LogPassFailed(logger, ex);
                nextDelay = tiering.Config.ScanInterval;
            }
        }
    }

    private async Task<bool> RunPassAsync(CancellationToken stoppingToken)
    {
        await tiering.SweepDepartedNodesAsync(stoppingToken);
        var purges = await tiering.ProcessPendingPurgesAsync(stoppingToken);
        if (purges.Attempted > 0)
        {
            LogPurgePass(logger, purges.Completed, purges.StillPending);
        }

        var morePurges = purges.MayHaveMoreDue;
        if (!tiering.IsEnabled || tiering.LocalWritesSealed)
        {
            return morePurges;
        }

        var pass = await tiering.RunEvictionPassAsync(stoppingToken);
        if (pass.Evicted > 0 || pass.Failed > 0)
        {
            LogPass(logger, pass.Scanned, pass.Evicted, pass.Failed, pass.Deferred, pass.HotBytesAfter);
        }

        return morePurges || pass.HasMore;
    }

    [LoggerMessage(EventId = 7440, Level = LogLevel.Information, Message = "Tiered eviction idle: tiered storage is disabled")]
    private static partial void LogDisabled(ILogger logger);

    [LoggerMessage(EventId = 7441, Level = LogLevel.Information, Message = "Tiered eviction pass scanned {Scanned} databases, evicted {Evicted}, failed {Failed}, deferred {Deferred}; hot bytes now {HotBytes}")]
    private static partial void LogPass(ILogger logger, int scanned, int evicted, int failed, int deferred, long hotBytes);

    [LoggerMessage(EventId = 7443, Level = LogLevel.Error, Message = "Tiered eviction pass failed")]
    private static partial void LogPassFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 7444, Level = LogLevel.Information, Message = "Pending S3 purge pass completed {Completed}, failed {Failed}")]
    private static partial void LogPurgePass(ILogger logger, int completed, int failed);
}
