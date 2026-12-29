namespace TerraScale.Server.Features.Analytics;

public sealed partial class AnalyticsCluster
{
    private static ProjectAnalyticsResponse ToAnalytics(string projectId, string? database, ClusterRollup cluster, StorageBreakdown storage, EndpointNames names)
    {
        var rollup = cluster.Rollup;
        var totals = rollup.Totals;
        var end = rollup.Window.EndEpoch;
        var capacity = (int)((end - rollup.Window.StartEpoch) / rollup.Window.StepSeconds);
        var series = new List<AnalyticsSeriesPoint>(capacity);
        for (var bucket = rollup.Window.StartEpoch; bucket < end; bucket += rollup.Window.StepSeconds)
        {
            if (rollup.Series.TryGetValue(bucket, out var point))
            {
                var (p50, p95, p99, timed) = LatencyHistogram.Percentiles(point);
                series.Add(new AnalyticsSeriesPoint(
                    DateTimeOffset.FromUnixTimeSeconds(bucket),
                    point.Requests,
                    point.Errors,
                    point.BytesIn,
                    point.BytesOut,
                    p50,
                    p95,
                    p99)
                {
                    Status2xx = point.Status2xx,
                    Status4xx = point.Status4xx,
                    Status5xx = point.Status5xx,
                    ClientClosed = point.ClientClosed,
                    LatencySamples = timed,
                    Messaging = rollup.MessagingAt(bucket),
                });
            }
            else
            {
                series.Add(new AnalyticsSeriesPoint(
                    DateTimeOffset.FromUnixTimeSeconds(bucket),
                    0,
                    0,
                    0,
                    0,
                    0,
                    0,
                    0));
            }
        }

        var recordedFrom = rollup.NotRecordedUndated || rollup.NotRecordedThrough is not { } through
            ? (DateTimeOffset?)null
            : DateTimeOffset.FromUnixTimeSeconds(through);
        var groups = new Dictionary<string, MetricTotals>(StringComparer.Ordinal);
        var routes = new List<RouteBreakdownItem>(rollup.Endpoints.Count);
        foreach (var (key, values) in rollup.Endpoints)
        {
            if (values.IsEmpty)
            {
                continue;
            }

            var route = Route(names.Resolve(key), values, recordedFrom);
            if (!groups.TryGetValue(route.EndpointGroup, out var group))
            {
                groups[route.EndpointGroup] = group = new MetricTotals();
            }

            group.Add(values);
            routes.Add(route);
        }

        var endpoints = groups
            .OrderByDescending(static pair => pair.Value.Requests)
            .ThenBy(static pair => pair.Key, StringComparer.Ordinal)
            .Select(static pair => Endpoint(pair.Key, pair.Value))
            .ToArray();
        routes.Sort(static (a, b) => b.Requests != a.Requests
            ? b.Requests.CompareTo(a.Requests)
            : string.CompareOrdinal(a.Name + a.Method + a.Route + a.EndpointGroup, b.Name + b.Method + b.Route + b.EndpointGroup));

        return new ProjectAnalyticsResponse(
            projectId,
            rollup.Window.Range,
            database,
            new AnalyticsTotals(
                totals.Requests,
                totals.Status2xx,
                totals.Status4xx,
                totals.Status5xx,
                ErrorRate(totals),
                totals.BytesIn,
                totals.BytesOut,
                LatencyHistogram.Stats(totals))
            {
                ClientClosed = totals.ClientClosed,
            },
            series,
            endpoints,
            storage,
            cluster.Coverage)
        {
            Routes = routes,
        };
    }

    private static RouteBreakdownItem Route(StoredEndpoint stored, MetricTotals totals, DateTimeOffset? recordedFrom)
    {
        var (_, p95, _, timed) = LatencyHistogram.Percentiles(totals);
        var avg = AverageMs(totals, timed);
        return stored switch
        {
            NamedRoute named => new RouteBreakdownItem(RouteKinds.Route, named.Endpoint.Name, named.Endpoint.Method, named.Endpoint.Route, named.Endpoint.Area, named.Endpoint.Group, totals.Requests, totals.Errors, p95, avg, timed, totals.BytesOut),
            UnknownAddress unknown => new RouteBreakdownItem(RouteKinds.UnknownAddress, "Unknown address", null, null, null, unknown.Group, totals.Requests, totals.Errors, p95, avg, timed, totals.BytesOut),
            UnsupportedMethod method => new RouteBreakdownItem(RouteKinds.UnsupportedMethod, "Unsupported method", null, null, null, method.Group, totals.Requests, totals.Errors, p95, avg, timed, totals.BytesOut),
            NotRecorded legacy => new RouteBreakdownItem(RouteKinds.NotRecorded, "Not recorded", null, null, EndpointGroups.AreaOf(legacy.Group), legacy.Group, totals.Requests, totals.Errors, p95, avg, timed, totals.BytesOut)
            {
                RecordedFrom = recordedFrom,
            },
            RetiredRoute retired => new RouteBreakdownItem(RouteKinds.Retired, "Endpoint from another server version", null, null, null, retired.Group, totals.Requests, totals.Errors, p95, avg, timed, totals.BytesOut),
            SummarizedArea summarized => new RouteBreakdownItem(RouteKinds.Summarized, "Summarized for this database", null, null, summarized.Group is { } area ? EndpointGroups.AreaOf(area) : null, summarized.Group ?? EndpointGroups.Other, totals.Requests, totals.Errors, p95, avg, timed, totals.BytesOut),
        };
    }

    private static double AverageMs(MetricTotals totals, long timed) =>
        timed == 0 ? 0 : LatencyHistogram.Round(totals.LatencySumUs / 1000.0 / timed);

    private static MetricsSummaryResponse ToSummary(string projectId, ClusterRollup cluster, StorageBreakdown storage)
    {
        var rollup = cluster.Rollup;
        var totals = rollup.Totals;
        var latency = LatencyHistogram.Stats(totals);
        return new MetricsSummaryResponse(
            projectId,
            rollup.Window.Range,
            totals.Requests,
            totals.Errors,
            ErrorRate(totals),
            latency.P50,
            latency.P95,
            latency.P99,
            totals.BytesIn,
            totals.BytesOut,
            storage.HotDbBytes,
            storage.ColdDbBytes,
            storage.BlobBytes,
            cluster.Coverage)
        {
            ClientClosed = totals.ClientClosed,
            LatencySamples = latency.Samples,
        };
    }

    private static EndpointBreakdownItem Endpoint(string group, MetricTotals totals)
    {
        var (_, p95, _, timed) = LatencyHistogram.Percentiles(totals);
        return new EndpointBreakdownItem(group, totals.Requests, totals.Errors, p95, totals.BytesOut)
        {
            LatencySamples = timed,
            AvgMs = AverageMs(totals, timed),
        };
    }

    private static double ErrorRate(MetricTotals totals) =>
        totals.Requests == 0 ? 0 : Math.Round((double)totals.Errors / totals.Requests, 6, MidpointRounding.AwayFromZero);
}
