using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Background;
using TerraScale.Server.Features.Hosting.Edge.Live;
using TerraScale.Server.Features.Hosting.Edge.Sockets;
using TerraScale.Server.Features.Hosting.Metrics;

namespace TerraScale.Server.Features.Hosting.Fleet;

internal delegate (int Busy, int Queued) AppFleetWasmLoadProvider();

internal sealed class AppFleetService(
    ServerConfig config,
    AppFleetCatalog catalog,
    AppMetricsStore metricsStore,
    TimeProvider timeProvider,
    AppWasmThreads? wasmThreads = null,
    AppModuleCache? moduleCache = null,
    AppSocketHub? socketHub = null,
    AppLiveHub? liveHub = null,
    IEnumerable<IHostedService>? hostedServices = null,
    AppFleetWasmLoadProvider? wasmLoadProvider = null)
{
    private readonly BackgroundHostedService? _background = hostedServices?.OfType<BackgroundHostedService>().FirstOrDefault();

    public async ValueTask<HostingFleetResponse> BuildAsync(
        string? sinceRevision,
        string? cursor,
        int limit,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var nowEpoch = now.ToUnixTimeSeconds();
        var currentMinute = AppMetricsWindow.Floor(nowEpoch, AppMetricsWindow.MinuteStep);
        var lastCompleteMinute = currentMinute - AppMetricsWindow.MinuteStep;
        var hourEnd = currentMinute + AppMetricsWindow.MinuteStep;
        var hourStart = hourEnd - AppMetricsWindow.HourStep;

        var snapshot = await catalog.GetSnapshotAsync(cancellationToken).ConfigureAwait(false);
        var isContinuation = !string.IsNullOrEmpty(cursor);

        HostingFleetApp[]? apps;
        string? nextCursor;
        if (!isContinuation
            && !string.IsNullOrEmpty(sinceRevision)
            && string.Equals(sinceRevision, snapshot.Revision, StringComparison.Ordinal))
        {
            apps = null;
            nextCursor = null;
        }
        else
        {
            (apps, nextCursor) = snapshot.Slice(cursor, limit);
        }

        HostingFleetAppMetric[] metrics;
        long totalStreams = 0;
        long totalSockets = socketHub?.ActiveCount ?? 0;
        long backgroundFailed1h = 0;

        if (isContinuation)
        {
            metrics = [];
        }
        else
        {
            var localOutcome = await metricsStore.ReadFleetLocalAsync(lastCompleteMinute, hourStart, hourEnd, cancellationToken).ConfigureAwait(false);
            if (localOutcome is FleetLocalMetricsSnapshot local)
            {
                totalStreams = local.TotalActiveStreams;
                foreach (var (id, live) in liveHub?.SnapshotAppCounts() ?? [])
                {
                    var entry = local.GetOrCreate(id);
                    totalStreams += Math.Max(0, live - entry.ActiveStreams);
                    entry.ActiveStreams = Math.Max(live, entry.ActiveStreams);
                }

                totalSockets = local.TotalActiveSockets;
                foreach (var (key, sockets) in socketHub?.SnapshotAppCounts() ?? [])
                {
                    var entry = local.GetOrCreate(key.Id);
                    totalSockets += Math.Max(0, sockets - entry.ActiveSockets);
                    entry.ActiveSockets = Math.Max(sockets, entry.ActiveSockets);
                }

                backgroundFailed1h = local.BackgroundFailed1h;
                metrics = BuildMetrics(local, lastCompleteMinute);
            }
            else
            {
                metrics = [];
            }
        }

        var (busy, queued) = wasmLoadProvider?.Invoke() ?? (0, 0);
        var totals = new HostingFleetTotals(
            snapshot.Apps.Length,
            snapshot.NeedsRedeploy,
            totalStreams,
            totalSockets,
            Math.Max(0, busy),
            wasmThreads?.ThreadCount ?? 0,
            Math.Max(0, queued),
            moduleCache?.Count ?? 0,
            moduleCache?.TotalBytes ?? 0,
            _background?.Scheduler.RunningTotal ?? 0,
            backgroundFailed1h);

        return new HostingFleetResponse(
            Version: 1,
            Node: config.Node,
            Region: config.Region,
            At: now,
            Enabled: true,
            CatalogRevision: snapshot.Revision,
            Histogram: HostingFleetHistogramSpec.Default,
            Apps: apps,
            NextCursor: nextCursor,
            Metrics: metrics,
            Totals: totals);
    }

    public static HostingFleetResponse Disabled(ServerConfig config, TimeProvider timeProvider, string? sinceRevision, string? cursor)
    {
        var omitApps = string.IsNullOrEmpty(cursor) && string.Equals(sinceRevision, "0", StringComparison.Ordinal);
        return new HostingFleetResponse(
            Version: 1,
            Node: config.Node,
            Region: config.Region,
            At: timeProvider.GetUtcNow(),
            Enabled: false,
            CatalogRevision: "0",
            Histogram: HostingFleetHistogramSpec.Default,
            Apps: omitApps ? null : [],
            NextCursor: null,
            Metrics: [],
            Totals: HostingFleetTotals.Empty);
    }

    private static HostingFleetAppMetric[] BuildMetrics(FleetLocalMetricsSnapshot local, long minuteEpoch)
    {
        if (local.ByAppId.Count == 0)
        {
            return [];
        }

        var minuteTimestamp = DateTimeOffset.FromUnixTimeSeconds(minuteEpoch);
        var items = new List<HostingFleetAppMetric>(local.ByAppId.Count);
        foreach (var entry in local.ByAppId.Values)
        {
            if (!entry.HasActivity)
            {
                continue;
            }

            var minute = entry.Minute;
            var hour = entry.Hour;
            items.Add(new HostingFleetAppMetric(
                Id: entry.Id,
                Minute: minuteTimestamp,
                Requests: minute.Requests,
                Errors: minute.Errors,
                ClientErrors: minute.ErrorsClient,
                DurationHistogram: AppFleetWindows.ToHistogramPairs(minute.Histogram),
                ProcessorMs: AppDurationHistogram.Round(minute.ProcessorUs / 1000.0),
                BytesIn: minute.BytesIn,
                BytesOut: minute.BytesOut,
                Streams: entry.ActiveStreams,
                Sockets: entry.ActiveSockets,
                BackgroundRuns: minute.BackgroundRuns,
                BackgroundFailures: minute.BackgroundFailures,
                DeadLetters: minute.DeadLetters,
                Hour: new HostingFleetAppHourMetric(
                    Requests: hour.Requests,
                    Errors: hour.Errors,
                    ProcessorMs: AppDurationHistogram.Round(hour.ProcessorUs / 1000.0),
                    DurationHistogram: AppFleetWindows.ToHistogramPairs(hour.Histogram)))
            {
                InstanceMetrics = entry.Instances,
            });
        }

        items.Sort(static (a, b) => string.CompareOrdinal(a.Id, b.Id));
        return [.. items];
    }
}
