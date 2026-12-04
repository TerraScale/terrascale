namespace TerraScale.Server.Features.Tiering;

public sealed partial class TieredEvictionWorker(
    TieredStorageService tiering,
    TieredBlobStore blobs,
    TimeProvider timeProvider,
    ILogger<TieredEvictionWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!tiering.IsEnabled)
        {
            LogDisabled(logger);
            return;
        }

        using var timer = new PeriodicTimer(tiering.Config.ScanInterval, timeProvider);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                var pass = await tiering.RunEvictionPassAsync(stoppingToken);
                if (pass.Evicted > 0 || pass.Failed > 0)
                {
                    LogPass(logger, pass.Scanned, pass.Evicted, pass.Failed, pass.HotBytesAfter);
                }

                if (blobs.IsEnabled)
                {
                    var blobPass = await blobs.EvictIdleAsync(stoppingToken);
                    if (blobPass.Evicted > 0)
                    {
                        LogBlobPass(logger, blobPass.Evicted, blobPass.BytesFreed);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                LogPassFailed(logger, ex);
            }
        }
    }

    [LoggerMessage(EventId = 7440, Level = LogLevel.Information, Message = "Tiered eviction worker idle: tiered storage is disabled")]
    private static partial void LogDisabled(ILogger logger);

    [LoggerMessage(EventId = 7441, Level = LogLevel.Information, Message = "Tiered eviction pass scanned {Scanned} databases, evicted {Evicted}, failed {Failed}; hot bytes now {HotBytes}")]
    private static partial void LogPass(ILogger logger, int scanned, int evicted, int failed, long hotBytes);

    [LoggerMessage(EventId = 7442, Level = LogLevel.Information, Message = "Tiered blob pass evicted {Evicted} local blobs ({BytesFreed} bytes)")]
    private static partial void LogBlobPass(ILogger logger, int evicted, long bytesFreed);

    [LoggerMessage(EventId = 7443, Level = LogLevel.Error, Message = "Tiered eviction pass failed")]
    private static partial void LogPassFailed(ILogger logger, Exception exception);
}
