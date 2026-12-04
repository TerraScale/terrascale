using System.Globalization;
using TerraScale.Dashboard.Pages.Keys;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Analytics;

public sealed record AnalyticsTabModel(
    string ProjectId,
    string Range,
    string? Database,
    IReadOnlyList<DatabaseInfo> Databases,
    ProjectAnalytics? Analytics,
    DashboardError? AnalyticsError,
    MetricsSummary? Summary,
    DashboardError? SummaryError,
    string LiveLabel)
{
    public string RangeUrl(string range) => ConsoleActions.Url("tabs", AnalyticsView.Key, ProjectId, (AnalyticsView.RangeQuery, range));

    public string DatabaseChangeExpression =>
        $"@get({DashboardJson.JsString(ConsoleActions.Url("tabs", AnalyticsView.Key, ProjectId))} + '&{AnalyticsView.DatabaseQuery}=' + encodeURIComponent(el.value || '{AnalyticsView.AllDatabases}'))";

    public IReadOnlyList<string> SeriesLabels =>
        Analytics is { } analytics ? [.. analytics.Series.Select(bucket => AnalyticsView.BucketLabel(bucket.BucketStart, Range))] : [];

    public IReadOnlyList<ChartSeries> TrafficSeries =>
        Analytics is { } analytics
            ?
            [
                new ChartSeries("Requests", [.. analytics.Series.Select(static bucket => (double)bucket.Requests)], DashboardTones.Accent),
                new ChartSeries("Errors", [.. analytics.Series.Select(static bucket => (double)bucket.Errors)], DashboardTones.Danger),
            ]
            : [];

    public IReadOnlyList<ChartSeries> LatencySeries =>
        Analytics is { } analytics
            ?
            [
                new ChartSeries("p50", [.. analytics.Series.Select(static bucket => bucket.P50Ms)], DashboardTones.Ok),
                new ChartSeries("p95", [.. analytics.Series.Select(static bucket => bucket.P95Ms)], DashboardTones.Warn),
                new ChartSeries("p99", [.. analytics.Series.Select(static bucket => bucket.P99Ms)], DashboardTones.Danger),
            ]
            : [];

    public IReadOnlyList<ChartSeries> StorageSeries
    {
        get
        {
            var (hot, cold, blob) = Storage;
            return
            [
                new ChartSeries("Hot DB", [hot], DashboardTones.Accent),
                new ChartSeries("Cold S3", [cold], DashboardTones.Info),
                new ChartSeries("Blob", [blob], DashboardTones.Warn),
            ];
        }
    }

    public (double Hot, double Cold, double Blob) Storage =>
        Summary is { } summary ? (summary.HotDbBytes, summary.ColdDbBytes, summary.BlobBytes)
        : Analytics is { } analytics ? (analytics.Storage.HotDbBytes, analytics.Storage.ColdDbBytes, analytics.Storage.BlobBytes)
        : (0d, 0d, 0d);

    public long TotalStorageBytes => Analytics?.Storage.TotalBytes ?? (long)(Storage.Hot + Storage.Cold + Storage.Blob);

    public long Requests => Summary?.Requests ?? Analytics?.Totals.Requests ?? 0L;

    public long Errors => Summary?.Errors ?? ((Analytics?.Totals.Status4xx ?? 0L) + (Analytics?.Totals.Status5xx ?? 0L));

    public double ErrorRate => Summary?.ErrorRate ?? Analytics?.Totals.ErrorRate ?? 0d;

    public double P50 => Summary?.P50Ms ?? Analytics?.Totals.LatencyMs.P50 ?? 0d;

    public double P95 => Summary?.P95Ms ?? Analytics?.Totals.LatencyMs.P95 ?? 0d;

    public double P99 => Summary?.P99Ms ?? Analytics?.Totals.LatencyMs.P99 ?? 0d;

    public IReadOnlyList<AnalyticsEndpointStat> Endpoints =>
        Analytics is { } analytics ? [.. analytics.Endpoints.OrderByDescending(static endpoint => endpoint.Requests)] : [];
}

public static class AnalyticsView
{
    public const string Key = "analytics";
    public const string RangeQuery = "range";
    public const string DatabaseQuery = "db";
    public const string AllDatabases = "*";

