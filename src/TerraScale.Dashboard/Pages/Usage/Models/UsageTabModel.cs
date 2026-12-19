using TerraScale.Dashboard.Pages.Billing.Models;

namespace TerraScale.Dashboard.Pages.Usage.Models;

public sealed record UsageDailyPoint(
    DateTimeOffset DayStart,
    string Label,
    string IsoDate,
    long Requests,
    long Errors,
    long BytesIn,
    long BytesOut);

public sealed record UsageTabModel(
    string? ProjectId,
    BillingTabModel Billing,
    IReadOnlyList<UsageDailyPoint> DailyPoints,
    DateTimeOffset LoadedAt)
{
    public IReadOnlyList<UsageDailyPoint> ProjectDailyPoints { get; init; } = [];

    public bool HasAccountAnalytics { get; init; }

    public bool HasProjectAnalytics { get; init; }

    public int AccountTrendProjectCount { get; init; }

    public int AccountTotalProjectCount { get; init; }

    public string InitialScope { get; init; } = "account";

    public string PageUrl => UsageRoutes.PageUrl(ProjectId);

    public string BillingUrl => UsageRoutes.BillingUrl(ProjectId);

    public string BudgetUrl => UsageRoutes.BudgetUrl(ProjectId);

    public string StorageBudgetUrl => UsageRoutes.StorageBudgetUrl(ProjectId);

    public bool HasProject => Billing.Project is not null;

    public long AccountTrendTotal => SumRequests(DailyPoints);

    public long AccountTrendPeak => PeakRequests(DailyPoints);

    public long AccountTrendDailyAvg => DailyAverage(DailyPoints, AccountTrendTotal);

    public bool AccountHasTrendTraffic => AccountTrendTotal > 0;

    public long ProjectTrendTotal => SumRequests(ProjectDailyPoints);

    public long ProjectTrendPeak => PeakRequests(ProjectDailyPoints);

    public long ProjectTrendDailyAvg => DailyAverage(ProjectDailyPoints, ProjectTrendTotal);

    public bool ProjectHasTrendTraffic => ProjectTrendTotal > 0;

    public long TrendTotalRequests => AccountTrendTotal;

    public long TrendPeakRequests => AccountTrendPeak;

    public bool HasTrendTraffic => AccountHasTrendTraffic;

    private static long SumRequests(IReadOnlyList<UsageDailyPoint> points)
    {
        long sum = 0;
        for (var i = 0; i < points.Count; i++)
        {
            sum += points[i].Requests;
        }

        return sum;
    }

    private static long PeakRequests(IReadOnlyList<UsageDailyPoint> points)
    {
        long peak = 0;
        for (var i = 0; i < points.Count; i++)
        {
            if (points[i].Requests > peak)
            {
                peak = points[i].Requests;
            }
        }

        return peak;
    }

    private static long DailyAverage(IReadOnlyList<UsageDailyPoint> points, long total)
    {
        if (total <= 0 || points.Count == 0)
        {
            return 0L;
        }

        var firstActive = -1;
        for (var i = 0; i < points.Count; i++)
        {
            if (points[i].Requests > 0)
            {
                firstActive = i;
                break;
            }
        }

        if (firstActive < 0)
        {
            return 0L;
        }

        var spanDays = Math.Max(1, points.Count - firstActive);
        return (long)Math.Round((double)total / spanDays);
    }
}
