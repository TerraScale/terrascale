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
    private static readonly string HistogramSums = string.Join(
        ", ",
        Enumerable.Range(0, MetricTotals.HistogramBuckets).Select(static i => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"SUM(hist_b{i})")));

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

    internal static void Accumulate(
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
                SUM(bytes_in), SUM(bytes_out), SUM(latency_sum_us), {HistogramSums}, MAX(max_latency_us)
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

            values.MaxLatencyUs = reader.GetInt64(9 + MetricTotals.HistogramBuckets);

            Accumulate(window, series, endpoints, totals, reader.GetInt64(0), reader.GetString(1), values);
        }

        return new MetricsRollup(window, totals, series, endpoints);
    }
}
