using TerraScale.Server.Features.Replication;

namespace TerraScale.Server.Features.Analytics;

public sealed partial class AnalyticsCluster
{
    private readonly record struct NodeShare(string Node, string Region, MetricsRollup? Rollup, AnalyticsMissingNode? Missing);

    private async ValueTask<ClusterRollupOutcome> ReadClusterAsync(string projectId, AnalyticsWindow window, string? database, CancellationToken cancellationToken)
    {
        var watermarks = await rollups.ReadWatermarksAsync(cancellationToken);
        return watermarks switch
        {
            AnalyticsStorageFailure failure => failure,
            IReadOnlyDictionary<string, NodeWatermark> found => await ReadClusterAsync(projectId, window, database, found, await rollups.ReadStopsAsync(cancellationToken), cancellationToken),
        };
    }

    private async ValueTask<ClusterRollupOutcome> ReadClusterAsync(
        string projectId,
        AnalyticsWindow window,
        string? database,
        IReadOnlyDictionary<string, NodeWatermark> watermarks,
        NodeStopsOutcome stops,
        CancellationToken cancellationToken) =>
        stops switch
        {
            AnalyticsStorageFailure failure => failure,
            IReadOnlyDictionary<string, NodeStop> found => await ReadClusterAsync(projectId, window, database, ForWindow(window, WithStops(watermarks, found)), cancellationToken),
        };

    private Dictionary<string, NodeWatermark> ForWindow(AnalyticsWindow window, Dictionary<string, NodeWatermark> marks) =>
        window.StepSeconds >= AnalyticsStore.DayStep
            ? DailyMarks(marks, (timeProvider.GetUtcNow() - AnalyticsConfig.ClusterHourRetention).ToUnixTimeSeconds())
            : marks;

    private Dictionary<string, NodeWatermark> WithStops(IReadOnlyDictionary<string, NodeWatermark> watermarks, IReadOnlyDictionary<string, NodeStop> stops)
    {
        var marks = new Dictionary<string, NodeWatermark>(watermarks, StringComparer.Ordinal);
        foreach (var (node, stop) in stops)
        {
            if (string.Equals(node, config.Node, StringComparison.Ordinal)
                || discovery.Find(node) is not null
                || (watermarks.TryGetValue(node, out var mark) && (stop.StoppedAt < mark.PublishedThrough || stop.PublishedThrough < mark.PublishedThrough)))
            {
                continue;
            }

            marks[node] = new NodeWatermark(node, stop.Region, stop.PublishedThrough, stop.PublishedThrough, stop.StoppedAt);
        }

        return marks;
    }

    private async ValueTask<ClusterRollupOutcome> ReadClusterAsync(
        string projectId,
        AnalyticsWindow window,
        string? database,
        IReadOnlyDictionary<string, NodeWatermark> published,
        CancellationToken cancellationToken)
    {
        var hourly = window.Table == AnalyticsWindow.HourTable;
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
        var started = timeProvider.GetTimestamp();
        var immediate = listed.Count > 0 && _fanOut.Wait(0, CancellationToken.None);
        var fanOut = immediate || (listed.Count > 0 && await _fanOut.WaitAsync(AnalyticsConfig.PeerTimeout, cancellationToken));
        var budget = immediate ? AnalyticsConfig.PeerTimeout : AnalyticsConfig.PeerTimeout - timeProvider.GetElapsedTime(started);
        var shares = new List<Task<NodeShare>>(listed.Count + 1)
        {
            LocalShareAsync(projectId, Remaining(window, hourly, published, config.Node), database, cancellationToken),
        };
        try
        {
            foreach (var peer in listed)
            {
                var remaining = Remaining(window, hourly, published, peer.Node);
                shares.Add(fanOut
                    ? PeerShareAsync(peer, projectId, remaining, database, budget, cancellationToken)
                    : Task.FromResult(new NodeShare(peer.Node, peer.Region, null, Missing(peer.Node, peer.Region, remaining, $"{config.Node} stayed at its limit of {MaxConcurrentReads} concurrent cluster analytics reads for the whole {AnalyticsConfig.PeerTimeout.TotalSeconds:0} s read budget"))));
            }

            await Task.WhenAll(shares);
        }
        finally
        {
            if (fanOut)
            {
                _fanOut.Release();
            }
        }

        var missing = new List<AnalyticsMissingNode>();
        foreach (var share in shares)
        {
            var (node, region, rollup, absent) = share.Result;
            if (absent is { } gap)
            {
                missing.Add(gap);
                continue;
            }

            nodes.TryAdd(node, new AnalyticsNodeCoverage(node, region));
            if (rollup is { } found)
            {
                accumulator.AddRollup(found);
            }
        }

        foreach (var (node, mark) in published)
        {
            if (!string.Equals(node, config.Node, StringComparison.Ordinal)
                && discovery.Find(node) is null
                && Removed(window, hourly, mark) is { } gap)
            {
                missing.Add(gap);
            }
        }

        missing.Sort(static (a, b) => string.CompareOrdinal(a.Node, b.Node));
        return new ClusterRollup(accumulator.Build(), new AnalyticsCoverage(missing.Count == 0, [.. nodes.Values], missing));
    }

