namespace TerraScale.Server.Features.Analytics;

public sealed partial class AnalyticsCluster
{
    private async ValueTask<AnalyticsQueryOutcome> BuildAnalyticsAsync(
        string projectId,
        AnalyticsWindow window,
        string? database,
        CancellationToken cancellationToken)
    {
        var storage = await store.ComputeStorageAsync(projectId, cancellationToken);
        return storage switch
        {
            AnalyticsStorageFailure failure => failure,
            StorageBreakdown breakdown => await RollupAsync(projectId, window, database, cancellationToken) switch
            {
                ClusterRollup found => ToAnalytics(projectId, database, found, breakdown),
                AnalyticsStorageFailure failure => failure,
            },
        };
    }

    private async ValueTask<MetricsSummaryOutcome> BuildSummaryAsync(string projectId, AnalyticsWindow window, CancellationToken cancellationToken)
    {
        var storage = await store.ComputeStorageAsync(projectId, cancellationToken);
        return storage switch
        {
            AnalyticsStorageFailure failure => failure,
            StorageBreakdown breakdown => await RollupAsync(projectId, window, database: null, cancellationToken) switch
            {
                ClusterRollup found => ToSummary(projectId, found, breakdown),
                AnalyticsStorageFailure failure => failure,
            },
        };
    }

    private static ProjectAnalyticsResponse ToAnalytics(string projectId, string? database, ClusterRollup cluster, StorageBreakdown storage)
    {
        var rollup = cluster.Rollup;
        var totals = rollup.Totals;
        var series = new List<AnalyticsSeriesPoint>();
        var end = rollup.Series.Count == 0 ? rollup.Window.EndEpoch : Math.Max(rollup.Window.EndEpoch, rollup.Series.Keys.Max() + rollup.Window.StepSeconds);
        for (var bucket = rollup.Window.StartEpoch; bucket < end; bucket += rollup.Window.StepSeconds)
        {
            var point = rollup.Series.TryGetValue(bucket, out var found) ? found : new MetricTotals();
            series.Add(new AnalyticsSeriesPoint(
                DateTimeOffset.FromUnixTimeSeconds(bucket),
                point.Requests,
                point.Errors,
                point.BytesIn,
                point.BytesOut,
                LatencyHistogram.Percentile(point.Histogram, 0.50),
                LatencyHistogram.Percentile(point.Histogram, 0.95),
                LatencyHistogram.Percentile(point.Histogram, 0.99)));
        }

        var endpoints = rollup.Endpoints
            .Where(static pair => pair.Value.Requests > 0)
            .OrderByDescending(static pair => pair.Value.Requests)
            .ThenBy(static pair => pair.Key, StringComparer.Ordinal)
            .Select(static pair => new EndpointBreakdownItem(
                pair.Key,
                pair.Value.Requests,
                pair.Value.Errors,
                LatencyHistogram.Percentile(pair.Value.Histogram, 0.95),
                pair.Value.BytesOut))
            .ToArray();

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
                LatencyHistogram.Stats(totals)),
            series,
            endpoints,
            storage,
            cluster.Coverage);
    }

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
            cluster.Coverage);
    }

    private static double ErrorRate(MetricTotals totals) =>
        totals.Requests == 0 ? 0 : Math.Round((double)totals.Errors / totals.Requests, 6, MidpointRounding.AwayFromZero);
}
