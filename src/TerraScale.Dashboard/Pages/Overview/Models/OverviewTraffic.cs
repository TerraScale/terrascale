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

public sealed record OverviewRegion(RegionMeta Meta, int Nodes, int Missing, DateTimeOffset? MissingSince, string? Reason)
{
    public bool Reporting => Missing == 0;

    public bool PartiallyReporting => Missing > 0 && Missing < Nodes;
}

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
    private IReadOnlyList<EndpointRow>? endpoints;

    public bool Loaded => Analytics is not null;

    public AnalyticsTotals? Totals => Analytics?.Totals;

    public long Requests => Totals?.Requests ?? 0L;

    public bool HasTraffic => Requests > 0;

    public bool OnlySetupTraffic => !Partial
        && Analytics is { } analytics
        && analytics.Endpoints.Where(static endpoint => endpoint.Requests > 0).All(static endpoint => endpoint.EndpointGroup is "databases" or "keys" or "webhooks" or "billing" or "analytics" or "other");

    public long Status4xx => Totals?.Status4xx ?? 0L;

    public long Status5xx => Totals?.Status5xx ?? 0L;

    public long Errors => Status4xx + Status5xx;

    public long ClientClosed => Totals?.ClientClosed ?? 0L;

    public long BytesIn => Totals?.BytesIn ?? 0L;

    public long BytesOut => Totals?.BytesOut ?? 0L;

    public long TotalBytes => BytesIn + BytesOut;

    public double ErrorRate => HasTraffic ? (double)Errors / Requests : 0d;

    public double ServerErrorRate => HasTraffic ? (double)Status5xx / Requests : 0d;

    public LatencySummary? Latency => HasTraffic && Totals?.LatencyMs is { } latency && (latency.P50 > 0d || latency.P95 > 0d || latency.P99 > 0d) ? latency : null;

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

    public string Window => $"L{RangeLabel[1..]} · all databases";

    public string Freshness => $"updated {DashboardFormat.Time(LoadedAt)}";

    public const string Lag = "The newest requests can take up to a minute to show here.";

    public string? Lead
    {
        get
        {
            if (Errors == 0)
            {
                return null;
            }

            var top = Analytics?.Endpoints.MaxBy(static endpoint => endpoint.Errors);
            var where = top is { Errors: > 0 } && top.Errors * 2 > Errors
                ? $", {(top.Errors >= Errors ? "all" : "most")} of them in {top.EndpointGroup}"
                : string.Empty;
            var what = this switch
            {
                { Status5xx: 0 } => $"{DashboardFormat.Count(Status4xx)} of {DashboardFormat.Count(Requests)} requests {(Status4xx == 1 ? "was" : "were")} rejected",
                { Status4xx: 0 } => $"{DashboardFormat.Count(Status5xx)} of {DashboardFormat.Count(Requests)} requests failed on our side",
                _ => $"{DashboardFormat.Count(Errors)} of {DashboardFormat.Count(Requests)} requests got an error: {DashboardFormat.Count(Status4xx)} rejected, {DashboardFormat.Count(Status5xx)} failed on our side",
            };
            return $"{what}{(Errors == 1 && where.Length > 0 ? $", in {top!.EndpointGroup}" : where)}.";
        }
    }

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
        OverviewHealth.Unavailable => "Traffic unavailable",
        OverviewHealth.NoTraffic => "No traffic",
        OverviewHealth.ServerErrors => ServerErrorRate >= ServerErrorDanger ? "Requests failing" : "Some requests failing",
        OverviewHealth.ClientErrors => "Some requests rejected",
        _ => "Serving requests",
    };

    public string StatusTone => Health switch
    {
        OverviewHealth.Unavailable or OverviewHealth.NoTraffic => DashboardTones.Muted,
        OverviewHealth.ServerErrors => DashboardTones.Danger,
        OverviewHealth.ClientErrors => DashboardTones.Warn,
        _ => DashboardTones.Ok,
    };

    public string StatusDetail => Health switch
    {
        OverviewHealth.Unavailable => "Traffic metrics could not be loaded",
        OverviewHealth.NoTraffic => $"No requests in the {RangeLabel}",
        _ => $"{DashboardFormat.Compact(Requests)} requests in the {RangeLabel}, {AnalyticsRoutes.ErrorRate(ErrorRate)} rejected or failed",
    } + (Partial ? " · some numbers are missing" : string.Empty);

    public string RequestsDisplay => Loaded ? DashboardFormat.Compact(Requests) : "—";

    public string RequestsTitle => Loaded ? DashboardFormat.Count(Requests) : "Unavailable";

    public string RequestsDetail => this switch
    {
        { Loaded: false } => "Could not load",
        { HasTraffic: false } => $"None in the {RangeLabel}",
        _ => $"Up to {DashboardFormat.Compact(Charts?.PeakRequests ?? 0)} in one {IntervalUnit}",
    };

    public string ErrorRateDisplay => HasTraffic ? AnalyticsRoutes.ErrorRate(ErrorRate) : "—";

    public string ErrorDetail => this switch
    {
        { Loaded: false } => "Could not load",
        { HasTraffic: false } => "No requests to measure",
        _ => $"{DashboardFormat.Compact(Status4xx)} rejected (4xx) · {DashboardFormat.Compact(Status5xx)} failed (5xx)"
            + (ClientClosed > 0 ? $" · {DashboardFormat.Compact(ClientClosed)} canceled by the caller" : string.Empty),
    };

    public string ErrorTone => AnalyticsRoutes.ErrorTone(Errors, Status5xx);

    public string SuccessDisplay => HasTraffic ? AnalyticsCharts.ServedPercent(Requests, Status5xx) : "—";

    public string SuccessDetail => this switch
    {
        { Loaded: false } => "Could not load",
        { HasTraffic: false } => "No requests to measure",
        _ => $"{DashboardFormat.Count(Status5xx)} of {DashboardFormat.Count(Requests)} requests failed on our side",
    };

    public string SuccessTone => Status5xx > 0 ? DashboardTones.Danger : DashboardTones.Muted;

    public string LatencyDisplay => Latency is { } latency ? AnalyticsRoutes.Milliseconds(latency.P95) : "—";

    public string LatencyDetail => Latency is { } latency
        ? $"95% are faster · half within {AnalyticsRoutes.Milliseconds(latency.P50)}"
        : Loaded ? AnalyticsCharts.LatencyGap(Totals?.LatencyMs.Samples) : "Could not load";

    public string LatencyBreakdown => Latency is { } latency
        ? $"Half within {AnalyticsRoutes.Milliseconds(latency.P50)} · 95% within {AnalyticsRoutes.Milliseconds(latency.P95)}"
        : AnalyticsCharts.LatencyGap(Totals?.LatencyMs.Samples);

    public string StoredDisplay => Storage is { } storage ? DashboardFormat.Bytes(storage.TotalBytes) : "—";

    public string StoredDetail => Storage is { } storage
        ? $"Documents {DashboardFormat.Bytes(storage.HotDbBytes + storage.ColdDbBytes)} · Files {DashboardFormat.Bytes(storage.BlobBytes)}"
        : "Storage unavailable";

    public string BandwidthSummary => $"Received {DashboardFormat.Bytes(BytesIn)} · Sent {DashboardFormat.Bytes(BytesOut)}";

    public string ErrorsChartSummary => Errors == 0 ? "None" : $"{DashboardFormat.Count(Errors)} of {DashboardFormat.Count(Requests)} requests";

    public OverviewCharts? Charts => charts ??= BuildCharts();

    private OverviewCharts? BuildCharts() => Analytics is { } analytics
        ? analytics.Series.Count > 0 && AnalyticsCharts.HasAnyData(analytics.Series)
            ? new OverviewCharts(analytics.Series, Range, LoadedAt)
            : OverviewCharts.ZeroBaseline(Range, LoadedAt)
        : null;

    public IReadOnlyList<EndpointRow> AllEndpoints => endpoints ??= EndpointRows.From(Analytics);

    public IReadOnlyList<EndpointRow> TopEndpoints => [.. AllEndpoints.Take(OverviewRoutes.EndpointLimit)];

    public IReadOnlyList<EndpointRow> MoreEndpoints => [.. AllEndpoints.Skip(OverviewRoutes.EndpointLimit)];

    public int EndpointCount => AllEndpoints.Count;

    public IReadOnlyList<OverviewRegion> Regions
    {
        get
        {
            if (Coverage is not { } coverage)
            {
                return [];
            }

            var reporting = coverage.Nodes
                .Where(static node => node.Region is { Length: > 0 })
                .GroupBy(static node => node.Region, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(static group => group.Key, static group => group.Select(static node => node.Node).ToHashSet(StringComparer.Ordinal), StringComparer.OrdinalIgnoreCase);
            var missing = coverage.Missing
                .Where(static node => node.Region is { Length: > 0 })
                .GroupBy(static node => node.Region, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(static group => group.Key, static group => group.ToList(), StringComparer.OrdinalIgnoreCase);
            return
            [
                .. reporting.Keys.Concat(missing.Keys)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Order(StringComparer.OrdinalIgnoreCase)
                    .Select(code =>
                    {
                        var gaps = missing.TryGetValue(code, out var list) ? list : [];
                        var nodes = (reporting.TryGetValue(code, out var set) ? set : [])
                            .Union(gaps.Select(static gap => gap.Node), StringComparer.Ordinal)
                            .Count();
                        var first = gaps.MinBy(static gap => gap.Since);
                        return new OverviewRegion(RegionCatalog.Resolve(code), nodes, gaps.Count, first?.Since, first?.Reason);
                    }),
            ];
        }
    }

    public string? CoverageWarning => Partial
        ? $"The newest numbers from {string.Join(", ", Regions.Where(static region => !region.Reporting).Select(static region => region.PartiallyReporting ? $"{region.Meta.Code.ToUpperInvariant()} ({region.Missing} of {region.Nodes} servers)" : region.Meta.Code.ToUpperInvariant()))} have not arrived yet. The totals can still rise."
        : null;

    public string ErrorsUrl => AnalyticsRoutes.PageUrl(ProjectId, Range, null, AnalyticsRoutes.ByErrors);

    public string MetricsUrl => AnalyticsRoutes.PageUrl(ProjectId, Range, null, AnalyticsRoutes.ByRequests);

    public string RangeUrl(string range) => OverviewRoutes.RangeUrl(ProjectId, range);

    public string TrafficUrl(string range) => OverviewRoutes.TrafficUrl(ProjectId, range);

    public IReadOnlyList<string> WiderRanges => [.. OverviewRoutes.Ranges.SkipWhile(item => item != Range).Skip(1)];

    public static double Share(long part, long total) =>
        total > 0 ? Math.Clamp((double)part / total * 100d, 0d, 100d) : 0d;
}
