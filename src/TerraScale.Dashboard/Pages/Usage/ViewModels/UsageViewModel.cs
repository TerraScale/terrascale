using System.Globalization;
using TerraScale.Dashboard.Pages.Billing.ViewModels;
using TerraScale.Dashboard.Pages.Usage.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Usage.ViewModels;

public sealed class UsageViewModel(BillingViewModel billingViewModel, TimeProvider timeProvider)
{
    private const int TrendDays = 30;
    private const int MaxOwnedAnalyticsProjects = 8;

    public async ValueTask<UsageTabModel> LoadAsync(
        DashboardTabScope scope,
        DashboardLiveEvent? trigger,
        CancellationToken cancellationToken,
        string? initialScope = null)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var billingTask = billingViewModel.LoadAsync(scope, trigger, cancellationToken).AsTask();
        var selectedProjectId = scope.ProjectId is { Length: > 0 } pid ? pid : null;
        var analyticsTasks = new Dictionary<string, Task<GetAnalyticsOutcome>>(StringComparer.Ordinal);
        if (selectedProjectId is not null)
        {
            analyticsTasks[selectedProjectId] = scope.Client.Analytics.GetAnalyticsAsync(
                selectedProjectId,
                AnalyticsRange.LastMonth,
                null,
                cancellationToken);
        }

        var namesTask = scope.InitialShell is null ? PagedListing.ProjectsAsync(scope.Client, cancellationToken) : null;
        var billing = await billingTask;
        var ownedProjectIds = new List<string>(MaxOwnedAnalyticsProjects + 1);
        if (billing.Account is { Items.Count: > 0 } account)
        {
            foreach (var item in account.Items
                .OrderByDescending(static p => p.MonthlyRequests)
                .ThenByDescending(static p => p.StorageBytes)
                .ThenBy(static p => p.ProjectId, StringComparer.Ordinal)
                .Take(MaxOwnedAnalyticsProjects))
            {
                if (item.ProjectId is { Length: > 0 } id && !ownedProjectIds.Contains(id, StringComparer.Ordinal))
                {
                    ownedProjectIds.Add(id);
                    if (!analyticsTasks.ContainsKey(id))
                    {
                        analyticsTasks[id] = scope.Client.Analytics.GetAnalyticsAsync(
                            id,
                            AnalyticsRange.LastMonth,
                            null,
                            cancellationToken);
                    }
                }
            }

            if (selectedProjectId is not null
                && !ownedProjectIds.Contains(selectedProjectId, StringComparer.Ordinal)
                && account.Items.Any(item => string.Equals(item.ProjectId, selectedProjectId, StringComparison.Ordinal)))
            {
                ownedProjectIds.Add(selectedProjectId);
            }
        }

        if (analyticsTasks.Count > 0)
        {
            await Task.WhenAll(analyticsTasks.Values);
        }

        var ownedAnalytics = new List<ProjectAnalytics>(ownedProjectIds.Count);
        for (var i = 0; i < ownedProjectIds.Count; i++)
        {
            if (analyticsTasks.TryGetValue(ownedProjectIds[i], out var task)
                && AnalyticsOrNull(await task) is { } found)
            {
                ownedAnalytics.Add(found);
            }
        }

        var selectedAnalytics = new List<ProjectAnalytics>(1);
        if (selectedProjectId is not null
            && analyticsTasks.TryGetValue(selectedProjectId, out var selectedTask)
            && AnalyticsOrNull(await selectedTask) is { } selectedFound)
        {
            selectedAnalytics.Add(selectedFound);
        }

        var now = timeProvider.GetUtcNow();
        var accountDailyPoints = BuildDailyPoints(ownedAnalytics, now);
        var projectDailyPoints = BuildDailyPoints(selectedAnalytics, now);
        var resolvedScope = string.Equals(initialScope, "project", StringComparison.OrdinalIgnoreCase)
            && billing.Project is not null
                ? "project"
                : "account";
        return new UsageTabModel(scope.ProjectId, billing, accountDailyPoints, now)
        {
            ProjectDailyPoints = projectDailyPoints,
            HasProjectAnalytics = selectedAnalytics.Count > 0,
            AccountTrendProjectCount = ownedProjectIds.Count,
            AccountTotalProjectCount = billing.Account?.Items.Count ?? 0,
            InitialScope = resolvedScope,
            ProjectNames = NamesOf(scope.InitialShell?.Projects ?? (namesTask is null ? [] : ListedOrNone(await namesTask))),
        };
    }

    private static Dictionary<string, string> NamesOf(IReadOnlyList<ProjectInfo> projects)
    {
        var names = new Dictionary<string, string>(projects.Count, StringComparer.Ordinal);
        foreach (var project in projects)
        {
            names[project.Id] = project.Name;
        }

        return names;
    }

    private static IReadOnlyList<ProjectInfo> ListedOrNone(PagedListingOutcome<ProjectInfo> outcome) => outcome switch
    {
        IReadOnlyList<ProjectInfo> projects => projects,
        ApiFailure => [],
    };

    private static ProjectAnalytics? AnalyticsOrNull(GetAnalyticsOutcome outcome) => outcome switch
    {
        ProjectAnalytics found => found,
        ApiFailure => null,
    };

    private static List<UsageDailyPoint> BuildDailyPoints(List<ProjectAnalytics> analyticsList, DateTimeOffset now)
    {
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var startDay = today.AddDays(-(TrendDays - 1));
        var byDay = new Dictionary<DateOnly, (long Requests, long Errors, long BytesIn, long BytesOut)>(TrendDays);
        for (var a = 0; a < analyticsList.Count; a++)
        {
            if (analyticsList[a].Series is not { Count: > 0 } series)
            {
                continue;
            }

            for (var i = 0; i < series.Count; i++)
            {
                var bucket = series[i];
                var day = DateOnly.FromDateTime(bucket.BucketStart.UtcDateTime);
                if (day < startDay || day > today)
                {
                    continue;
                }

                byDay.TryGetValue(day, out var current);
                byDay[day] = (
                    current.Requests + Math.Max(0L, bucket.Requests),
                    current.Errors + Math.Max(0L, bucket.Errors),
                    current.BytesIn + Math.Max(0L, bucket.BytesIn),
                    current.BytesOut + Math.Max(0L, bucket.BytesOut));
            }
        }

        var points = new List<UsageDailyPoint>(TrendDays);
        for (var i = 0; i < TrendDays; i++)
        {
            var day = startDay.AddDays(i);
            var dayStart = new DateTimeOffset(day.Year, day.Month, day.Day, 0, 0, 0, TimeSpan.Zero);
            byDay.TryGetValue(day, out var totals);
            points.Add(new UsageDailyPoint(
                dayStart,
                dayStart.ToString("MMM d", CultureInfo.InvariantCulture),
                dayStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                totals.Requests,
                totals.Errors,
                totals.BytesIn,
                totals.BytesOut));
        }

        return points;
    }
}
