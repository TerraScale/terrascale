using TerraScale.Server.Features.Replication;

namespace TerraScale.Server.Features.Analytics;

public sealed partial class AnalyticsCluster
{
    private readonly record struct NodeShare(string Node, string Region, MetricsRollup? Rollup, AnalyticsMissingNode? Missing);

    private async ValueTask<ClusterRollupOutcome> ReadClusterAsync(string projectId, AnalyticsWindow window, string? database, CancellationToken cancellationToken)
    {
        var watermarksTask = rollups.ReadWatermarksAsync(cancellationToken).AsTask();
        var stopsTask = rollups.ReadStopsAsync(cancellationToken).AsTask();
        await Task.WhenAll(watermarksTask, stopsTask);
        return await watermarksTask switch
        {
            AnalyticsStorageFailure failure => failure,
            IReadOnlyDictionary<string, NodeWatermark> found => await ReadClusterAsync(projectId, window, database, found, await stopsTask, cancellationToken),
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
        var accumulator = new MetricsRollup(window) { NamesSince = store.NamesSince, Now = timeProvider.GetUtcNow().ToUnixTimeSeconds() };
        var nodes = new SortedDictionary<string, AnalyticsNodeCoverage>(StringComparer.Ordinal);
        var listed = discovery.GetPeers();
        var started = timeProvider.GetTimestamp();
        var immediate = listed.Count > 0 && _fanOut.Wait(0, CancellationToken.None);
        var fanOut = immediate || (listed.Count > 0 && await _fanOut.WaitAsync(AnalyticsConfig.PeerTimeout, cancellationToken));
        var budget = immediate ? AnalyticsConfig.PeerTimeout : AnalyticsConfig.PeerTimeout - timeProvider.GetElapsedTime(started);
        var shares = new List<Task<NodeShare>>(listed.Count + 1);
        AnalyticsStorageFailure? documentFailure;
        try
        {
            foreach (var peer in listed)
            {
                var remaining = Remaining(window, hourly, published, peer.Node);
                shares.Add(fanOut
                    ? PeerShareAsync(peer, projectId, remaining, database, budget, cancellationToken)
                    : Task.FromResult(new NodeShare(peer.Node, peer.Region, null, Missing(peer.Node, peer.Region, remaining, $"{config.Node} stayed at its limit of {MaxConcurrentReads} concurrent cluster analytics reads for the whole {AnalyticsConfig.PeerTimeout.TotalSeconds:0} s read budget"))));
            }

            shares.Add(LocalShareAsync(projectId, Remaining(window, hourly, published, config.Node), database, cancellationToken));
            documentFailure = hourly
                ? await ReadPublishedAsync(projectId, database, published, accumulator, nodes, cancellationToken)
                : null;
            await Task.WhenAll(shares);
        }
        finally
        {
            if (fanOut)
            {
                _fanOut.Release();
            }
        }

        if (documentFailure is { } failure) { return failure; }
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
        return new ClusterRollup(accumulator, new AnalyticsCoverage(missing.Count == 0, [.. nodes.Values], missing));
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

    private async ValueTask<AnalyticsStorageFailure?> ReadPublishedAsync(
        string projectId,
        string? database,
        IReadOnlyDictionary<string, NodeWatermark> published,
        MetricsRollup accumulator,
        SortedDictionary<string, AnalyticsNodeCoverage> nodes,
        CancellationToken cancellationToken)
    {
        var window = accumulator.Window;
        var daily = window.StepSeconds == AnalyticsStore.DayStep;
        var lastDay = long.MinValue;
        var firstHour = long.MaxValue;
        var lastHour = long.MinValue;
        foreach (var mark in published.Values)
        {
            var from = daily ? Math.Max(window.StartEpoch, mark.DaysPublishedThrough) : window.StartEpoch;
            lastDay = Math.Max(lastDay, Math.Min(mark.DaysPublishedThrough, window.EndEpoch));
            if (from < mark.PublishedThrough)
            {
                firstHour = Math.Min(firstHour, from);
                lastHour = Math.Max(lastHour, Math.Min(mark.PublishedThrough, window.EndEpoch));
            }
        }

        var readDays = daily && window.StartEpoch < lastDay;
        var readHours = firstHour < lastHour;
        if (readDays && readHours)
        {
            var daysTask = rollups.ReadRollupsAsync(projectId, AnalyticsStore.DayStep, window.StartEpoch, lastDay, null, database, cancellationToken).AsTask();
            var hoursTask = rollups.ReadRollupsAsync(projectId, AnalyticsStore.HourStep, firstHour, lastHour, null, database, cancellationToken).AsTask();
            await Task.WhenAll(daysTask, hoursTask);
            if (AddPublished(await daysTask, true, published, accumulator, nodes, database is null) is { } failure)
            {
                return failure;
            }

            return AddPublished(await hoursTask, false, published, accumulator, nodes, database is null);
        }

        if (readDays)
        {
            var days = await rollups.ReadRollupsAsync(projectId, AnalyticsStore.DayStep, window.StartEpoch, lastDay, null, database, cancellationToken);
            if (AddPublished(days, true, published, accumulator, nodes, database is null) is { } failure)
            {
                return failure;
            }
        }

        if (!readHours) { return null; }
        var hours = await rollups.ReadRollupsAsync(projectId, AnalyticsStore.HourStep, firstHour, lastHour, null, database, cancellationToken);
        return AddPublished(hours, false, published, accumulator, nodes, database is null);
    }

    private static AnalyticsStorageFailure? AddPublished(
        RollupDocumentsOutcome read,
        bool days,
        IReadOnlyDictionary<string, NodeWatermark> published,
        MetricsRollup accumulator,
        SortedDictionary<string, AnalyticsNodeCoverage> nodes,
        bool wholeProject)
    {
        (IReadOnlyList<RollupDocument> Documents, AnalyticsStorageFailure? Failure) outcome = read switch
        {
            IReadOnlyList<RollupDocument> documents => (documents, null),
            AnalyticsStorageFailure failure => ([], failure),
        };
        foreach (var document in outcome.Documents)
        {
            if (!published.TryGetValue(document.Node, out var mark)
                || document.BucketEpoch >= (days ? mark.DaysPublishedThrough : mark.PublishedThrough)
                || (!days && accumulator.Window.StepSeconds == AnalyticsStore.DayStep && document.BucketEpoch < mark.DaysPublishedThrough))
            {
                continue;
            }

            foreach (var cell in document.Cells)
            {
                if (wholeProject && cell.EndpointGroup.StartsWith(EndpointNames.SummaryPrefix))
                {
                    continue;
                }

                accumulator.Add(document.BucketEpoch, cell.EndpointGroup, cell.Totals);
            }

            nodes.TryAdd(document.Node, new AnalyticsNodeCoverage(document.Node, document.Region));
        }

        return outcome.Failure;
    }

    private static AnalyticsWindow Remaining(AnalyticsWindow window, bool hourly, IReadOnlyDictionary<string, NodeWatermark> published, string node) =>
        hourly && published.TryGetValue(node, out var mark) && mark.PublishedThrough > window.StartEpoch
            ? window with { StartEpoch = Math.Min(mark.PublishedThrough, window.EndEpoch) }
            : window;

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
            AnalyticsPartialResponse partial => FromPartial(peer, window, partial),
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
            [.. rollup.Series.OrderBy(static pair => pair.Key).Select(pair => new AnalyticsPartialBucket(pair.Key, RollupValues.FromTotals(pair.Value, trim: true), rollup.MessagingAt(pair.Key)))],
            [.. rollup.Endpoints.OrderBy(static pair => pair.Key, StringComparer.Ordinal).Select(static pair => new AnalyticsPartialGroup(pair.Key, RollupValues.FromTotals(pair.Value, trim: true)))])
        {
            NotRecordedThrough = rollup.NotRecordedThrough,
        };
    }