    public static readonly IReadOnlyList<string> Ranges = ["1h", "24h", "7d", "30d"];

    private static readonly HashSet<string> Kinds = new(StringComparer.Ordinal)
    {
        DashboardLiveKinds.MetricsFlushed,
        DashboardLiveKinds.DocumentInsert,
        DashboardLiveKinds.DocumentUpdate,
        DashboardLiveKinds.DocumentDelete,
        DashboardLiveKinds.FileUploaded,
        DashboardLiveKinds.FileDeleted,
        DashboardLiveKinds.DatabaseDeleted,
    };

    public static bool Relevant(DashboardLiveEvent live)
    {
        ArgumentNullException.ThrowIfNull(live);
        return Kinds.Contains(live.Kind);
    }

    public static void Remember(HttpContext context, DashboardTabScope scope)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (DashboardUrls.Query(context, RangeQuery) is { Length: > 0 } range && Ranges.Contains(range, StringComparer.Ordinal))
        {
            ViewSelections.Set(scope, RangeQuery, range);
        }

        if (DashboardUrls.Query(context, DatabaseQuery) is { Length: > 0 } database)
        {
            ViewSelections.Set(scope, DatabaseQuery, database);
        }
    }

    public static DatastarResponse Fragment(DashboardTabScope scope, DateTimeOffset now) =>
        DatastarResults.Stream((writer, cancellationToken) => RenderAsync(writer, scope, null, now, cancellationToken));

    public static async ValueTask RenderAsync(
        DatastarWriter writer,
        DashboardTabScope scope,
        DashboardLiveEvent? trigger,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (scope.ProjectId is not { Length: > 0 } projectId)
        {
            await ConsoleActions.PatchNoProjectAsync(writer, scope.Tab, cancellationToken);
            return;
        }

        var range = ViewSelections.Get(scope, RangeQuery) is { } stored && Ranges.Contains(stored, StringComparer.Ordinal) ? stored : Ranges[0];
        var database = ViewSelections.Get(scope, DatabaseQuery) is { Length: > 0 } selected && selected != AllDatabases ? selected : null;
        var analyticsRange = new AnalyticsRange(range);
        var databases = DatabasesOf(await scope.Client.Projects.ListDatabasesAsync(projectId, cancellationToken));
        var (analytics, analyticsError) = AnalyticsOf(await scope.Client.Analytics.GetAnalyticsAsync(projectId, analyticsRange, database, cancellationToken));
        var (summary, summaryError) = SummaryOf(await scope.Client.Analytics.GetMetricsSummaryAsync(projectId, analyticsRange, cancellationToken));
        var model = new AnalyticsTabModel(
            projectId,
            range,
            database,
            databases,
            analytics,
            analyticsError,
            database is null ? summary : null,
            summaryError,
            ConsoleActions.LiveLabel(trigger, now));
        await DashboardResponses.PatchTabAsync<AnalyticsTab>(writer, DashboardResponses.Parameters((nameof(AnalyticsTab.Model), model)), cancellationToken);
    }

    public static string BucketLabel(DateTimeOffset start, string range) =>
        start.ToUniversalTime().ToString(range is "7d" or "30d" ? "MM-dd" : "HH:mm", CultureInfo.InvariantCulture);

    public static string Milliseconds(double value) => string.Create(CultureInfo.InvariantCulture, $"{value:0.#} ms");

    private static IReadOnlyList<DatabaseInfo> DatabasesOf(ListDatabasesOutcome outcome) => outcome switch
    {
        IReadOnlyList<DatabaseInfo> items => [.. items.OrderBy(static database => database.Name, StringComparer.Ordinal)],
        ApiFailure => [],
    };

    private static (ProjectAnalytics? Analytics, DashboardError? Error) AnalyticsOf(GetAnalyticsOutcome outcome) => outcome switch
    {
        ProjectAnalytics analytics => (analytics, null),
        ApiFailure failure => (null, DashboardErrorMapper.Map(failure)),
    };

    private static (MetricsSummary? Summary, DashboardError? Error) SummaryOf(GetMetricsSummaryOutcome outcome) => outcome switch
    {
        MetricsSummary summary => (summary, null),
        ApiFailure failure => (null, DashboardErrorMapper.Map(failure)),
    };
}
