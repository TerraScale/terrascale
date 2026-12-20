using TerraScale.Dashboard.Pages.Analytics.Models;

namespace TerraScale.Dashboard.Pages.Overview.Models;

public sealed class OverviewCharts
{
    private readonly AnalyticsCharts _charts;

    public OverviewCharts(IReadOnlyList<AnalyticsBucket> buckets, string range, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(buckets);
        _charts = new AnalyticsCharts(buckets, range, now);
    }

    public static OverviewCharts ZeroBaseline(string range, DateTimeOffset now) =>
        new(AnalyticsCharts.SynthesizeZeroBuckets(range, now), range, now);

    public IReadOnlyList<string> Labels => _charts.Labels;

    public IReadOnlyList<string> Times => _charts.Times;

    public IReadOnlyList<ChartSeries> Requests => _charts.Requests;

    public IReadOnlyList<ChartSeries> Latency => _charts.Latency;

    public IReadOnlyList<ChartSeries> Bandwidth => _charts.Bandwidth;

    public IReadOnlyList<ChartSeries> Errors => _charts.Errors;

    public long PeakRequests => _charts.PeakRequests;

    public string? PeakTime => _charts.PeakTime;

    public bool IsZeroBaseline => _charts.IsZeroBaseline;
}
