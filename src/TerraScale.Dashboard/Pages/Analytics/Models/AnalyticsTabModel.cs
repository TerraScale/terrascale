using System.Globalization;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Analytics.Models;

public sealed record AnalyticsTabModel(
    string ProjectId,
    string Range,
    string? Database,
    string Sort,
    DatabaseChoices Choices,
    ProjectAnalytics? Analytics,
    DashboardError? AnalyticsError,
    MetricsSummary? Summary,
    DashboardError? SummaryError,
    DashboardError? DatabasesError,
    string LiveLabel)
{
    public DatabaseTarget? Target { get; init; }

    public string? Tenant { get; init; }

    public DateTimeOffset LoadedAt { get; init; }

    public string CurrentUrl => AnalyticsRoutes.PageUrl(ProjectId, Range, Database, Sort, Tenant);

    public string? TenantDisplayName => Target?.TenantDisplayName;

    public static string FragmentRoute => DashboardTabs.FragmentUrl(AnalyticsRoutes.Key, null);

    public static string FormAction => DashboardTabs.PageUrl(AnalyticsRoutes.Key, null);

    public IReadOnlyList<(string Name, string? Value)> PickerFields =>
    [
        (DashboardTabScopes.ProjectQuery, ProjectId),
        (AnalyticsRoutes.RangeQuery, Range == AnalyticsRoutes.DefaultRange ? null : Range),
        (AnalyticsRoutes.DatabaseQuery, Database),
        (DatabaseTargets.TenantQuery, Database is null ? null : Tenant),
        (AnalyticsRoutes.SortQuery, Sort == AnalyticsRoutes.ByRequests ? null : Sort),
    ];

    public string PickerUrl(string? database) =>
        AnalyticsRoutes.PageUrl(ProjectId, Range, database, Sort, TenantFor(database));

    public string BrowseUrl(string? search, string? cursor) =>
        AnalyticsRoutes.PageUrl(ProjectId, Range, Database, Sort, Tenant, search, cursor);

    public string ExplorerUrl => DashboardTabs.PageUrl("explorer", ProjectId);

    public string UsageUrl => DashboardTabs.PageUrl(DashboardTabs.UsageKey, ProjectId);

    public string BillingUrl => DashboardTabs.PageUrl(DashboardTabs.BillingKey, ProjectId);

    public static string QuickstartUrl => $"{DashboardUrls.Docs}/quickstart";

    public string RangeUrl(string range) => AnalyticsRoutes.PageUrl(ProjectId, range, Database, Sort, Tenant);

    public string DatabaseUrl(string? database) => AnalyticsRoutes.PageUrl(ProjectId, Range, database, Sort, TenantFor(database));

    public string SortUrl(string sort) => AnalyticsRoutes.PageUrl(ProjectId, Range, Database, sort, Tenant);

    private string? TenantFor(string? database) =>
        database is null
            ? null
            : string.Equals(database, Database, StringComparison.Ordinal)
                ? Tenant
                : Choices.Items.FirstOrDefault(item => string.Equals(item.Name, database, StringComparison.Ordinal))?.Tenant?.TenantId;

    public string Interval => Range switch
    {
        "1h" => "Per minute",
        "30d" => "Daily",
        _ => "Hourly",
    };

    public string Scope => Database is null ? "All databases" : TenantDisplayName is { } tenant ? $"{tenant} ({Database})" : Database;

    public long BytesIn => Analytics?.Totals.BytesIn ?? Summary?.BytesIn ?? 0;

    public long BytesOut => Analytics?.Totals.BytesOut ?? Summary?.BytesOut ?? 0;

    public long TotalBytes => BytesIn + BytesOut;

    public AnalyticsStorage Storage => Analytics?.Storage ?? (Summary is { } summary
        ? new AnalyticsStorage(summary.HotDbBytes, summary.ColdDbBytes, summary.BlobBytes, summary.HotDbBytes + summary.ColdDbBytes + summary.BlobBytes)
        : new AnalyticsStorage(0, 0, 0, 0));

    public long Requests => Analytics?.Totals.Requests ?? Summary?.Requests ?? 0L;

    public long Errors => Analytics is { } analytics ? analytics.Totals.Status4xx + analytics.Totals.Status5xx : Summary?.Errors ?? 0L;

    public double ErrorRate => Analytics?.Totals.ErrorRate ?? Summary?.ErrorRate ?? 0d;

    public double P50 => Analytics?.Totals.LatencyMs.P50 ?? Summary?.P50Ms ?? 0d;

    public double P95 => Analytics?.Totals.LatencyMs.P95 ?? Summary?.P95Ms ?? 0d;

    public double P99 => Analytics?.Totals.LatencyMs.P99 ?? Summary?.P99Ms ?? 0d;

    public bool HasTraffic => Requests > 0 || BytesIn > 0 || BytesOut > 0;

    public bool HasLatency => Requests > 0 && (P50 > 0d || P95 > 0d || P99 > 0d);

    public string SuccessRateDisplay
    {
        get
        {
            if (Requests <= 0L)
            {
                return "—";
            }

            var ratio = Math.Clamp(1d - ErrorRate, 0d, 1d);
            return ratio switch
            {
                >= 1d => "100%",
                >= 0.9999d => "99.99%",
                _ => (Math.Floor(ratio * 10000d) / 100d).ToString("0.##", CultureInfo.InvariantCulture) + "%",
            };
        }
    }

    public AnalyticsCharts BuildCharts() =>
        AnalyticsCharts.FromSeries(Analytics?.Series, Range, LoadedAt, Analytics?.Totals);

    public IReadOnlyList<(string Range, string Label)> WiderRanges => Range switch
    {
        "1h" => [("24h", "Try 24h"), ("7d", "Try 7d")],
        "24h" => [("7d", "Try 7d"), ("30d", "Try 30d")],
        "7d" => [("30d", "Try 30d")],
        _ => [],
    };

    public IReadOnlyList<BreakdownBarItem> StatusBreakdown => Analytics is { Totals: { Requests: > 0 } totals }
        ? [
            new BreakdownBarItem(
                "2xx Successful",
                DashboardFormat.Count(totals.Status2xx),
                Share(totals.Status2xx, totals.Requests),
                Tone: DashboardTones.Ok),
            new BreakdownBarItem(
                "4xx Client errors",
                DashboardFormat.Count(totals.Status4xx),
                Share(totals.Status4xx, totals.Requests),
                Tone: DashboardTones.Warn),
            new BreakdownBarItem(
                "5xx Server errors",
                DashboardFormat.Count(totals.Status5xx),
                Share(totals.Status5xx, totals.Requests),
                Tone: DashboardTones.Danger),
        ]
        : [];

    public IReadOnlyList<BreakdownBarItem> StorageBreakdown => Storage is { TotalBytes: > 0 } storage
        ? [
            new BreakdownBarItem(
                "Hot DB",
                DashboardFormat.Bytes(storage.HotDbBytes),
                Share(storage.HotDbBytes, storage.TotalBytes),
                $"{DashboardFormat.Count(storage.HotDbBytes)} B",
                DashboardTones.Accent),
            new BreakdownBarItem(
                "Cold DB",
                DashboardFormat.Bytes(storage.ColdDbBytes),
                Share(storage.ColdDbBytes, storage.TotalBytes),
                $"{DashboardFormat.Count(storage.ColdDbBytes)} B",
                "sky"),
            new BreakdownBarItem(
                "Object blobs",
                DashboardFormat.Bytes(storage.BlobBytes),
                Share(storage.BlobBytes, storage.TotalBytes),
                $"{DashboardFormat.Count(storage.BlobBytes)} B",
                "teal"),
        ]
        : [];

    public AnalyticsCoverage? Coverage => Analytics?.Coverage ?? Summary?.Coverage;

    public string? CoverageWarning => Coverage is { Complete: false }
        ? "Some activity is still being processed. Totals may change as more data becomes available."
        : null;

    public IReadOnlyList<AnalyticsEndpointStat> Endpoints => Analytics?.Endpoints is not { } endpoints
        ? []
        : Sort switch
        {
            "errors" => [.. endpoints.OrderByDescending(static e => e.Errors)],
            "rate" => [.. endpoints.OrderByDescending(EndpointErrorRate)],
            "p95" => [.. endpoints.OrderByDescending(static e => e.P95Ms)],
            "bytes" => [.. endpoints.OrderByDescending(static e => e.BytesOut)],
            _ => endpoints,
        };

    public static double EndpointErrorRate(AnalyticsEndpointStat endpoint)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        return endpoint.Requests == 0 ? 0 : (double)endpoint.Errors / endpoint.Requests;
    }

    private static double Share(long part, long total) =>
        total > 0 ? Math.Clamp((double)part / total * 100d, 0d, 100d) : 0d;
}
