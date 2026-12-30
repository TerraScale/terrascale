using TerraScale.Server.Features.Hosting.Metrics;

namespace TerraScale.Server.Features.Hosting.Fleet;

internal static class ProjectAppsMetricsMerge
{
    public const long DegradedMinRequests = 20;
    public const double DegradedErrorRate = 0.05;

    public static ProjectAppsMetricsResponse Merge(
        string projectId,
        AppMetricsWindow window,
        IReadOnlyList<HostingFleetApp> catalogApps,
        IReadOnlyList<ProjectAppsPartialResponse> partials,
        AppMetricsCoverage coverage)
    {
        ArgumentNullException.ThrowIfNull(catalogApps);
        ArgumentNullException.ThrowIfNull(partials);
        ArgumentNullException.ThrowIfNull(coverage);

        var byApp = new Dictionary<string, AppAccumulator>(catalogApps.Count, StringComparer.Ordinal);
        var projectSeries = new Dictionary<long, AppMetricTotals>();
        var projectTotals = new AppMetricTotals();
        long totalStreams = 0;
        long totalSockets = 0;

        for (var i = 0; i < catalogApps.Count; i++)
        {
            var app = catalogApps[i];
            byApp[app.Name] = new AppAccumulator(app);
        }

        for (var p = 0; p < partials.Count; p++)
        {
            var partial = partials[p];
            for (var a = 0; a < partial.Apps.Count; a++)
            {
                var appPartial = partial.Apps[a];
                if (!byApp.TryGetValue(appPartial.App, out var acc))
                {
                    continue;
                }

                var streams = Math.Max(0, appPartial.ActiveStreams);
                var sockets = Math.Max(0, appPartial.ActiveSockets);
                acc.ActiveStreams += streams;
                acc.ActiveSockets += sockets;
                totalStreams += streams;
                totalSockets += sockets;

                for (var b = 0; b < appPartial.Buckets.Count; b++)
                {
                    var bucketEpoch = window.Floor(appPartial.Buckets[b].Bucket);
                    if (bucketEpoch < window.StartEpoch || bucketEpoch >= window.EndEpoch)
                    {
                        continue;
                    }

                    var incoming = AppMetricTotals.FromPartialBucket(appPartial.Buckets[b]);
                    AddToBucket(acc.Series, bucketEpoch, incoming);
                    AddToBucket(projectSeries, bucketEpoch, incoming);
                }
            }
        }

        foreach (var point in projectSeries.Values)
        {
            projectTotals.Add(point, sumPeaks: false);
        }

        var activeApps = 0;
        var needsRedeploy = 0;
        var rows = new List<ProjectAppMetricsRow>(byApp.Count);

        foreach (var acc in byApp.Values)
        {
            foreach (var point in acc.Series.Values)
            {
                acc.Totals.Add(point, sumPeaks: false);
            }

            if (acc.Catalog.NeedsRedeploy)
            {
                needsRedeploy++;
            }

            if (acc.Totals.Requests > 0 || acc.ActiveStreams > 0 || acc.ActiveSockets > 0 || acc.Totals.BackgroundRuns > 0)
            {
                activeApps++;
            }

            rows.Add(BuildRow(acc, window));
        }

        rows.Sort(static (a, b) =>
        {
            var byRequests = b.Requests.CompareTo(a.Requests);
            if (byRequests != 0)
            {
                return byRequests;
            }

            var byErrors = b.Errors.CompareTo(a.Errors);
            return byErrors != 0 ? byErrors : string.CompareOrdinal(a.App, b.App);
        });

        var totalDuration = AppDurationHistogram.Compute(projectTotals.Histogram, projectTotals.DurationSumUs, projectTotals.MaxDurationUs);
        var totalErrors = projectTotals.Errors;
        var totalErrorRate = projectTotals.Requests > 0
            ? Math.Round((double)totalErrors / projectTotals.Requests, 6, MidpointRounding.AwayFromZero)
            : 0;

        var totals = new ProjectAppsMetricsTotals(
            Apps: catalogApps.Count,
            ActiveApps: activeApps,
            NeedsRedeploy: needsRedeploy,
            Requests: projectTotals.Requests,
            Errors: totalErrors,
            ErrorRate: totalErrorRate,
            P50Ms: totalDuration.P50Ms,
            P95Ms: totalDuration.P95Ms,
            LatencySamples: totalDuration.Samples,
            ProcessorMs: AppDurationHistogram.Round(projectTotals.ProcessorUs / 1000.0),
            BytesIn: projectTotals.BytesIn,
            BytesOut: projectTotals.BytesOut,
            ActiveStreams: totalStreams,
            ActiveSockets: totalSockets,
            BackgroundRuns: projectTotals.BackgroundRuns,
            BackgroundFailures: projectTotals.BackgroundFailures,
            DeadLetters: projectTotals.DeadLetters);

        return new ProjectAppsMetricsResponse(
            ProjectId: projectId,
            Range: window.Range,
            Start: DateTimeOffset.FromUnixTimeSeconds(window.StartEpoch),
            End: DateTimeOffset.FromUnixTimeSeconds(window.EndEpoch),
            StepSeconds: window.StepSeconds,
            Totals: totals,
            Series: BuildProjectSeries(window, projectSeries),
            Apps: rows,
            Coverage: coverage);
    }

