using TerraScale.Server.Features.Hosting.Metrics;

namespace TerraScale.Server.Features.Hosting.Fleet;

internal sealed record HostingFleetHistogramSpec(int Base, int SubBits, int Bins)
{
    public static HostingFleetHistogramSpec Default { get; } = new(
        1 << AppDurationHistogram.BaseShift,
        AppDurationHistogram.SubBits,
        AppDurationHistogram.BucketCount);
}

internal sealed record HostingFleetApp(
    string Id,
    string ProjectId,
    string ProjectName,
    string Name,
    string Url,
    string Version,
    DateTimeOffset DeployedAt,
    DateTimeOffset CreatedAt,
    int Releases,
    bool NeedsRedeploy,
    string Instances,
    long ModuleBytes,
    long AssetBytes,
    IReadOnlyList<string> Hosts,
    int RouteCount,
    bool Tenancy,
    int Crons,
    int Queues,
    int? RolloutPercent,
    int Previews,
    int Pins);

internal sealed record HostingFleetAppHourMetric(
    long Requests,
    long Errors,
    double ProcessorMs,
    IReadOnlyList<long[]> DurationHistogram);

internal sealed record HostingFleetAppMetric(
    string Id,
    DateTimeOffset Minute,
    long Requests,
    long Errors,
    long ClientErrors,
    IReadOnlyList<long[]> DurationHistogram,
    double ProcessorMs,
    long BytesIn,
    long BytesOut,
    long Streams,
    long Sockets,
    long BackgroundRuns,
    long BackgroundFailures,
    long DeadLetters,
    HostingFleetAppHourMetric Hour)
{
    public AppInstanceNodeMetrics? InstanceMetrics { get; init; }
}

internal sealed record HostingFleetTotals(
    int Apps,
    int NeedsRedeploy,
    long ActiveStreams,
    long ActiveSockets,
    int WasmThreadsBusy,
    int WasmThreads,
    int Queued,
    int CompiledModules,
    long CompiledBytes,
    int BackgroundRunning,
    long BackgroundFailed1h)
{
    public static HostingFleetTotals Empty { get; } = new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
}

internal sealed record HostingFleetResponse(
    int Version,
    string Node,
    string Region,
    DateTimeOffset At,
    bool Enabled,
    string CatalogRevision,
    HostingFleetHistogramSpec Histogram,
    IReadOnlyList<HostingFleetApp>? Apps,
    string? NextCursor,
    IReadOnlyList<HostingFleetAppMetric> Metrics,
    HostingFleetTotals Totals);

internal sealed record ProjectAppSparklinePoint(
    DateTimeOffset BucketStart,
    long Requests,
    long Errors);

internal sealed record ProjectAppsMetricsPoint(
    DateTimeOffset BucketStart,
    long Requests,
    long Errors,
    double ErrorRate,
    double P50Ms,
    double P95Ms,
    double ProcessorMs,
    long BytesIn,
    long BytesOut,
    long BackgroundFailures);

internal sealed record ProjectAppsMetricsTotals(
    int Apps,
    int ActiveApps,
    int NeedsRedeploy,
    long Requests,
    long Errors,
    double ErrorRate,
    double P50Ms,
    double P95Ms,
    long LatencySamples,
    double ProcessorMs,
    long BytesIn,
    long BytesOut,
    long ActiveStreams,
    long ActiveSockets,
    long BackgroundRuns,
    long BackgroundFailures,
    long DeadLetters);

internal sealed record ProjectAppMetricsRow(
    string App,
    string Url,
    string Version,
    DateTimeOffset LastDeploy,
    string State,
    bool NeedsRedeploy,
    int? RolloutPercent,
    long Requests,
    long Errors,
    double ErrorRate,
    double P50Ms,
    double P95Ms,
    long LatencySamples,
    double ProcessorMs,
    long BytesIn,
    long BytesOut,
    long ActiveStreams,
    long ActiveSockets,
    long BackgroundRuns,
    long BackgroundFailures,
    long DeadLetters,
    IReadOnlyList<ProjectAppSparklinePoint> Series);

internal sealed record ProjectAppsMetricsResponse(
    string ProjectId,
    string Range,
    DateTimeOffset Start,
    DateTimeOffset End,
    long StepSeconds,
    ProjectAppsMetricsTotals Totals,
    IReadOnlyList<ProjectAppsMetricsPoint> Series,
    IReadOnlyList<ProjectAppMetricsRow> Apps,
    AppMetricsCoverage Coverage);

internal sealed record ProjectAppPartialMetrics(
    string App,
    long ActiveStreams,
    long ActiveSockets,
    IReadOnlyList<AppMetricPartialBucket> Buckets);

internal sealed record ProjectAppsPartialResponse(
    string Node,
    string Region,
    long ActiveStreams,
    long ActiveSockets,
    IReadOnlyList<ProjectAppPartialMetrics> Apps);

internal readonly union ProjectAppsPartialOutcome(
    ProjectAppsPartialResponse,
    AppMetricsPeerUnreachable,
    AppMetricsPeerRejected);

internal readonly union ProjectAppsMetricsQueryOutcome(
    ProjectAppsMetricsResponse,
    AppMetricsInvalidRange,
    AppMetricsStorageFailure);

