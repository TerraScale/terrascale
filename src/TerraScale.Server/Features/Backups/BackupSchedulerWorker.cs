using TerraScale.Engine;
using TerraScale.Server.Features.Replication;

namespace TerraScale.Server.Features.Backups;

public sealed partial class BackupSchedulerWorker(
    BackupService backups,
    BackupConfig config,
    DocumentEngine engine,
    TimeProvider timeProvider,
    ILogger<BackupSchedulerWorker> logger,
    ReplicationCoordinator? coordinator = null,
    PeerDiscovery? discovery = null) : BackgroundService
{
    public static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartupDelay, timeProvider, stoppingToken);
            if (coordinator is not null)
            {
                await backups.ReconcileRestoreEpochsAsync(coordinator.RequestCatchUp, stoppingToken);
            }

            if (!config.ScheduleEnabled)
            {
                return;
            }

            LogScheduleEnabled(logger, config.ScheduleInterval.TotalHours, config.RetentionCount, config.RetentionDays);
            using var timer = new PeriodicTimer(config.ScheduleInterval, timeProvider);
            do
            {
                await RunTickAsync(stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async ValueTask RunTickAsync(CancellationToken stoppingToken)
    {
        try
        {
            if (IsScheduleOwner())
            {
                await backups.RunScheduledBackupsAsync(coordinator is null ? null : coordinator.ShouldBackUp, stoppingToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogTickFailed(logger, ex);
        }
    }

    private bool IsScheduleOwner()
    {
        if (discovery is null || coordinator is null)
        {
            return true;
        }

        var self = engine.NodeId;
        foreach (var peer in discovery.GetPeers())
        {
            if (discovery.IsReachable(peer.Node) && string.CompareOrdinal(peer.Node, self) < 0)
            {
                return false;
            }
        }

        return true;
    }

    [LoggerMessage(EventId = 7525, Level = LogLevel.Information, Message = "Scheduled backups enabled every {IntervalHours}h (keep {RetentionCount}, max {RetentionDays} days)")]
    private static partial void LogScheduleEnabled(ILogger logger, double intervalHours, int retentionCount, int retentionDays);

    [LoggerMessage(EventId = 7527, Level = LogLevel.Warning, Message = "Scheduled backup tick failed; retrying on the next interval")]
    private static partial void LogTickFailed(ILogger logger, Exception exception);
}
