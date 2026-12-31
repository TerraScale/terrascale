using TerraScale.Hosting;
using TerraScale.Server.Features.Replication;

namespace TerraScale.Server.Features.Hosting.Rollouts;

public sealed partial class AppRolloutWorker(
    AppAutoRollbackEvaluator evaluator,
    AppRolloutService service,
    PreviewForkCleanup cleanup,
    PeerDiscovery discovery,
    ReplicationConfig replication,
    TimeProvider time,
    ILogger<AppRolloutWorker> logger) : BackgroundService
{
    public static readonly TimeSpan EvaluationInterval = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan PruneInterval = TimeSpan.FromMinutes(5);

    private DateTimeOffset _lastPrune;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(EvaluationInterval, time);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            if (!IsPreferredEvaluator())
            {
                continue;
            }

            try
            {
                await evaluator.EvaluateAllAsync(stoppingToken).ConfigureAwait(false);
                var now = time.GetUtcNow();
                if (now - _lastPrune >= PruneInterval)
                {
                    _lastPrune = now;
                    await service.PruneAllExpiredPreviewsAsync(stoppingToken).ConfigureAwait(false);
                    await cleanup.SweepAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogTickFailed(logger, ex);
            }
        }
    }

    private bool IsPreferredEvaluator()
    {
        var peers = discovery.GetPeers();
        for (var i = 0; i < peers.Count; i++)
        {
            var peer = peers[i];
            if (string.CompareOrdinal(peer.Node, replication.NodeId) < 0 && discovery.IsReachable(peer.Node))
            {
                return false;
            }
        }

        return true;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "App rollout background tick failed.")]
    private static partial void LogTickFailed(ILogger logger, Exception exception);
}
