using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Rollouts;

public readonly record struct ClusterWindowSample(
    AppWindowSample Target,
    AppWindowSample Baseline,
    int NodesReporting);

public interface IRolloutPeerStatsClient
{
    ValueTask<ClusterWindowSample> GatherAsync(
        AppKey key,
        string targetVersion,
        string previousVersion,
        int windowSeconds,
        CancellationToken cancellationToken);
}
