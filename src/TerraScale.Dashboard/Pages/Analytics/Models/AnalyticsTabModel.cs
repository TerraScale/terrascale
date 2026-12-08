using System.Globalization;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Analytics.Models;

public sealed record AnalyticsTabModel(
    string ProjectId,
    string Range,
    string? Database,
    IReadOnlyList<DatabaseInfo> Databases,
    ProjectAnalytics? Analytics,
    DashboardError? AnalyticsError,
    MetricsSummary? Summary,
    DashboardError? SummaryError,
    DashboardError? DatabasesError,
    string LiveLabel)
{
    public string RangeUrl(string range) => AnalyticsRoutes.PageUrl(ProjectId, range, Database);

    public string DatabaseChangeExpression =>
        $"window.location.assign({DashboardJson.JsString(AnalyticsRoutes.PageUrl(ProjectId, Range, null))} + (el.value && el.value !== '{AnalyticsRoutes.AllDatabases}' ? '&{AnalyticsRoutes.DatabaseQuery}=' + encodeURIComponent(el.value) : ''))";

    public IReadOnlyList<string> SeriesLabels =>
        Analytics is { } analytics ? [.. analytics.Series.Select(bucket => AnalyticsRoutes.BucketLabel(bucket.BucketStart, Range))] : [];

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

    public AnalyticsCoverage? Coverage => Analytics?.Coverage ?? Summary?.Coverage;

    public string CoverageLabel =>
        Coverage is { Nodes.Count: > 0 } coverage
            ? string.Create(
                CultureInfo.InvariantCulture,
                $"Data from {coverage.Nodes.Count} {(coverage.Nodes.Count == 1 ? "node" : "nodes")} in {string.Join(", ", coverage.Nodes.Select(static node => node.Region).Distinct(StringComparer.Ordinal))}")
            : string.Empty;

    public string? CoverageWarning =>
        Coverage is { Complete: false, Missing: { Count: > 0 } missing }
            ? "These figures leave out " + string.Join("; ", missing.Select(static node => string.Create(
                CultureInfo.InvariantCulture,
                $"node {node.Node} ({node.Region}) from {node.Since.ToUniversalTime():yyyy-MM-dd HH:mm} UTC: {node.Reason}"))) + ". They fill in when the node answers again."
            : null;

    public IReadOnlyList<AnalyticsEndpointStat> Endpoints =>
        Analytics is { } analytics ? [.. analytics.Endpoints.OrderByDescending(static endpoint => endpoint.Requests)] : [];
}
