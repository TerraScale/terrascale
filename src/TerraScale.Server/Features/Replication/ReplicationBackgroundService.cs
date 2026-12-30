namespace TerraScale.Server.Features.Replication;

public sealed partial class ReplicationBackgroundService(
    ReplicationCoordinator coordinator,
    PeerDiscovery discovery,
    ReplicationConfig config,
    TimeProvider timeProvider,
    IHostApplicationLifetime lifetime,
    ILogger<ReplicationBackgroundService> logger) : BackgroundService
{
    public const int StartupFailureExitCode = 78;

    private static readonly TimeSpan RestartDelay = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan LoopStopTimeout = TimeSpan.FromSeconds(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        foreach (var warning in config.StartupWarnings)
        {
            LogStartupWarning(logger, warning);
        }

        var peerCount = discovery.GetPeers().Count;
        LogStarted(logger, peerCount);
        await Task.WhenAll(
            RunGuardedAsync("push", coordinator.PushLoopAsync, stoppingToken),
            RunGuardedAsync("anti-entropy", coordinator.AntiEntropyLoopAsync, stoppingToken),
            RunGuardedAsync("catch-up", coordinator.CatchUpLoopAsync, stoppingToken),
            RunGuardedAsync("origins", coordinator.OriginsLoopAsync, stoppingToken));
        LogStopped(logger);
    }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        if (coordinator.StartupFailure is null)
        {
            return base.StartAsync(cancellationToken);
        }

        Environment.ExitCode = StartupFailureExitCode;
        lifetime.ApplicationStarted.Register(lifetime.StopApplication);
        return Task.CompletedTask;
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        if (coordinator.StartupFailure is not null)
        {
            return;
        }

        try
        {
            await coordinator.SettleUsesAsync();
            var files = coordinator.SendLastFilesAsync(ReplicationCoordinator.ShutdownDrainTimeout);
            var drained = await coordinator.DrainOutboundAsync(ReplicationCoordinator.ShutdownDrainTimeout, CancellationToken.None);
            await files;
            LogDrained(logger, drained);
            using var timeout = new CancellationTokenSource(LoopStopTimeout, timeProvider);
            await base.StopAsync(timeout.Token);
        }
        finally
        {
            var started = timeProvider.GetTimestamp();
            await coordinator.CloseIndexAsync(CancellationToken.None);
            var elapsed = timeProvider.GetElapsedTime(started);
            LogIndexClosed(logger, elapsed.TotalMilliseconds);
        }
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

    [LoggerMessage(EventId = 7103, Level = LogLevel.Warning, Message = "Replication startup: {Warning}")]
    private static partial void LogStartupWarning(ILogger logger, string warning);

    [LoggerMessage(EventId = 7104, Level = LogLevel.Information, Message = "Replication shutdown drain finished (outbound queue drained: {Drained})")]
    private static partial void LogDrained(ILogger logger, bool drained);

    [LoggerMessage(EventId = 7105, Level = LogLevel.Information, Message = "Replication change index closed in {Milliseconds} ms")]
    private static partial void LogIndexClosed(ILogger logger, double milliseconds);

    [LoggerMessage(EventId = 7102, Level = LogLevel.Error, Message = "Replication {LoopName} loop crashed; restarting")]
    private static partial void LogLoopCrashed(ILogger logger, string loopName, Exception exception);
}
