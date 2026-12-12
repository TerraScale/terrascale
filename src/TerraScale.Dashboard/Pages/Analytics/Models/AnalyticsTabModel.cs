using System.Globalization;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Analytics.Models;

public sealed record AnalyticsTabModel(
    string ProjectId,
    string Range,
    string? Database,
    string Sort,
    IReadOnlyList<DatabaseInfo> Databases,
    ProjectAnalytics? Analytics,
    DashboardError? AnalyticsError,
    MetricsSummary? Summary,
    DashboardError? SummaryError,
    DashboardError? DatabasesError,
    string LiveLabel)
{
    public string RangeUrl(string range) => AnalyticsRoutes.PageUrl(ProjectId, range, Database, Sort);

    public string DatabaseUrl(string? database) => AnalyticsRoutes.PageUrl(ProjectId, Range, database, Sort);

    public string SortUrl(string sort) => AnalyticsRoutes.PageUrl(ProjectId, Range, Database, sort);

    public string Interval => Range switch
    {
        "1h" => "Per minute",
        "30d" => "Daily",
        _ => "Hourly",
    };

    public string Scope => Database ?? "All databases";

    public long BytesIn => Analytics?.Totals.BytesIn ?? Summary?.BytesIn ?? 0;

    public long BytesOut => Analytics?.Totals.BytesOut ?? Summary?.BytesOut ?? 0;

    public AnalyticsStorage Storage => Analytics?.Storage ?? (Summary is { } summary
        ? new AnalyticsStorage(summary.HotDbBytes, summary.ColdDbBytes, summary.BlobBytes, summary.HotDbBytes + summary.ColdDbBytes + summary.BlobBytes)
        : new AnalyticsStorage(0, 0, 0, 0));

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
                $"node {node.Node} ({node.Region}) from {node.Since.ToUniversalTime():yyyy-MM-dd HH:mm} UTC: {node.Reason}"))) + ". They fill in when the node answers again."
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
}