    private static ProjectAppMetricsRow BuildRow(AppAccumulator acc, AppMetricsWindow window)
    {
        var totals = acc.Totals;
        var duration = AppDurationHistogram.Compute(totals.Histogram, totals.DurationSumUs, totals.MaxDurationUs);
        var errors = totals.Errors;
        var errorRate = totals.Requests > 0
            ? Math.Round((double)errors / totals.Requests, 6, MidpointRounding.AwayFromZero)
            : 0;
        var state = ResolveState(acc.Catalog, totals, errorRate, acc.ActiveStreams, acc.ActiveSockets);

        return new ProjectAppMetricsRow(
            App: acc.Catalog.Name,
            Url: acc.Catalog.Url,
            Version: acc.Catalog.Version,
            LastDeploy: acc.Catalog.DeployedAt,
            State: state,
            NeedsRedeploy: acc.Catalog.NeedsRedeploy,
            RolloutPercent: acc.Catalog.RolloutPercent,
            Requests: totals.Requests,
            Errors: errors,
            ErrorRate: errorRate,
            P50Ms: duration.P50Ms,
            P95Ms: duration.P95Ms,
            LatencySamples: duration.Samples,
            ProcessorMs: AppDurationHistogram.Round(totals.ProcessorUs / 1000.0),
            BytesIn: totals.BytesIn,
            BytesOut: totals.BytesOut,
            ActiveStreams: acc.ActiveStreams,
            ActiveSockets: acc.ActiveSockets,
            BackgroundRuns: totals.BackgroundRuns,
            BackgroundFailures: totals.BackgroundFailures,
            DeadLetters: totals.DeadLetters,
            Series: BuildSparkline(window, acc.Series));
    }

    private static string ResolveState(
        HostingFleetApp catalog,
        AppMetricTotals totals,
        double errorRate,
        long activeStreams,
        long activeSockets)
    {
        if (catalog.NeedsRedeploy)
        {
            return "needs_redeploy";
        }

        if ((totals.Requests >= DegradedMinRequests && errorRate >= DegradedErrorRate) || totals.DeadLetters > 0)
        {
            return "degraded";
        }

        if (catalog.RolloutPercent is not null)
        {
            return "rollout";
        }

        if (totals.Requests == 0 && activeStreams == 0 && activeSockets == 0 && totals.BackgroundRuns == 0)
        {
            return "idle";
        }

        return "healthy";
    }

    private static ProjectAppsMetricsPoint[] BuildProjectSeries(AppMetricsWindow window, Dictionary<long, AppMetricTotals> map)
    {
        var count = (int)Math.Max(0, (window.EndEpoch - window.StartEpoch) / window.StepSeconds);
        var points = new ProjectAppsMetricsPoint[count];
        for (var i = 0; i < count; i++)
        {
            var epoch = window.StartEpoch + (i * window.StepSeconds);
            var start = DateTimeOffset.FromUnixTimeSeconds(epoch);
            if (map.TryGetValue(epoch, out var totals))
            {
                var duration = AppDurationHistogram.Compute(totals.Histogram, totals.DurationSumUs, totals.MaxDurationUs);
                var errors = totals.Errors;
                var errorRate = totals.Requests > 0
                    ? Math.Round((double)errors / totals.Requests, 6, MidpointRounding.AwayFromZero)
                    : 0;
                points[i] = new ProjectAppsMetricsPoint(
                    start,
                    totals.Requests,
                    errors,
                    errorRate,
                    duration.P50Ms,
                    duration.P95Ms,
                    AppDurationHistogram.Round(totals.ProcessorUs / 1000.0),
                    totals.BytesIn,
                    totals.BytesOut,
                    totals.BackgroundFailures);
            }
            else
            {
                points[i] = new ProjectAppsMetricsPoint(start, 0, 0, 0, 0, 0, 0, 0, 0, 0);
            }
        }

        return points;
    }

    private static ProjectAppSparklinePoint[] BuildSparkline(AppMetricsWindow window, Dictionary<long, AppMetricTotals> map)
    {
        var count = (int)Math.Max(0, (window.EndEpoch - window.StartEpoch) / window.StepSeconds);
        var points = new ProjectAppSparklinePoint[count];
        for (var i = 0; i < count; i++)
        {
            var epoch = window.StartEpoch + (i * window.StepSeconds);
            var start = DateTimeOffset.FromUnixTimeSeconds(epoch);
            points[i] = map.TryGetValue(epoch, out var totals)
                ? new ProjectAppSparklinePoint(start, totals.Requests, totals.Errors)
                : new ProjectAppSparklinePoint(start, 0, 0);
        }

        return points;
    }

    private static void AddToBucket(Dictionary<long, AppMetricTotals> map, long bucketEpoch, AppMetricTotals incoming)
    {
        if (!map.TryGetValue(bucketEpoch, out var target))
        {
            target = new AppMetricTotals();
            map[bucketEpoch] = target;
        }

        target.Add(incoming, sumPeaks: true);
    }

    private sealed class AppAccumulator(HostingFleetApp catalog)
    {
        public HostingFleetApp Catalog { get; } = catalog;
        public AppMetricTotals Totals { get; } = new();
        public Dictionary<long, AppMetricTotals> Series { get; } = [];
        public long ActiveStreams { get; set; }
        public long ActiveSockets { get; set; }
    }
}