    private static NodeShare FromPartial(PeerDescriptor peer, AnalyticsWindow window, AnalyticsPartialResponse partial)
    {
        var rollup = new MetricsRollup(window);
        var first = window.Floor(window.StartEpoch);
        foreach (var bucket in partial.Series ?? [])
        {
            if (bucket.Bucket < first || bucket.Bucket >= window.EndEpoch)
            {
                return new NodeShare(peer.Node, peer.Region, null, Missing(peer.Node, peer.Region, window, "the peer included traffic outside the requested time window"));
            }

            if (RollupValues.ToTotals(bucket.Values ?? []) is { } values)
            {
                rollup.AddBucket(bucket.Bucket, values);
                if (bucket.Messaging is { } traffic)
                {
                    if (traffic.QueueRequests < 0 || traffic.RealtimeRequests < 0 || traffic.Errors < 0 || traffic.BytesOut < 0
                        || traffic.QueueRequests > values.Requests - traffic.RealtimeRequests || traffic.Errors > values.Errors || traffic.BytesOut > values.BytesOut)
                    {
                        return new NodeShare(peer.Node, peer.Region, null, Missing(peer.Node, peer.Region, window, "the peer included invalid messaging totals"));
                    }

                    rollup.AddMessaging(window.Floor(bucket.Bucket), traffic);
                }
            }
        }

        foreach (var group in partial.Endpoints ?? [])
        {
            if (RollupValues.ToTotals(group.Values ?? []) is { } values && group.Group is { Length: > 0 } name)
            {
                rollup.AddEndpoint(name, values);
                if (EndpointNames.IsLegacy(name))
                {
                    rollup.NoteNotRecorded(partial.NotRecordedThrough);
                }
            }
        }

        return new NodeShare(peer.Node, peer.Region, rollup, null);
    }
}
