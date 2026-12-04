using TerraScale.Server.Infrastructure.ObjectStorage;

namespace TerraScale.Server.Features.Tiering;

public sealed partial class TieredEvictionWorker(
    TieredStorageService tiering,
    TieredBlobStore blobs,
    S3ObjectClient s3,
    ILogger<TieredEvictionWorker> logger) : BackgroundService
{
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

        while (!stoppingToken.IsCancellationRequested)
        {
            await tiering.WaitForWorkAsync(tiering.Config.ScanInterval, stoppingToken);
            if (stoppingToken.IsCancellationRequested)
            {
                return;
            }

            try
            {
                await RunPassAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                LogPassFailed(logger, ex);
            }
        }
    }

    private async Task RunPassAsync(CancellationToken stoppingToken)
    {
        var purges = await tiering.ProcessPendingPurgesAsync(stoppingToken);
        if (purges.Processed > 0)
        {
            LogPurgePass(logger, purges.Completed, purges.Failed);
        }

        var mirrors = await blobs.RetryPendingMirrorsAsync(stoppingToken);
        if (mirrors.Processed > 0)
        {
            LogMirrorPass(logger, mirrors.Completed, mirrors.Failed);
        }

        if (!tiering.IsEnabled)
        {
            return;
        }

        var pass = await tiering.RunEvictionPassAsync(stoppingToken);
        if (pass.Evicted > 0 || pass.Failed > 0)
        {
            LogPass(logger, pass.Scanned, pass.Evicted, pass.Failed, pass.Deferred, pass.HotBytesAfter);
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

    [LoggerMessage(EventId = 7440, Level = LogLevel.Information, Message = "Tiered eviction idle: tiered storage is disabled")]
    private static partial void LogDisabled(ILogger logger);

    [LoggerMessage(EventId = 7441, Level = LogLevel.Information, Message = "Tiered eviction pass scanned {Scanned} databases, evicted {Evicted}, failed {Failed}, deferred {Deferred}; hot bytes now {HotBytes}")]
    private static partial void LogPass(ILogger logger, int scanned, int evicted, int failed, int deferred, long hotBytes);

    [LoggerMessage(EventId = 7442, Level = LogLevel.Information, Message = "Tiered blob pass evicted {Evicted} local blobs ({BytesFreed} bytes)")]
    private static partial void LogBlobPass(ILogger logger, int evicted, long bytesFreed);

    [LoggerMessage(EventId = 7443, Level = LogLevel.Error, Message = "Tiered eviction pass failed")]
    private static partial void LogPassFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 7444, Level = LogLevel.Information, Message = "Pending S3 purge pass completed {Completed}, failed {Failed}")]
    private static partial void LogPurgePass(ILogger logger, int completed, int failed);

    [LoggerMessage(EventId = 7445, Level = LogLevel.Information, Message = "Pending blob mirror pass completed {Completed}, failed {Failed}")]
    private static partial void LogMirrorPass(ILogger logger, int completed, int failed);
}
