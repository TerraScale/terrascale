namespace TerraScale.Server.Features.Replication;

public sealed partial class ReplicationBackgroundService(
    ReplicationCoordinator coordinator,
    PeerDiscovery discovery,
    TimeProvider timeProvider,
    ILogger<ReplicationBackgroundService> logger) : BackgroundService
{
    private static readonly TimeSpan RestartDelay = TimeSpan.FromSeconds(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var peerCount = discovery.GetPeers().Count;
        LogStarted(logger, peerCount);
        await Task.WhenAll(
            RunGuardedAsync("push", coordinator.PushLoopAsync, stoppingToken),
            RunGuardedAsync("anti-entropy", coordinator.AntiEntropyLoopAsync, stoppingToken));
        LogStopped(logger);
    }

    private async Task RunGuardedAsync(string loopName, Func<CancellationToken, Task> loop, CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await loop(stoppingToken);
                return;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                LogLoopCrashed(logger, loopName, ex);
            }

            await Task.WhenAny(Task.Delay(RestartDelay, timeProvider, stoppingToken));
        }
    }

    [LoggerMessage(EventId = 7100, Level = LogLevel.Information, Message = "Replication started with {PeerCount} discovered peers")]
    private static partial void LogStarted(ILogger logger, int peerCount);

    [LoggerMessage(EventId = 7101, Level = LogLevel.Information, Message = "Replication stopped")]
    private static partial void LogStopped(ILogger logger);

    [LoggerMessage(EventId = 7102, Level = LogLevel.Error, Message = "Replication {LoopName} loop crashed; restarting")]
    private static partial void LogLoopCrashed(ILogger logger, string loopName, Exception exception);
}
