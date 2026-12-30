using TerraScale.Hosting;
using TerraScale.Server.Features.Replication;
using TerraScale.Ui.Runtime;

namespace TerraScale.Server.Features.Hosting.Metrics;

internal sealed class AppMetricsCluster(
    AppMetricsConfig config,
    AppMetricsStore store,
    PeerDiscovery discovery,
    AppMetricsPeerClient peers,
    TimeProvider timeProvider) : IDisposable
{
    public const int MaxConcurrentReads = 16;

    private readonly SemaphoreSlim _fanOut = new(MaxConcurrentReads, MaxConcurrentReads);

    public void Dispose() => _fanOut.Dispose();

    public ValueTask<AppMetricsQueryOutcome> QueryAsync(
        AppKey key,
        string? range,
        string? release,
        bool askPeers,
        CancellationToken cancellationToken) =>
        AppMetricsWindow.Resolve(range, timeProvider.GetUtcNow()) switch
        {
            AppMetricsInvalidRange invalid => ValueTask.FromResult<AppMetricsQueryOutcome>(invalid),
            AppMetricsWindow window => ReadWindowAsync(key, window, release, askPeers, cancellationToken),
        };

    public async ValueTask<AppMetricsQueryOutcome> ReadWindowAsync(
        AppKey key,
        AppMetricsWindow window,
        string? release,
        bool askPeers,
        CancellationToken cancellationToken)
    {
        var listed = discovery.GetPeers();
        var started = timeProvider.GetTimestamp();
        var immediate = askPeers && listed.Count > 0 && _fanOut.Wait(0, CancellationToken.None);
        var fanOut = immediate || (askPeers && listed.Count > 0 && await _fanOut.WaitAsync(AppMetricsConfig.PeerTimeout, cancellationToken).ConfigureAwait(false));
        var budget = immediate
            ? AppMetricsConfig.PeerTimeout
            : AppMetricsConfig.PeerTimeout - timeProvider.GetElapsedTime(started);
        var peerTasks = new List<Task<PeerShare>>(listed.Count);
        AppMetricsLocalOutcome localOutcome;
        try
        {
            foreach (var peer in listed)
            {
                if (string.Equals(peer.Node, config.Node, StringComparison.Ordinal))
                {
                    continue;
                }

                peerTasks.Add(fanOut
                    ? FetchPeerShareAsync(peer, key, window, release, budget, cancellationToken)
                    : Task.FromResult(new PeerShare(
                        peer.Node,
                        peer.Region,
                        null,
                        new AppMetricsMissingNode(
                            peer.Node,
                            peer.Region,
                            DateTimeOffset.FromUnixTimeSeconds(window.StartEpoch),
                            askPeers ? "read fan-out limit reached" : FirstPaint.PendingReason))));
            }

            localOutcome = await store.ReadLocalAsync(key, window, release, cancellationToken).ConfigureAwait(false);
            await Task.WhenAll(peerTasks).ConfigureAwait(false);
        }
        finally
        {
            if (fanOut)
            {
                _fanOut.Release();
            }
        }

        if (localOutcome is AppMetricsStorageFailure failure)
        {
            return failure;
        }

        var local = localOutcome is AppMetricsLocalData data ? data : new AppMetricsLocalData();
        var partials = new List<AppMetricsPartialResponse>(peerTasks.Count + 1)
        {
            local.ToPartial(config.Node, config.Region),
        };
        var nodes = new List<AppMetricsNodeCoverage>(peerTasks.Count + 1)
        {
            new(config.Node, config.Region),
        };
        var missing = new List<AppMetricsMissingNode>();
        foreach (var task in peerTasks)
        {
            var share = task.Result;
            if (share.Missing is { } gap)
            {
                missing.Add(gap);
                continue;
            }

            nodes.Add(new AppMetricsNodeCoverage(share.Node, share.Region));
            if (share.Partial is { } partial)
            {
                partials.Add(partial);
            }
        }

        nodes.Sort(static (a, b) => string.CompareOrdinal(a.Node, b.Node));
        missing.Sort(static (a, b) => string.CompareOrdinal(a.Node, b.Node));
        var coverage = new AppMetricsCoverage(missing.Count == 0, nodes, missing);
        return AppMetricsMerge.Merge(key, window, partials, coverage, config.MaxReleasesInResponse);
    }

    public static AppMetricsResponse Merge(
        AppKey key,
        AppMetricsWindow window,
        IReadOnlyList<AppMetricsPartialResponse> partials,
        AppMetricsCoverage coverage,
        int maxReleases = AppMetricsConfig.DefaultMaxReleasesInResponse) =>
        AppMetricsMerge.Merge(key, window, partials, coverage, maxReleases);

    private async Task<PeerShare> FetchPeerShareAsync(
        PeerDescriptor peer,
        AppKey key,
        AppMetricsWindow window,
        string? release,
        TimeSpan budget,
        CancellationToken cancellationToken)
    {
        var outcome = await peers.FetchAsync(peer, key, window, release, budget, cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            AppMetricsPartialResponse partial => new PeerShare(peer.Node, peer.Region, partial, null),
            AppMetricsPeerUnreachable unreachable => new PeerShare(
                peer.Node,
                peer.Region,
                null,
                new AppMetricsMissingNode(peer.Node, peer.Region, DateTimeOffset.FromUnixTimeSeconds(window.StartEpoch), unreachable.Reason)),
            AppMetricsPeerRejected rejected => new PeerShare(
                peer.Node,
                peer.Region,
                null,
                new AppMetricsMissingNode(peer.Node, peer.Region, DateTimeOffset.FromUnixTimeSeconds(window.StartEpoch), rejected.Reason)),
        };
    }

    private readonly record struct PeerShare(
        string Node,
        string Region,
        AppMetricsPartialResponse? Partial,
        AppMetricsMissingNode? Missing);
}
