using TerraScale.Hosting;
using TerraScale.Server.Features.Replication;

namespace TerraScale.Server.Features.Hosting.Observe.CustomMetrics;

internal sealed class CustomMetricsCluster(
    CustomMetricsConfig config,
    CustomMetricsStore store,
    PeerDiscovery discovery,
    CustomMetricsPeerClient peers,
    TimeProvider timeProvider) : IDisposable
{
    public const int MaxConcurrentReads = 16;

    private readonly SemaphoreSlim _fanOut = new(MaxConcurrentReads, MaxConcurrentReads);

    public void Dispose() => _fanOut.Dispose();

    public ValueTask<CustomMetricsQueryOutcome> QueryAsync(
        AppKey key,
        string? range,
        string? nameFilter,
        IReadOnlyList<KeyValuePair<string, string>> tagFilters,
        CancellationToken cancellationToken) =>
        CustomMetricsWindow.Resolve(range, timeProvider.GetUtcNow()) switch
        {
            CustomMetricsInvalidRange invalid => ValueTask.FromResult<CustomMetricsQueryOutcome>(invalid),
            CustomMetricsWindow window => ReadWindowAsync(key, window, nameFilter, tagFilters, cancellationToken),
        };

    public async ValueTask<CustomMetricsQueryOutcome> ReadWindowAsync(
        AppKey key,
        CustomMetricsWindow window,
        string? nameFilter,
        IReadOnlyList<KeyValuePair<string, string>> tagFilters,
        CancellationToken cancellationToken)
    {
        var listed = discovery.GetPeers();
        var started = timeProvider.GetTimestamp();
        var immediate = listed.Count > 0 && _fanOut.Wait(0, CancellationToken.None);
        var fanOut = immediate || (listed.Count > 0 && await _fanOut.WaitAsync(CustomMetricsConfig.PeerTimeout, cancellationToken).ConfigureAwait(false));
        var budget = immediate
            ? CustomMetricsConfig.PeerTimeout
            : CustomMetricsConfig.PeerTimeout - timeProvider.GetElapsedTime(started);

        var peerTasks = new List<Task<PeerShare>>(listed.Count);
        CustomMetricsLocalOutcome localOutcome;
        try
        {
            foreach (var peer in listed)
            {
                if (string.Equals(peer.Node, config.Node, StringComparison.Ordinal))
                {
                    continue;
                }

                peerTasks.Add(fanOut
                    ? FetchPeerShareAsync(peer, key, window, nameFilter, budget, cancellationToken)
                    : Task.FromResult(new PeerShare(
                        peer.Node,
                        peer.Region,
                        null,
                        new AppCustomMetricsMissingNode(
                            peer.Node,
                            peer.Region,
                            DateTimeOffset.FromUnixTimeSeconds(window.StartEpoch),
                            "read fan-out limit reached"))));
            }

            localOutcome = await store.ReadLocalAsync(key, window, nameFilter, cancellationToken).ConfigureAwait(false);
            await Task.WhenAll(peerTasks).ConfigureAwait(false);
        }
        finally
        {
            if (fanOut)
            {
                _fanOut.Release();
            }
        }

        if (localOutcome is CustomMetricsStorageFailure failure)
        {
            return failure;
        }

        var local = localOutcome is CustomMetricsLocalData data ? data : new CustomMetricsLocalData();
        var partials = new List<CustomMetricsPartialResponse>(peerTasks.Count + 1)
        {
            local.ToPartial(config.Node, config.Region),
        };
        var nodes = new List<AppCustomMetricsNodeCoverage>(peerTasks.Count + 1)
        {
            new(config.Node, config.Region),
        };
        var missing = new List<AppCustomMetricsMissingNode>();

        foreach (var task in peerTasks)
        {
            var share = task.Result;
            if (share.Missing is { } gap)
            {
                missing.Add(gap);
                continue;
            }

            nodes.Add(new AppCustomMetricsNodeCoverage(share.Node, share.Region));
            if (share.Partial is { } partial)
            {
                partials.Add(partial);
            }
        }

        nodes.Sort(static (a, b) => string.CompareOrdinal(a.Node, b.Node));
        missing.Sort(static (a, b) => string.CompareOrdinal(a.Node, b.Node));
        var coverage = new AppCustomMetricsCoverage(missing.Count == 0, nodes, missing);
        return CustomMetricsMerge.Merge(key, window, partials, tagFilters, coverage);
    }

    private async Task<PeerShare> FetchPeerShareAsync(
        PeerDescriptor peer,
        AppKey key,
        CustomMetricsWindow window,
        string? nameFilter,
        TimeSpan budget,
        CancellationToken cancellationToken)
    {
        var outcome = await peers.FetchAsync(peer, key, window, nameFilter, budget, cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            CustomMetricsPartialResponse partial => new PeerShare(peer.Node, peer.Region, partial, null),
            CustomMetricsPeerUnreachable unreachable => new PeerShare(
                peer.Node,
                peer.Region,
                null,
                new AppCustomMetricsMissingNode(peer.Node, peer.Region, DateTimeOffset.FromUnixTimeSeconds(window.StartEpoch), unreachable.Reason)),
            CustomMetricsPeerRejected rejected => new PeerShare(
                peer.Node,
                peer.Region,
                null,
                new AppCustomMetricsMissingNode(peer.Node, peer.Region, DateTimeOffset.FromUnixTimeSeconds(window.StartEpoch), rejected.Reason)),
        };
    }

    private readonly record struct PeerShare(
        string Node,
        string Region,
        CustomMetricsPartialResponse? Partial,
        AppCustomMetricsMissingNode? Missing);
}
