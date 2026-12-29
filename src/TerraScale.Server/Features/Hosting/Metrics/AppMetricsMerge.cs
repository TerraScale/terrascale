using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Metrics;

internal static class AppMetricsMerge
{
    public static AppMetricsResponse Merge(
        AppKey key,
        AppMetricsWindow window,
        IReadOnlyList<AppMetricsPartialResponse> partials,
        AppMetricsCoverage coverage,
        int maxReleases = AppMetricsConfig.DefaultMaxReleasesInResponse)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(partials);
        ArgumentNullException.ThrowIfNull(coverage);

        var overallSeries = new Dictionary<long, AppMetricTotals>();
        var overallTotals = new AppMetricTotals();
        var byRelease = new Dictionary<string, ReleaseAccumulator>(StringComparer.Ordinal);
        long totalStreams = 0;
        long totalSockets = 0;

        for (var p = 0; p < partials.Count; p++)
        {
            var partial = partials[p];
            totalStreams += Math.Max(0, partial.ActiveStreams);
            totalSockets += Math.Max(0, partial.ActiveSockets);
            for (var r = 0; r < partial.Releases.Count; r++)
            {
                var rel = partial.Releases[r];
                if (!byRelease.TryGetValue(rel.Version, out var acc))
                {
                    byRelease[rel.Version] = acc = new ReleaseAccumulator(rel.Version);
                }

                acc.ActiveStreams += Math.Max(0, rel.ActiveStreams);
                acc.ActiveSockets += Math.Max(0, rel.ActiveSockets);
                for (var b = 0; b < rel.Buckets.Count; b++)
                {
                    var bucketEpoch = window.Floor(rel.Buckets[b].Bucket);
                    if (bucketEpoch < window.StartEpoch || bucketEpoch >= window.EndEpoch)
                    {
                        continue;
                    }

                    var incoming = AppMetricTotals.FromPartialBucket(rel.Buckets[b]);
                    AddToBucket(acc.Series, bucketEpoch, incoming, sumPeaks: true);
                    AddToBucket(overallSeries, bucketEpoch, incoming, sumPeaks: true);
                }
            }
        }

        foreach (var acc in byRelease.Values)
        {
            foreach (var point in acc.Series.Values)
            {
                acc.Totals.Add(point, sumPeaks: false);
            }
        }

        foreach (var point in overallSeries.Values)
        {
            overallTotals.Add(point, sumPeaks: false);
        }

        var responseSeries = BuildDenseSeries(window, overallSeries);
        var releaseItems = byRelease.Values
            .OrderByDescending(static r => r.Totals.Requests)
            .ThenByDescending(static r => r.ActiveStreams + r.ActiveSockets)
            .ThenBy(static r => r.Version, StringComparer.Ordinal)
            .Take(Math.Max(1, maxReleases))
            .Select(r => new AppReleaseMetrics(
                r.Version,
                r.Totals.ToApiTotals(r.ActiveStreams, r.ActiveSockets),
                BuildDenseSeries(window, r.Series)))
            .ToArray();

        return new AppMetricsResponse(
            key.ProjectId,
            key.Name,
            window.Range,
            DateTimeOffset.FromUnixTimeSeconds(window.StartEpoch),
            DateTimeOffset.FromUnixTimeSeconds(window.EndEpoch),
            window.StepSeconds,
            overallTotals.ToApiTotals(totalStreams, totalSockets),
            responseSeries,
            releaseItems,
            coverage)
        {
            InstanceNodes = partials.Select(static part => part.Instances)
                .OfType<AppInstanceNodeMetrics>()
                .OrderBy(static item => item.Node, StringComparer.Ordinal)
                .ToArray(),
        };
    }

    private static void AddToBucket(Dictionary<long, AppMetricTotals> map, long bucketEpoch, AppMetricTotals incoming, bool sumPeaks)
    {
        if (!map.TryGetValue(bucketEpoch, out var target))
        {
            map[bucketEpoch] = target = new AppMetricTotals();
        }

        target.Add(incoming, sumPeaks);
    }

    private static AppMetricsPoint[] BuildDenseSeries(AppMetricsWindow window, Dictionary<long, AppMetricTotals> map)
    {
        var count = (int)Math.Max(0, (window.EndEpoch - window.StartEpoch) / window.StepSeconds);
        var points = new AppMetricsPoint[count];
        var emptyErrors = new AppMetricsErrorCounts(0, 0, 0, 0, 0, 0);
        for (var i = 0; i < count; i++)
        {
            var epoch = window.StartEpoch + (i * window.StepSeconds);
            points[i] = map.TryGetValue(epoch, out var totals)
                ? totals.ToApiPoint(epoch)
                : new AppMetricsPoint(
                    DateTimeOffset.FromUnixTimeSeconds(epoch),
                    0, 0, emptyErrors, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        }

        return points;
    }

    private sealed class ReleaseAccumulator(string version)
    {
        public string Version { get; } = version;
        public AppMetricTotals Totals { get; } = new();
        public Dictionary<long, AppMetricTotals> Series { get; } = [];
        public long ActiveStreams { get; set; }
        public long ActiveSockets { get; set; }
    }
}