    private static AnalyticsMissingNode? Removed(AnalyticsWindow window, bool hourly, NodeWatermark mark)
    {
        if (mark.StoppedAt is not { } stopped)
        {
            return window.StartEpoch < mark.PublishedThrough + AnalyticsStore.HourStep
                ? new AnalyticsMissingNode(mark.Node, mark.Region, DateTimeOffset.FromUnixTimeSeconds(mark.PublishedThrough), "the node is no longer configured; traffic it served after its last published hour is not known")
                : null;
        }

        return !hourly && window.StartEpoch < stopped
            ? new AnalyticsMissingNode(mark.Node, mark.Region, DateTimeOffset.FromUnixTimeSeconds(window.StartEpoch), "the node is no longer configured; it published its traffic up to its stop as hourly totals, which a by-minute view cannot place")
            : null;
    }

    private static Dictionary<string, NodeWatermark> DailyMarks(Dictionary<string, NodeWatermark> published, long hourHorizon)
    {
        var marks = new Dictionary<string, NodeWatermark>(published.Count, StringComparer.Ordinal);
        foreach (var (node, mark) in published)
        {
            var days = AnalyticsWindow.Floor(Math.Min(mark.DaysPublishedThrough, mark.PublishedThrough), AnalyticsStore.DayStep);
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
            var hours = await rollups.ReadRollupsAsync(projectId, AnalyticsStore.HourStep, window.StartEpoch, long.MaxValue, null, cancellationToken);
            return Accept(hours, published, static mark => (long.MinValue, mark.PublishedThrough), accepted);
        }

        var days = await rollups.ReadRollupsAsync(projectId, AnalyticsStore.DayStep, window.StartEpoch, long.MaxValue, null, cancellationToken);
        if (Accept(days, published, static mark => (long.MinValue, mark.DaysPublishedThrough), accepted) is { } dayFailure)
        {
            return dayFailure;
        }

        foreach (var mark in published.Values)
        {
            var from = Math.Max(window.StartEpoch, mark.DaysPublishedThrough);
            var hours = await rollups.ReadRollupsAsync(projectId, AnalyticsStore.HourStep, from, mark.PublishedThrough, mark.Node, cancellationToken);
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
    {
        (IReadOnlyList<RollupDocument> Documents, AnalyticsStorageFailure? Failure) outcome = read switch
        {
            IReadOnlyList<RollupDocument> documents => (documents, null),
            AnalyticsStorageFailure failure => ([], failure),
        };
        Keep(outcome.Documents, published, range, accepted);
        return outcome.Failure;
    }

    private static void Keep(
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
    }

    private static AnalyticsWindow Remaining(AnalyticsWindow window, bool hourly, IReadOnlyDictionary<string, NodeWatermark> published, string node) =>
        window with
        {
            StartEpoch = hourly && published.TryGetValue(node, out var mark) && mark.PublishedThrough > window.StartEpoch ? mark.PublishedThrough : window.StartEpoch,
            EndEpoch = long.MaxValue,
        };

    private async Task<NodeShare> LocalShareAsync(string projectId, AnalyticsWindow window, string? database, CancellationToken cancellationToken)
    {
        var local = await store.LocalRollupAsync(projectId, window, database, cancellationToken);
        return local switch
        {
            MetricsRollup rollup => new NodeShare(config.Node, config.Region, rollup, null),
            AnalyticsStorageFailure failure => new NodeShare(config.Node, config.Region, null, Missing(config.Node, config.Region, window, failure.Message)),
        };
    }

    private async Task<NodeShare> PeerShareAsync(PeerDescriptor peer, string projectId, AnalyticsWindow window, string? database, TimeSpan budget, CancellationToken cancellationToken)
    {
        if (!discovery.IsReachable(peer.Node))
        {
            return new NodeShare(peer.Node, peer.Region, null, Missing(peer.Node, peer.Region, window, "the node is unreachable"));
        }

        var fetched = await peers.FetchAsync(peer, projectId, window, database, budget, cancellationToken);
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
            if (RollupValues.ToTotals(bucket.Values ?? []) is { } values && bucket.Bucket >= first)
            {
                RollupAccumulator.Into(series, window.Floor(bucket.Bucket)).Add(values);
                totals.Add(values);
            }
        }

        foreach (var group in partial.Endpoints ?? [])
        {
            if (RollupValues.ToTotals(group.Values ?? []) is { } values && group.Group is { Length: > 0 } name)
            {
                RollupAccumulator.Into(endpoints, name).Add(values);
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

        public static MetricTotals Into<TKey>(Dictionary<TKey, MetricTotals> map, TKey key)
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
