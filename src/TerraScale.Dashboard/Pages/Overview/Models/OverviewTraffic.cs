using System.Globalization;
using TerraScale.Dashboard.Pages.Analytics.Models;

namespace TerraScale.Dashboard.Pages.Overview.Models;

public enum OverviewHealth
{
    Unavailable,
    NoTraffic,
    Serving,
    ClientErrors,
    ServerErrors,
}

public sealed record OverviewRegion(RegionMeta Meta, bool Reporting, DateTimeOffset? MissingSince, string? Reason);

public sealed record OverviewTraffic(
    string ProjectId,
    string Range,
    ProjectAnalytics? Analytics,
    DashboardError? Error,
    DateTimeOffset LoadedAt)
{
    public const double ServerErrorWarn = 0.001d;

    public const double ServerErrorDanger = 0.01d;

    public const double ErrorWarn = 0.01d;

    private OverviewCharts? charts;

    public bool Loaded => Analytics is not null;

    public AnalyticsTotals? Totals => Analytics?.Totals;

    public long Requests => Totals?.Requests ?? 0L;

    public bool HasTraffic => Requests > 0;

    public long Status4xx => Totals?.Status4xx ?? 0L;

    public long Status5xx => Totals?.Status5xx ?? 0L;

    public long Errors => Status4xx + Status5xx;

    public double ErrorRate => HasTraffic ? (double)Errors / Requests : 0d;

    public double ServerErrorRate => HasTraffic ? (double)Status5xx / Requests : 0d;

    public LatencySummary? Latency => HasTraffic ? Totals?.LatencyMs : null;

    public AnalyticsStorage? Storage => Analytics?.Storage;

    public AnalyticsCoverage? Coverage => Analytics?.Coverage;

    public bool Partial => Coverage is { Complete: false };

    public string RangeLabel => Range switch
    {
        "1h" => "last hour",
        "7d" => "last 7 days",
        "30d" => "last 30 days",
        _ => "last 24 hours",
    };

    public string Interval => Range switch
    {
        "1h" => "Per minute",
        "30d" => "Daily",
        _ => "Hourly",
    };

    public string IntervalUnit => Range switch
    {
        "1h" => "minute",
        "30d" => "day",
        _ => "hour",
    };

    public string Window => string.Join(
        " · ",
        new[] { "All databases", $"Last {Range}", Interval, "UTC" });

    public string Freshness => $"Updated {DashboardFormat.Time(LoadedAt)}";

    public string LoadedAtIso => LoadedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    public OverviewHealth Health => this switch
    {
        { Loaded: false } => OverviewHealth.Unavailable,
        { HasTraffic: false } => OverviewHealth.NoTraffic,
        { ServerErrorRate: >= ServerErrorWarn } => OverviewHealth.ServerErrors,
        { ErrorRate: >= ErrorWarn } => OverviewHealth.ClientErrors,
        _ => OverviewHealth.Serving,
    };

    public string StatusLabel => Health switch
    {
        OverviewHealth.Unavailable => "Metrics unavailable",
        OverviewHealth.NoTraffic => "No traffic",
        OverviewHealth.ServerErrors => ServerErrorRate >= ServerErrorDanger ? "Server errors" : "Some server errors",
        OverviewHealth.ClientErrors => "Elevated client errors",
        _ => "Serving requests",
    };

    public string StatusTone => Health switch
    {
        OverviewHealth.Unavailable or OverviewHealth.NoTraffic => DashboardTones.Muted,
        OverviewHealth.ServerErrors => ServerErrorRate >= ServerErrorDanger ? DashboardTones.Danger : DashboardTones.Warn,
        OverviewHealth.ClientErrors => DashboardTones.Warn,
        _ => DashboardTones.Ok,
    };

    public string StatusDetail => Health switch
    {
        OverviewHealth.Unavailable => "Traffic metrics could not be loaded",
        OverviewHealth.NoTraffic => $"No requests in the {RangeLabel}",
        _ => $"{DashboardFormat.Compact(Requests)} requests · {AnalyticsRoutes.ErrorRate(ServerErrorRate)} 5xx in the {RangeLabel}",
    } + (Partial ? " · partial data" : string.Empty);

    public string RequestsDisplay => Loaded ? DashboardFormat.Compact(Requests) : "—";

    public string RequestsTitle => Loaded ? DashboardFormat.Count(Requests) : "Unavailable";

    public string RequestsDetail => this switch
    {
        { Loaded: false } => "Metrics unavailable",
        { HasTraffic: false } => $"None in the {RangeLabel}",
        _ => $"{DashboardFormat.Compact(Totals!.Status2xx)} succeeded · peak {DashboardFormat.Compact(Charts?.PeakRequests ?? 0)}",
    };

    public string ErrorRateDisplay => HasTraffic ? AnalyticsRoutes.ErrorRate(ErrorRate) : "—";

    public string ErrorDetail => this switch
    {
        { Loaded: false } => "Metrics unavailable",
        { HasTraffic: false } => "No requests to measure",
        _ => $"{DashboardFormat.Compact(Status4xx)} 4xx · {DashboardFormat.Compact(Status5xx)} 5xx",
    };

    public string ErrorTone => this switch
    {
        { HasTraffic: false } => DashboardTones.Muted,
        { ServerErrorRate: >= ServerErrorDanger } => DashboardTones.Danger,
        { ErrorRate: >= ErrorWarn } => DashboardTones.Warn,
        { ServerErrorRate: >= ServerErrorWarn } => DashboardTones.Warn,
        _ => DashboardTones.Muted,
    };

    public string SuccessDisplay => HasTraffic ? SuccessPercent(1d - ServerErrorRate) : "—";

    public string SuccessDetail => this switch
    {
        { Loaded: false } => "Metrics unavailable",
        { HasTraffic: false } => "Measured from requests only",
        _ => $"{DashboardFormat.Count(Requests - Status5xx)} of {DashboardFormat.Count(Requests)} without 5xx",
    };

    public string SuccessTone => this switch
    {
        { HasTraffic: false } => DashboardTones.Muted,
        { ServerErrorRate: >= ServerErrorDanger } => DashboardTones.Danger,
        { ServerErrorRate: >= ServerErrorWarn } => DashboardTones.Warn,
        _ => DashboardTones.Muted,
    };

    public string LatencyDisplay => Latency is { } latency ? AnalyticsRoutes.Milliseconds(latency.P95) : "—";

    public string LatencyDetail => Latency is { } latency
        ? $"p50 {AnalyticsRoutes.Milliseconds(latency.P50)} · p99 {AnalyticsRoutes.Milliseconds(latency.P99)}"
        : Loaded ? "No timed requests" : "Metrics unavailable";

    public string LatencyBreakdown => Latency is { } latency
        ? $"p50 {AnalyticsRoutes.Milliseconds(latency.P50)} · p95 {AnalyticsRoutes.Milliseconds(latency.P95)} · p99 {AnalyticsRoutes.Milliseconds(latency.P99)}"
        : "No timed requests";

    public string StoredDisplay => Storage is { } storage ? DashboardFormat.Bytes(storage.TotalBytes) : "—";

    public string StoredDetail => Storage is { } storage
        ? $"Documents {DashboardFormat.Bytes(storage.HotDbBytes + storage.ColdDbBytes)} · Files {DashboardFormat.Bytes(storage.BlobBytes)}"
        : "Storage unavailable";

    public string TransferDisplay => Loaded ? DashboardFormat.Bytes(Totals!.BytesIn + Totals.BytesOut) : "—";

    public string TransferDetail => Loaded
        ? $"In {DashboardFormat.Bytes(Totals!.BytesIn)} · Out {DashboardFormat.Bytes(Totals.BytesOut)}"
        : "Metrics unavailable";

    public OverviewCharts? Charts => charts ??= Analytics is { Series.Count: > 0 } analytics ? new OverviewCharts(analytics.Series, Range, LoadedAt, Status5xx > 0) : null;

    public IReadOnlyList<AnalyticsEndpointStat> TopEndpoints => Analytics?.Endpoints is { } endpoints
        ? [.. endpoints.Where(static item => item.Requests > 0).Take(OverviewRoutes.EndpointLimit)]
        : [];

    public int EndpointCount => Analytics?.Endpoints.Count(static item => item.Requests > 0) ?? 0;

    public IReadOnlyList<OverviewRegion> Regions
    {
        get
        {
            if (Coverage is not { } coverage)
            {
                return [];
            }

            var missing = coverage.Missing
                .GroupBy(static node => node.Region, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(static group => group.Key, static group => group.MinBy(static node => node.Since)!, StringComparer.OrdinalIgnoreCase);
            var regions = coverage.Nodes.Select(static node => node.Region)
                .Concat(missing.Keys)
                .Where(static code => code is { Length: > 0 })
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase);
            return
            [
                .. regions.Select(code => missing.TryGetValue(code, out var gap)
                    ? new OverviewRegion(RegionCatalog.Resolve(code), false, gap.Since, gap.Reason)
                    : new OverviewRegion(RegionCatalog.Resolve(code), true, null, null)),
            ];
        }
    }

    public string RegionsSummary => Regions switch
    {
        { Count: 0 } => Loaded ? "No region coverage reported" : "Unavailable",
        var regions => string.Join(" · ", regions.Select(static region => region.Meta.Code.ToUpperInvariant())),
    };

    public string? CoverageWarning => Partial
        ? $"{string.Join(", ", Regions.Where(static region => !region.Reporting).Select(static region => region.Meta.Code.ToUpperInvariant()))} not reporting. Totals may rise as delayed data arrives."
        : null;

    public string MetricsUrl => AnalyticsRoutes.PageUrl(ProjectId, Range, null, AnalyticsRoutes.ByRequests);

    public string RangeUrl(string range) => OverviewRoutes.RangeUrl(ProjectId, range);

    public string TrafficUrl(string range) => OverviewRoutes.TrafficUrl(ProjectId, range);

    public IReadOnlyList<string> WiderRanges => [.. OverviewRoutes.Ranges.SkipWhile(item => item != Range).Skip(1)];

    public static double Share(long part, long total) =>
        total > 0 ? Math.Clamp((double)part / total * 100d, 0d, 100d) : 0d;

    private static string SuccessPercent(double ratio) => ratio switch
    {
        >= 1d => "100%",
        >= 0.9999d => "99.99%",
        _ => (Math.Floor(ratio * 10000d) / 100d).ToString("0.##", CultureInfo.InvariantCulture) + "%",
    };
}
