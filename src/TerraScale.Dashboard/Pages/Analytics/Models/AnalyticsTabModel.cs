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
    DashboardError? DatabasesError,
    string LiveLabel)
{
    public bool HasTraffic => Requests > 0 || BytesIn > 0 || BytesOut > 0;

    public long BytesIn => Analytics?.Totals.BytesIn ?? Summary?.BytesIn ?? 0;

    public long BytesOut => Analytics?.Totals.BytesOut ?? Summary?.BytesOut ?? 0;

    public string RangeUrl(string range) => AnalyticsRoutes.PageUrl(ProjectId, range, Database);

    public string DatabaseChangeExpression =>
        $"window.location.assign({DashboardJson.JsString(AnalyticsRoutes.PageUrl(ProjectId, Range, null))} + (el.value && el.value !== '{AnalyticsRoutes.AllDatabases}' ? '&{AnalyticsRoutes.DatabaseQuery}=' + encodeURIComponent(el.value) : ''))";

    public IReadOnlyList<string> SeriesLabels =>
        Analytics is { } analytics ? [.. analytics.Series.Select(bucket => AnalyticsRoutes.BucketLabel(bucket.BucketStart, Range))] : [];

    public IReadOnlyList<ChartSeries> RequestSeries =>
        Analytics is { } analytics
            ? [new ChartSeries("Requests", [.. analytics.Series.Select(static bucket => (double)bucket.Requests)], DashboardTones.Accent)]
            : [];

    public IReadOnlyList<ChartSeries> ErrorSeries =>
        Analytics is { } analytics
            ? [new ChartSeries("Errors", [.. analytics.Series.Select(static bucket => (double)bucket.Errors)], DashboardTones.Danger)]
            : [];

    public IReadOnlyList<ChartSeries> LatencySeries =>
        Analytics is { } analytics
            ?
            [
                new ChartSeries("p50", [.. analytics.Series.Select(static bucket => LatencySample(bucket.P50Ms))], DashboardTones.Ok),
                new ChartSeries("p95", [.. analytics.Series.Select(static bucket => LatencySample(bucket.P95Ms))], DashboardTones.Accent),
                new ChartSeries("p99", [.. analytics.Series.Select(static bucket => LatencySample(bucket.P99Ms))], "violet"),
            ]
            : [];

    private static double LatencySample(double value) => value > 0d ? value : double.NaN;

    public AnalyticsStorage? Storage => Analytics?.Storage ?? (Summary is { } summary
        ? new AnalyticsStorage(summary.HotDbBytes, summary.ColdDbBytes, summary.BlobBytes, summary.HotDbBytes + summary.ColdDbBytes + summary.BlobBytes)
        : null);

    public long Requests => Analytics?.Totals.Requests ?? Summary?.Requests ?? 0L;

    public long Errors => Analytics is { } analytics ? analytics.Totals.Status4xx + analytics.Totals.Status5xx : Summary?.Errors ?? 0L;

    public double ErrorRate => Analytics?.Totals.ErrorRate ?? Summary?.ErrorRate ?? 0d;

    public double P50 => Analytics?.Totals.LatencyMs.P50 ?? Summary?.P50Ms ?? 0d;

    public double P95 => Analytics?.Totals.LatencyMs.P95 ?? Summary?.P95Ms ?? 0d;

    public double P99 => Analytics?.Totals.LatencyMs.P99 ?? Summary?.P99Ms ?? 0d;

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
                $"node {node.Node} ({node.Region}) from {node.Since.ToUniversalTime():yyyy-MM-dd HH:mm} UTC: {node.Reason}"))) + "."
            : Coverage is { Complete: false } ? "Some nodes did not report metrics for this range." : null;

    public IReadOnlyList<AnalyticsEndpointStat> Endpoints =>
        Analytics is { } analytics ? [.. analytics.Endpoints.OrderByDescending(static endpoint => endpoint.Requests)] : [];
}
