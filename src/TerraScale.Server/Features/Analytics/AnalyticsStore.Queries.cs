using Microsoft.Data.Sqlite;

namespace TerraScale.Server.Features.Analytics;

public sealed record MetricsRollup(
    AnalyticsWindow Window,
    MetricTotals Totals,
    IReadOnlyDictionary<long, MetricTotals> Series,
    IReadOnlyDictionary<string, MetricTotals> Endpoints);

public readonly union MetricsRollupOutcome(MetricsRollup, AnalyticsStorageFailure);

public sealed partial class AnalyticsStore
{
    public async ValueTask<AnalyticsQueryOutcome> QueryAnalyticsAsync(
        string projectId,
        string? range,
        string? database,
        CancellationToken cancellationToken)
    {
        var resolved = AnalyticsWindow.Resolve(range, timeProvider.GetUtcNow());
        return resolved switch
        {
            AnalyticsInvalidRange invalid => invalid,
            AnalyticsWindow window => await BuildAnalyticsAsync(projectId, window, database, cancellationToken),
        };
    }

    public async ValueTask<MetricsSummaryOutcome> QuerySummaryAsync(string projectId, string? range, CancellationToken cancellationToken)
    {
        var resolved = AnalyticsWindow.Resolve(range, timeProvider.GetUtcNow());
        return resolved switch
        {
            AnalyticsInvalidRange invalid => invalid,
            AnalyticsWindow window => await BuildSummaryAsync(projectId, window, cancellationToken),
        };
    }

