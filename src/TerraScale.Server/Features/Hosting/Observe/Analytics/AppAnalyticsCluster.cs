using TerraScale.Hosting;
using TerraScale.Server.Features.Replication;
using TerraScale.Ui.Runtime;

namespace TerraScale.Server.Features.Hosting.Observe.Analytics;

internal sealed class AppAnalyticsCluster(
    AppAnalyticsConfig config,
    AppAnalyticsStore store,
    AppAnalyticsAggregator aggregator,
    PeerDiscovery discovery,
    AppAnalyticsPeerClient peers,
    TimeProvider timeProvider) : IDisposable
{
    public const int MaxConcurrentReads = 16;

    private readonly SemaphoreSlim _fanOut = new(MaxConcurrentReads, MaxConcurrentReads);

    public void Dispose() => _fanOut.Dispose();

    public ValueTask<AppAnalyticsQueryOutcome> QueryAsync(
        AppKey key,
        string? range,
        string? fromDay,
        string? toDay,
        bool askPeers,
        CancellationToken cancellationToken) =>
        AppAnalyticsWindow.Resolve(range, fromDay, toDay, timeProvider.GetUtcNow()) switch
        {
            AppAnalyticsInvalidRange invalid => ValueTask.FromResult<AppAnalyticsQueryOutcome>(invalid),
            AppAnalyticsWindow window => ReadWindowAsync(key, window, askPeers, cancellationToken),
        };

    public async ValueTask<AppAnalyticsQueryOutcome> ReadWindowAsync(
        AppKey key,
        AppAnalyticsWindow window,
        bool askPeers,
        CancellationToken cancellationToken)
    {
        var listed = discovery.GetPeers();
        var fanOut = askPeers && listed.Count > 0 && await _fanOut.WaitAsync(AppAnalyticsConfig.PeerTimeout, cancellationToken).ConfigureAwait(false);
        var peerTasks = new List<Task<PartialShare>>(listed.Count);
        AppAnalyticsLocalOutcome localOutcome;
        try
        {
            foreach (var peer in listed)
            {
                if (string.Equals(peer.Node, config.Node, StringComparison.Ordinal))
                {
                    continue;
                }

                peerTasks.Add(fanOut
                    ? FetchPartialShareAsync(peer, key, window, cancellationToken)
                    : Task.FromResult(new PartialShare(
                        peer.Node,
                        peer.Region,
                        null,
                        new AppAnalyticsMissingNode(peer.Node, peer.Region, askPeers ? "Read fan-out limit reached." : FirstPaint.PendingReason))));
            }

            localOutcome = await store.ReadLocalAsync(key, window, cancellationToken).ConfigureAwait(false);
            await Task.WhenAll(peerTasks).ConfigureAwait(false);
        }
        finally
        {
            if (fanOut)
            {
                _fanOut.Release();
            }
        }

        if (localOutcome is AppAnalyticsStorageFailure failure)
        {
            return failure;
        }

        var local = localOutcome is AppAnalyticsLocalData data ? data : new AppAnalyticsLocalData();
        var partials = new List<AppAnalyticsPartialResponse>(peerTasks.Count + 1)
        {
            local.ToPartial(config.Node, config.Region),
        };
        var nodes = new List<AppAnalyticsNodeCoverage>(peerTasks.Count + 1)
        {
            new(config.Node, config.Region),
        };
        var missing = new List<AppAnalyticsMissingNode>();
        foreach (var task in peerTasks)
        {
            var share = task.Result;
            if (share.Missing is { } gap)
            {
                missing.Add(gap);
                continue;
            }

            nodes.Add(new AppAnalyticsNodeCoverage(share.Node, share.Region));
            if (share.Partial is { } partial)
            {
                partials.Add(partial);
            }
        }

        nodes.Sort(static (a, b) => string.CompareOrdinal(a.Node, b.Node));
        missing.Sort(static (a, b) => string.CompareOrdinal(a.Node, b.Node));
        var coverage = new AppAnalyticsCoverage(missing.Count == 0, nodes, missing);
        return AppAnalyticsMerge.Merge(key, window, partials, coverage, config.TopItemsLimit);
    }

    public async ValueTask<AppAnalyticsFunnelQueryOutcome> QueryFunnelAsync(
        AppKey key,
        string? dayRaw,
        string? stepsRaw,
        CancellationToken cancellationToken)
    {
        var today = AppAnalyticsWindow.FormatDay(timeProvider.GetUtcNow());
        var day = string.IsNullOrWhiteSpace(dayRaw) ? today : dayRaw.Trim();
        if (!AppAnalyticsWindow.TryParseDay(day, out _))
        {
            return new AppAnalyticsInvalidFunnel("invalid_funnel", "day must be a valid YYYY-MM-DD date.");
        }

        if (!string.Equals(day, today, StringComparison.Ordinal))
        {
            return new AppAnalyticsInvalidFunnel(
                "funnel_day_expired",
                "Exact funnels are only available for the current UTC day because the daily key and per-visitor step sequences are destroyed at day end.");
        }

        if (!AppAnalyticsFunnels.TryParseSteps(stepsRaw, out var steps, out var parseError))
        {
            return parseError!.Value;
        }

        var listed = discovery.GetPeers();
        var fanOut = listed.Count > 0 && await _fanOut.WaitAsync(AppAnalyticsConfig.PeerTimeout, cancellationToken).ConfigureAwait(false);
        var peerTasks = new List<Task<FunnelShare>>(listed.Count);
        IReadOnlyList<AppAnalyticsFunnelVisitorMatch> localMatches;
        try
        {
            foreach (var peer in listed)
            {
                if (string.Equals(peer.Node, config.Node, StringComparison.Ordinal))
                {
                    continue;
                }

                peerTasks.Add(fanOut
                    ? FetchFunnelShareAsync(peer, key, day, steps, cancellationToken)
                    : Task.FromResult(new FunnelShare(
                        peer.Node,
                        peer.Region,
                        null,
                        new AppAnalyticsMissingNode(peer.Node, peer.Region, "Read fan-out limit reached."))));
            }

            localMatches = aggregator.EvaluateFunnelLocal(key, day, steps);
            await Task.WhenAll(peerTasks).ConfigureAwait(false);
        }
        finally
        {
            if (fanOut)
            {
                _fanOut.Release();
            }
        }

        var partials = new List<AppAnalyticsFunnelPartialResponse>(peerTasks.Count + 1)
        {
            new(config.Node, config.Region, day, localMatches),
        };
        var nodes = new List<AppAnalyticsNodeCoverage>(peerTasks.Count + 1)
        {
            new(config.Node, config.Region),
        };
        var missing = new List<AppAnalyticsMissingNode>();
        foreach (var task in peerTasks)
        {
            var share = task.Result;
            if (share.Missing is { } gap)
            {
                missing.Add(gap);
                continue;
            }

            nodes.Add(new AppAnalyticsNodeCoverage(share.Node, share.Region));
            if (share.Partial is { } partial)
            {
                partials.Add(partial);
            }
        }

        nodes.Sort(static (a, b) => string.CompareOrdinal(a.Node, b.Node));
        missing.Sort(static (a, b) => string.CompareOrdinal(a.Node, b.Node));
        var coverage = new AppAnalyticsCoverage(missing.Count == 0, nodes, missing);
        return AppAnalyticsFunnels.MergeAndEvaluate(key, day, steps, partials, coverage);
    }

    private async Task<PartialShare> FetchPartialShareAsync(
        PeerDescriptor peer,
        AppKey key,
        AppAnalyticsWindow window,
        CancellationToken cancellationToken)
    {
        var outcome = await peers.FetchPartialAsync(peer, key, window, AppAnalyticsConfig.PeerTimeout, cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            AppAnalyticsPartialResponse partial => new PartialShare(peer.Node, peer.Region, partial, null),
            AppAnalyticsPeerUnreachable unreachable => new PartialShare(peer.Node, peer.Region, null, new AppAnalyticsMissingNode(peer.Node, peer.Region, unreachable.Reason)),
            AppAnalyticsPeerRejected rejected => new PartialShare(peer.Node, peer.Region, null, new AppAnalyticsMissingNode(peer.Node, peer.Region, rejected.Reason)),
        };
    }

    private async Task<FunnelShare> FetchFunnelShareAsync(
        PeerDescriptor peer,
        AppKey key,
        string day,
        IReadOnlyList<AppAnalyticsFunnelStepInput> steps,
        CancellationToken cancellationToken)
    {
        var outcome = await peers.FetchFunnelAsync(peer, key, day, steps, AppAnalyticsConfig.PeerTimeout, cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            AppAnalyticsFunnelPartialResponse partial => new FunnelShare(peer.Node, peer.Region, partial, null),
            AppAnalyticsPeerUnreachable unreachable => new FunnelShare(peer.Node, peer.Region, null, new AppAnalyticsMissingNode(peer.Node, peer.Region, unreachable.Reason)),
            AppAnalyticsPeerRejected rejected => new FunnelShare(peer.Node, peer.Region, null, new AppAnalyticsMissingNode(peer.Node, peer.Region, rejected.Reason)),
        };
    }

    private readonly record struct PartialShare(string Node, string Region, AppAnalyticsPartialResponse? Partial, AppAnalyticsMissingNode? Missing);

    private readonly record struct FunnelShare(string Node, string Region, AppAnalyticsFunnelPartialResponse? Partial, AppAnalyticsMissingNode? Missing);
}