internal sealed class FleetAppLocalEntry(string id)
{
    public string Id { get; } = id;
    public AppMetricTotals Minute { get; } = new();
    public AppMetricTotals Hour { get; } = new();
    public long ActiveStreams { get; set; }
    public long ActiveSockets { get; set; }

    public AppInstanceNodeMetrics? Instances { get; set; }

    public bool HasActivity =>
        Instances is not null ||
        !Minute.IsEmpty
        || !Hour.IsEmpty
        || ActiveStreams > 0
        || ActiveSockets > 0;
}

internal sealed class FleetLocalMetricsSnapshot
{
    public Dictionary<string, FleetAppLocalEntry> ByAppId { get; } = new(StringComparer.Ordinal);
    public long TotalActiveStreams { get; set; }
    public long TotalActiveSockets { get; set; }
    public long BackgroundFailed1h { get; set; }

    public FleetAppLocalEntry GetOrCreate(string appId)
    {
        if (!ByAppId.TryGetValue(appId, out var entry))
        {
            entry = new FleetAppLocalEntry(appId);
            ByAppId[appId] = entry;
        }

        return entry;
    }
}

internal readonly union FleetLocalMetricsOutcome(FleetLocalMetricsSnapshot, AppMetricsStorageFailure);

internal sealed class ProjectLocalMetricsData
{
    public Dictionary<string, Dictionary<long, AppMetricTotals>> ByApp { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, (long Streams, long Sockets)> Gauges { get; } = new(StringComparer.Ordinal);
    public long ActiveStreams { get; set; }
    public long ActiveSockets { get; set; }

    public void Add(string app, long bucketEpoch, AppMetricTotals values)
    {
        if (!ByApp.TryGetValue(app, out var series))
        {
            series = [];
            ByApp[app] = series;
        }

        if (!series.TryGetValue(bucketEpoch, out var target))
        {
            target = new AppMetricTotals();
            series[bucketEpoch] = target;
        }

        target.Add(values, sumPeaks: false);
    }

    public ProjectAppsPartialResponse ToPartial(string node, string region)
    {
        var apps = new List<ProjectAppPartialMetrics>(Math.Max(ByApp.Count, Gauges.Count));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (app, series) in ByApp)
        {
            seen.Add(app);
            var gauge = Gauges.GetValueOrDefault(app);
            var buckets = new List<AppMetricPartialBucket>(series.Count);
            foreach (var (epoch, totals) in series)
            {
                if (!totals.IsEmpty)
                {
                    buckets.Add(totals.ToPartialBucket(epoch));
                }
            }

            apps.Add(new ProjectAppPartialMetrics(app, gauge.Streams, gauge.Sockets, buckets));
        }

        foreach (var (app, gauge) in Gauges)
        {
            if (seen.Add(app) && (gauge.Streams > 0 || gauge.Sockets > 0))
            {
                apps.Add(new ProjectAppPartialMetrics(app, gauge.Streams, gauge.Sockets, []));
            }
        }

        return new ProjectAppsPartialResponse(node, region, ActiveStreams, ActiveSockets, apps);
    }
}

internal readonly union ProjectLocalMetricsOutcome(ProjectLocalMetricsData, AppMetricsStorageFailure);

internal static class AppFleetWindows
{
    public const long FiveMinuteStep = 300;
    public const long SixHourStep = 21600;

    public static AppMetricsWindowOutcome ResolveProjectRange(string? range, DateTimeOffset now)
    {
        var epoch = now.ToUnixTimeSeconds();
        var normalized = string.IsNullOrWhiteSpace(range) ? "1h" : range.Trim().ToLowerInvariant();
        return normalized switch
        {
            "1h" => Build("1h", AppMetricsWindow.MinuteTable, epoch, FiveMinuteStep, 12),
            "24h" => Build("24h", AppMetricsWindow.HourTable, epoch, AppMetricsWindow.HourStep, 24),
            "7d" => Build("7d", AppMetricsWindow.HourTable, epoch, SixHourStep, 28),
            "30d" => Build("30d", AppMetricsWindow.HourTable, epoch, AppMetricsWindow.DayStep, 30),
            var other => new AppMetricsInvalidRange(other, "range must be one of 1h, 24h, 7d, 30d."),
        };
    }

    public static long[][] ToHistogramPairs(ReadOnlySpan<long> counts)
    {
        var nonZero = 0;
        var limit = Math.Min(counts.Length, AppDurationHistogram.BucketCount);
        for (var i = 0; i < limit; i++)
        {
            if (counts[i] > 0)
            {
                nonZero++;
            }
        }

        if (nonZero == 0)
        {
            return [];
        }

        var pairs = new long[nonZero][];
        var offset = 0;
        for (var i = 0; i < limit; i++)
        {
            var count = counts[i];
            if (count > 0)
            {
                pairs[offset++] = [i, count];
            }
        }

        return pairs;
    }

    private static AppMetricsWindow Build(string range, string table, long epoch, long step, int points)
    {
        var end = AppMetricsWindow.Floor(epoch, step) + step;
        return new AppMetricsWindow(range, table, end - (step * points), end, step);
    }
}
