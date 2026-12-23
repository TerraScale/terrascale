using System.Globalization;
using System.Text;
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

    public bool HasProjectAnalytics { get; init; }

    public int AccountTrendProjectCount { get; init; }

    public int AccountTotalProjectCount { get; init; }

    public string InitialScope { get; init; } = "account";

    public IReadOnlyDictionary<string, string> ProjectNames { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    public string NameOf(string projectId) => ProjectNames.GetValueOrDefault(projectId) is { Length: > 0 } name ? name : projectId;

    public string ExportFileName => $"terrascale-usage-{Billing.Account?.Period ?? "month"}.csv";

    public string ExportUrl(IReadOnlyList<ProjectUsage> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var csv = new StringBuilder("project_name,project_id,month_utc,operations,storage_bytes,databases,buckets,objects\r\n");
        foreach (var item in items)
        {
            csv.Append(CsvText(NameOf(item.ProjectId))).Append(',')
                .Append(CsvText(item.ProjectId)).Append(',')
                .Append(CsvText(item.Period)).Append(',')
                .Append(CultureInfo.InvariantCulture, $"{item.MonthlyRequests},{item.StorageBytes},{item.DatabasesCount},{item.BucketsCount},{item.ObjectsCount}")
                .Append("\r\n");
        }

        return "data:text/csv;charset=utf-8," + Uri.EscapeDataString(csv.ToString());
    }

    private static string CsvText(string? value)
    {
        var text = value ?? string.Empty;
        var safe = text.Length > 0 && text[0] is ('=' or '+' or '-' or '@' or '\t' or '\r') ? "'" + text : text;
        return "\"" + safe.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
    }

    public string PageUrl => UsageRoutes.PageUrl(ProjectId);

    public string BillingUrl => UsageRoutes.BillingUrl(ProjectId);

    public string BudgetUrl => UsageRoutes.BudgetUrl(ProjectId);

    public string StorageBudgetUrl => UsageRoutes.StorageBudgetUrl(ProjectId);

    public long AccountTrendTotal => SumRequests(DailyPoints);

    public long AccountTrendDailyAvg => DailyAverage(DailyPoints, AccountTrendTotal);

    public bool AccountHasTrendTraffic => AccountTrendTotal > 0;

    public long ProjectTrendTotal => SumRequests(ProjectDailyPoints);

    public long ProjectTrendDailyAvg => DailyAverage(ProjectDailyPoints, ProjectTrendTotal);

    public bool ProjectHasTrendTraffic => ProjectTrendTotal > 0;

    private static long SumRequests(IReadOnlyList<UsageDailyPoint> points)
    {
        long sum = 0;
        for (var i = 0; i < points.Count; i++)
        {
            sum += points[i].Requests;
        }

        return sum;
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