    public async ValueTask<MetricsRollupOutcome> RollupAsync(
        string projectId,
        AnalyticsWindow window,
        string? database,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var persisted = await ExecuteAsync<MetricsRollupOutcome>(
                async (conn, ct) => await ReadRollupAsync(conn, projectId, window, database, ct),
                static failure => failure,
                cancellationToken);
            return persisted switch
            {
                MetricsRollup rollup => MergeLive(rollup, aggregator.SnapshotLiveDeltas(projectId, database, window.StartEpoch, window.EndEpoch)),
                AnalyticsStorageFailure failure => failure,
            };
        }
        finally
        {
            _gate.Release();
        }
    }

    private async ValueTask<AnalyticsQueryOutcome> BuildAnalyticsAsync(
        string projectId,
        AnalyticsWindow window,
        string? database,
        CancellationToken cancellationToken)
    {
        var storage = await ComputeStorageAsync(projectId, cancellationToken);
        return storage switch
        {
            AnalyticsStorageFailure failure => failure,
            StorageBreakdown breakdown => await RollupAsync(projectId, window, database, cancellationToken) switch
            {
                MetricsRollup found => ToAnalytics(projectId, database, found, breakdown),
                AnalyticsStorageFailure failure => failure,
            },
        };
    }

    private async ValueTask<MetricsSummaryOutcome> BuildSummaryAsync(string projectId, AnalyticsWindow window, CancellationToken cancellationToken)
    {
        var storage = await ComputeStorageAsync(projectId, cancellationToken);
        return storage switch
        {
            AnalyticsStorageFailure failure => failure,
            StorageBreakdown breakdown => await RollupAsync(projectId, window, database: null, cancellationToken) switch
            {
                MetricsRollup found => ToSummary(projectId, found, breakdown),
                AnalyticsStorageFailure failure => failure,
            },
        };
    }

    private static ProjectAnalyticsResponse ToAnalytics(string projectId, string? database, MetricsRollup rollup, StorageBreakdown storage)
    {
        var totals = rollup.Totals;
        var series = new List<AnalyticsSeriesPoint>();
        for (var bucket = rollup.Window.StartEpoch; bucket < rollup.Window.EndEpoch; bucket += rollup.Window.StepSeconds)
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
            storage);
    }

    private static MetricsSummaryResponse ToSummary(string projectId, MetricsRollup rollup, StorageBreakdown storage)
    {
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
            storage.BlobBytes);
    }

    private static double ErrorRate(MetricTotals totals) =>
        totals.Requests == 0 ? 0 : Math.Round((double)totals.Errors / totals.Requests, 6, MidpointRounding.AwayFromZero);

    private static MetricsRollup MergeLive(MetricsRollup rollup, IReadOnlyList<MetricDelta> live)
    {
        var series = new Dictionary<long, MetricTotals>(rollup.Series);
        var endpoints = new Dictionary<string, MetricTotals>(rollup.Endpoints, StringComparer.Ordinal);
        var totals = new MetricTotals();
        totals.Add(rollup.Totals);
        for (var i = 0; i < live.Count; i++)
        {
            Accumulate(rollup.Window, series, endpoints, totals, live[i].Key.MinuteEpoch, live[i].Key.EndpointGroup, live[i].Totals);
        }

        return rollup with { Totals = totals, Series = series, Endpoints = endpoints };
    }

    private static void Accumulate(
        AnalyticsWindow window,
        Dictionary<long, MetricTotals> series,
        Dictionary<string, MetricTotals> endpoints,
        MetricTotals totals,
        long epoch,
        string endpointGroup,
        MetricTotals values)
    {
        var bucket = window.Floor(epoch);
        if (!series.TryGetValue(bucket, out var point))
        {
            point = new MetricTotals();
            series[bucket] = point;
        }

        if (!endpoints.TryGetValue(endpointGroup, out var group))
        {
            group = new MetricTotals();
            endpoints[endpointGroup] = group;
        }

        point.Add(values);
        group.Add(values);
        totals.Add(values);
    }

    private static async Task<MetricsRollupOutcome> ReadRollupAsync(
        SqliteConnection conn,
        string projectId,
        AnalyticsWindow window,
        string? database,
        CancellationToken cancellationToken)
    {
        await using var command = conn.CreateCommand();
        var databaseFilter = database is null ? string.Empty : " AND database_key = @database";
        command.CommandText =
            $"""
            SELECT bucket_epoch, endpoint_group, SUM(requests), SUM(status_2xx), SUM(status_4xx), SUM(status_5xx),
                SUM(bytes_in), SUM(bytes_out), SUM(latency_sum_us),
                SUM(hist_b0), SUM(hist_b1), SUM(hist_b2), SUM(hist_b3), SUM(hist_b4), SUM(hist_b5),
                SUM(hist_b6), SUM(hist_b7), SUM(hist_b8), SUM(hist_b9), SUM(hist_b10), SUM(hist_b11)
            FROM {window.Table}
            WHERE project_id = @project AND bucket_epoch >= @from AND bucket_epoch < @to{databaseFilter}
            GROUP BY bucket_epoch, endpoint_group;
            """;
        command.Parameters.AddWithValue("@project", projectId);
        command.Parameters.AddWithValue("@from", window.StartEpoch);
        command.Parameters.AddWithValue("@to", window.EndEpoch);
        if (database is not null)
        {
            command.Parameters.AddWithValue("@database", database);
        }

        var series = new Dictionary<long, MetricTotals>();
        var endpoints = new Dictionary<string, MetricTotals>(StringComparer.Ordinal);
        var totals = new MetricTotals();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var values = new MetricTotals
            {
                Requests = reader.GetInt64(2),
                Status2xx = reader.GetInt64(3),
                Status4xx = reader.GetInt64(4),
                Status5xx = reader.GetInt64(5),
                BytesIn = reader.GetInt64(6),
                BytesOut = reader.GetInt64(7),
                LatencySumUs = reader.GetInt64(8),
            };
            for (var i = 0; i < MetricTotals.HistogramBuckets; i++)
            {
                values.Histogram[i] = reader.GetInt64(9 + i);
            }

            Accumulate(window, series, endpoints, totals, reader.GetInt64(0), reader.GetString(1), values);
        }

        return new MetricsRollup(window, totals, series, endpoints);
    }
}
