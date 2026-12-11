namespace TerraScale.Server.Features.Analytics;

public sealed partial class AnalyticsCluster
{
    private async ValueTask<AnalyticsQueryOutcome> BuildAnalyticsAsync(
        string projectId,
        AnalyticsWindow window,
        string? database,
        CancellationToken cancellationToken)
    {
        var storage = await ReadStorageCachedAsync(projectId, cancellationToken);
        return storage switch
        {
            AnalyticsStorageFailure failure => failure,
            StorageBreakdown breakdown => await ReadAnalyticsWithStorageAsync(projectId, window, database, breakdown, cancellationToken),
        };
    }

    private async ValueTask<AnalyticsQueryOutcome> ReadAnalyticsWithStorageAsync(
        string projectId,
        AnalyticsWindow window,
        string? database,
        StorageBreakdown breakdown,
        CancellationToken cancellationToken)
    {
        var (shared, rollup) = await ReadSharedRollupAsync(projectId, window, database, cancellationToken);
        return rollup switch
        {
            ClusterRollup found => shared.GetOrBuildAnalytics(projectId, database, found, breakdown),
            AnalyticsStorageFailure failure => failure,
        };
    }

    private ValueTask<AnalyticsJsonQueryOutcome> BuildAnalyticsJsonAsync(
        string projectId,
        AnalyticsWindow window,
        string? database,
        CancellationToken cancellationToken)
    {
        var storageTask = ReadStorageCachedAsync(projectId, cancellationToken);
        if (!storageTask.IsCompletedSuccessfully)
        {
            return FinishBuildAnalyticsJsonAsync(storageTask, projectId, window, database, cancellationToken);
        }

        return storageTask.Result switch
        {
            AnalyticsStorageFailure failure => ValueTask.FromResult<AnalyticsJsonQueryOutcome>(failure),
            StorageBreakdown breakdown => ReadAnalyticsJsonWithStorageAsync(projectId, window, database, breakdown, cancellationToken),
        };
    }

    private async ValueTask<AnalyticsJsonQueryOutcome> FinishBuildAnalyticsJsonAsync(
        ValueTask<StorageBreakdownOutcome> storageTask,
        string projectId,
        AnalyticsWindow window,
        string? database,
        CancellationToken cancellationToken)
    {
        var storage = await storageTask;
        return storage switch
        {
            AnalyticsStorageFailure failure => failure,
            StorageBreakdown breakdown => await ReadAnalyticsJsonWithStorageAsync(projectId, window, database, breakdown, cancellationToken),
        };
    }

    private ValueTask<AnalyticsJsonQueryOutcome> ReadAnalyticsJsonWithStorageAsync(
        string projectId,
        AnalyticsWindow window,
        string? database,
        StorageBreakdown breakdown,
        CancellationToken cancellationToken)
    {
        var rollupTask = ReadSharedRollupAsync(projectId, window, database, cancellationToken);
        if (!rollupTask.IsCompletedSuccessfully)
        {
            return FinishReadAnalyticsJsonAsync(rollupTask, projectId, database, breakdown);
        }

        var (shared, rollup) = rollupTask.Result;
        return ValueTask.FromResult<AnalyticsJsonQueryOutcome>(rollup switch
        {
            ClusterRollup found => shared.GetOrBuildAnalyticsJson(projectId, database, found, breakdown),
            AnalyticsStorageFailure failure => failure,
        });
    }

    private static async ValueTask<AnalyticsJsonQueryOutcome> FinishReadAnalyticsJsonAsync(
        ValueTask<(SharedRead Shared, ClusterRollupOutcome Outcome)> rollupTask,
        string projectId,
        string? database,
        StorageBreakdown breakdown)
    {
        var (shared, rollup) = await rollupTask;
        return rollup switch
        {
            ClusterRollup found => shared.GetOrBuildAnalyticsJson(projectId, database, found, breakdown),
            AnalyticsStorageFailure failure => failure,
        };
    }

    private async ValueTask<MetricsSummaryOutcome> BuildSummaryAsync(string projectId, AnalyticsWindow window, CancellationToken cancellationToken)
    {
        var storage = await ReadStorageCachedAsync(projectId, cancellationToken);
        return storage switch
        {
            AnalyticsStorageFailure failure => failure,
            StorageBreakdown breakdown => await ReadSummaryWithStorageAsync(projectId, window, breakdown, cancellationToken),
        };
    }

    private async ValueTask<MetricsSummaryOutcome> ReadSummaryWithStorageAsync(
        string projectId,
        AnalyticsWindow window,
        StorageBreakdown breakdown,
        CancellationToken cancellationToken)
    {
        var (shared, rollup) = await ReadSharedRollupAsync(projectId, window, database: null, cancellationToken);
        return rollup switch
        {
            ClusterRollup found => shared.GetOrBuildSummary(projectId, found, breakdown),
            AnalyticsStorageFailure failure => failure,
        };
    }

    private static ProjectAnalyticsResponse ToAnalytics(string projectId, string? database, ClusterRollup cluster, StorageBreakdown storage)
    {
        var rollup = cluster.Rollup;
        var totals = rollup.Totals;
        var end = rollup.Series.Count == 0 ? rollup.Window.EndEpoch : Math.Max(rollup.Window.EndEpoch, rollup.Series.Keys.Max() + rollup.Window.StepSeconds);
        var capacity = (int)Math.Max(0, (end - rollup.Window.StartEpoch) / rollup.Window.StepSeconds);
        var series = new List<AnalyticsSeriesPoint>(capacity);
        for (var bucket = rollup.Window.StartEpoch; bucket < end; bucket += rollup.Window.StepSeconds)
        {
            if (rollup.Series.TryGetValue(bucket, out var point))
            {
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
