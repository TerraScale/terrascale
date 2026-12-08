using TerraScale.Server.Features.Replication;

namespace TerraScale.Server.Features.Analytics;

public sealed record AnalyticsNodeCoverage(string Node, string Region);

public sealed record AnalyticsMissingNode(string Node, string Region, DateTimeOffset Since, string Reason);

public sealed record AnalyticsCoverage(
    bool Complete,
    IReadOnlyList<AnalyticsNodeCoverage> Nodes,
    IReadOnlyList<AnalyticsMissingNode> Missing);

public sealed record ClusterRollup(MetricsRollup Rollup, AnalyticsCoverage Coverage);

public readonly union ClusterRollupOutcome(ClusterRollup, AnalyticsStorageFailure);

public sealed partial class AnalyticsCluster(
    AnalyticsConfig config,
    AnalyticsStore store,
    AnalyticsRollupStore rollups,
    PeerDiscovery discovery,
    AnalyticsPeerClient peers,
    TimeProvider timeProvider)
{
    private readonly record struct NodeShare(string Node, string Region, MetricsRollup? Rollup, AnalyticsMissingNode? Missing);

    public async ValueTask<AnalyticsQueryOutcome> QueryAnalyticsAsync(string projectId, string? range, string? database, CancellationToken cancellationToken) =>
        AnalyticsWindow.Resolve(range, timeProvider.GetUtcNow()) switch
        {
            AnalyticsInvalidRange invalid => invalid,
            AnalyticsWindow window => await BuildAnalyticsAsync(projectId, window, database, cancellationToken),
        };

    public async ValueTask<MetricsSummaryOutcome> QuerySummaryAsync(string projectId, string? range, CancellationToken cancellationToken) =>
        AnalyticsWindow.Resolve(range, timeProvider.GetUtcNow()) switch
        {
            AnalyticsInvalidRange invalid => invalid,
            AnalyticsWindow window => await BuildSummaryAsync(projectId, window, cancellationToken),
        };

    public async ValueTask<ClusterRollupOutcome> RollupAsync(string projectId, AnalyticsWindow window, string? database, CancellationToken cancellationToken)
    {
        var hourly = window.Table == AnalyticsWindow.HourTable;
        var watermarks = await rollups.ReadWatermarksAsync(cancellationToken);
        if (watermarks is AnalyticsStorageFailure readFailure)
        {
            return readFailure;
        }

        IReadOnlyDictionary<string, NodeWatermark> published = watermarks switch
        {
            IReadOnlyDictionary<string, NodeWatermark> found => window.StepSeconds >= AnalyticsStore.DayStep
                ? DailyMarks(found, (timeProvider.GetUtcNow() - AnalyticsConfig.ClusterHourRetention).ToUnixTimeSeconds())
                : found,
            AnalyticsStorageFailure => new Dictionary<string, NodeWatermark>(StringComparer.Ordinal),
        };

        var accumulator = new RollupAccumulator(window);
        var nodes = new SortedDictionary<string, AnalyticsNodeCoverage>(StringComparer.Ordinal);
        if (hourly)
        {
            var documents = new List<RollupDocument>();
            if (await PublishedDocumentsAsync(projectId, window, published, documents, cancellationToken) is { } documentFailure)
            {
                return documentFailure;
            }

            foreach (var document in documents)
            {
                accumulator.AddDocument(document, database);
                nodes.TryAdd(document.Node, new AnalyticsNodeCoverage(document.Node, document.Region));
            }
        }

        var listed = discovery.GetPeers();
        var shares = new List<Task<NodeShare>>
        {
            LocalShareAsync(projectId, Remaining(window, hourly, published, config.Node), database, cancellationToken),
        };
        foreach (var peer in listed)
        {
            shares.Add(PeerShareAsync(peer, projectId, Remaining(window, hourly, published, peer.Node), database, cancellationToken));
        }

        var missing = new List<AnalyticsMissingNode>();
        foreach (var share in await Task.WhenAll(shares))
        {
            if (share.Missing is { } absent)
            {
                missing.Add(absent);
                continue;
            }

            nodes.TryAdd(share.Node, new AnalyticsNodeCoverage(share.Node, share.Region));
            if (share.Rollup is { } rollup)
            {
                accumulator.AddRollup(rollup);
            }
        }

        missing.Sort(static (a, b) => string.CompareOrdinal(a.Node, b.Node));
        return new ClusterRollup(accumulator.Build(), new AnalyticsCoverage(missing.Count == 0, [.. nodes.Values], missing));
    }

    private static Dictionary<string, NodeWatermark> DailyMarks(IReadOnlyDictionary<string, NodeWatermark> published, long hourHorizon)
    {
        var marks = new Dictionary<string, NodeWatermark>(published.Count, StringComparer.Ordinal);
        foreach (var (node, mark) in published)
        {
            var days = Math.Min(mark.DaysPublishedThrough, mark.PublishedThrough);
            marks[node] = mark with { DaysPublishedThrough = days, PublishedThrough = days >= hourHorizon ? mark.PublishedThrough : days };
        }

        return marks;
    }

    private async ValueTask<AnalyticsStorageFailure?> PublishedDocumentsAsync(
        string projectId,
        AnalyticsWindow window,
        IReadOnlyDictionary<string, NodeWatermark> published,
        List<RollupDocument> accepted,
        CancellationToken cancellationToken)
    {
        if (window.StepSeconds < AnalyticsStore.DayStep)
        {
            var hours = await rollups.ReadRollupsAsync(projectId, AnalyticsStore.HourStep, window.StartEpoch, window.EndEpoch, null, cancellationToken);
            return Accept(hours, published, static mark => (long.MinValue, mark.PublishedThrough), accepted);
        }

        var days = await rollups.ReadRollupsAsync(projectId, AnalyticsStore.DayStep, window.StartEpoch, window.EndEpoch, null, cancellationToken);
        if (Accept(days, published, static mark => (long.MinValue, mark.DaysPublishedThrough), accepted) is { } dayFailure)
        {
            return dayFailure;
        }

        foreach (var mark in published.Values)
        {
            var from = Math.Max(window.StartEpoch, mark.DaysPublishedThrough);
            var to = Math.Min(window.EndEpoch, mark.PublishedThrough);
            var hours = await rollups.ReadRollupsAsync(projectId, AnalyticsStore.HourStep, from, to, mark.Node, cancellationToken);
            if (Accept(hours, published, static mark => (mark.DaysPublishedThrough, mark.PublishedThrough), accepted) is { } hourFailure)
            {
                return hourFailure;
            }
        }

        return null;
    }

    private static AnalyticsStorageFailure? Accept(
        RollupDocumentsOutcome read,
        IReadOnlyDictionary<string, NodeWatermark> published,
        Func<NodeWatermark, (long From, long To)> range,
        List<RollupDocument> accepted)
        => read switch
        {
            AnalyticsStorageFailure failure => failure,
            IReadOnlyList<RollupDocument> documents => Keep(documents, published, range, accepted),
        };

    private static AnalyticsStorageFailure? Keep(
        IReadOnlyList<RollupDocument> documents,
        IReadOnlyDictionary<string, NodeWatermark> published,
        Func<NodeWatermark, (long From, long To)> range,
        List<RollupDocument> accepted)
    {
        foreach (var document in documents)
        {
            if (published.TryGetValue(document.Node, out var mark)
                && range(mark) is var (from, to)
                && document.BucketEpoch >= from
                && document.BucketEpoch < to)
            {
                accepted.Add(document);
            }
        }

        return null;
    }

    private static AnalyticsWindow Remaining(AnalyticsWindow window, bool hourly, IReadOnlyDictionary<string, NodeWatermark> published, string node) =>
        hourly && published.TryGetValue(node, out var mark) && mark.PublishedThrough > window.StartEpoch
            ? window with { StartEpoch = Math.Min(mark.PublishedThrough, window.EndEpoch) }
            : window;

    private async Task<NodeShare> LocalShareAsync(string projectId, AnalyticsWindow window, string? database, CancellationToken cancellationToken)
    {
        if (window.StartEpoch >= window.EndEpoch)
        {
            return new NodeShare(config.Node, config.Region, null, null);
        }

        var local = await store.LocalRollupAsync(projectId, window, database, cancellationToken);
        return local switch
        {
            MetricsRollup rollup => new NodeShare(config.Node, config.Region, rollup, null),
            AnalyticsStorageFailure failure => new NodeShare(config.Node, config.Region, null, Missing(config.Node, config.Region, window, failure.Message)),
        };
    }

    private async Task<NodeShare> PeerShareAsync(PeerDescriptor peer, string projectId, AnalyticsWindow window, string? database, CancellationToken cancellationToken)
    {
        if (window.StartEpoch >= window.EndEpoch)
        {
            return new NodeShare(peer.Node, peer.Region, null, null);
        }

        if (!discovery.IsReachable(peer.Node))
        {
            return new NodeShare(peer.Node, peer.Region, null, Missing(peer.Node, peer.Region, window, "the node is unreachable"));
        }

        var fetched = await peers.FetchAsync(peer, projectId, window, database, cancellationToken);
        return fetched switch
        {
            AnalyticsPartialResponse partial => new NodeShare(peer.Node, peer.Region, FromPartial(window, partial), null),
            PeerUnreachable unreachable => new NodeShare(peer.Node, peer.Region, null, Missing(peer.Node, peer.Region, window, unreachable.Reason)),
            PeerRejected rejected => new NodeShare(peer.Node, peer.Region, null, Missing(peer.Node, peer.Region, window, rejected.Reason)),
        };
    }

    private static AnalyticsMissingNode Missing(string node, string region, AnalyticsWindow window, string reason) =>
        new(node, region, DateTimeOffset.FromUnixTimeSeconds(window.StartEpoch), reason);

    public static AnalyticsPartialResponse ToPartial(string node, string region, MetricsRollup rollup)
    {
        ArgumentNullException.ThrowIfNull(rollup);
        return new AnalyticsPartialResponse(
            node,
            region,
            [.. rollup.Series.OrderBy(static pair => pair.Key).Select(static pair => new AnalyticsPartialBucket(pair.Key, RollupValues.FromTotals(pair.Value)))],
            [.. rollup.Endpoints.OrderBy(static pair => pair.Key, StringComparer.Ordinal).Select(static pair => new AnalyticsPartialGroup(pair.Key, RollupValues.FromTotals(pair.Value)))]);
    }

    private static MetricsRollup FromPartial(AnalyticsWindow window, AnalyticsPartialResponse partial)
    {
        var series = new Dictionary<long, MetricTotals>();
        var endpoints = new Dictionary<string, MetricTotals>(StringComparer.Ordinal);
        var totals = new MetricTotals();
        var first = window.Floor(window.StartEpoch);
        foreach (var bucket in partial.Series ?? [])
        {
            if (RollupValues.ToTotals(bucket.Values ?? []) is { } values && bucket.Bucket >= first && bucket.Bucket < window.EndEpoch)
            {
                series[window.Floor(bucket.Bucket)] = values;
                totals.Add(values);
            }
        }

        foreach (var group in partial.Endpoints ?? [])
        {
            if (RollupValues.ToTotals(group.Values ?? []) is { } values && group.Group is { Length: > 0 } name)
            {
                endpoints[name] = values;
            }
        }

        return new MetricsRollup(window, totals, series, endpoints);
    }

    private sealed class RollupAccumulator(AnalyticsWindow window)
    {
        private readonly Dictionary<long, MetricTotals> _series = [];
        private readonly Dictionary<string, MetricTotals> _endpoints = new(StringComparer.Ordinal);
        private readonly MetricTotals _totals = new();

        public void AddDocument(RollupDocument document, string? database)
        {
            foreach (var cell in document.Cells)
            {
                if (database is null || string.Equals(cell.Database, database, StringComparison.Ordinal))
                {
                    AnalyticsStore.Accumulate(window, _series, _endpoints, _totals, document.BucketEpoch, cell.EndpointGroup, cell.Totals);
                }
            }
        }

        public void AddRollup(MetricsRollup rollup)
        {
            foreach (var (bucket, values) in rollup.Series)
            {
                Into(_series, window.Floor(bucket)).Add(values);
            }

            foreach (var (group, values) in rollup.Endpoints)
            {
                Into(_endpoints, group).Add(values);
            }

            _totals.Add(rollup.Totals);
        }

        public MetricsRollup Build() => new(window, _totals, _series, _endpoints);

        private static MetricTotals Into<TKey>(Dictionary<TKey, MetricTotals> map, TKey key)
            where TKey : notnull
        {
            if (!map.TryGetValue(key, out var found))
            {
                found = new MetricTotals();
                map[key] = found;
            }

            return found;
        }
    }
}
