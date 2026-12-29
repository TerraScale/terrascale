using TerraScale.Dashboard.Pages.Apps.Models;
using TerraScale.Dashboard.Pages.Apps.Views.Issues;
using TerraScale.Dashboard.Pages.Audit.ViewModels;
using TerraScale.Dashboard.Pages.Overview.Models;
using TerraScale.Dashboard.Pages.Projects.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Overview.ViewModels;

public static class OverviewViewModel
{
    public static async ValueTask<OverviewModel> LoadAsync(
        TerraScaleClient sdk,
        ProjectInfo project,
        string range,
        bool hostingEnabled,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(clock);
        var projectId = project.Id;
        var manage = project.Role is ProjectRoles.Owner or ProjectRoles.Admin;
        var trafficTask = LoadTrafficAsync(sdk, projectId, range, clock, cancellationToken).AsTask();
        var databasesTask = sdk.Projects.GetDatabaseCapacityAsync(projectId, cancellationToken);
        var usageTask = sdk.Billing.GetProjectUsageAsync(projectId, cancellationToken);
        var membersTask = sdk.Projects.ListMembersAsync(projectId, cancellationToken);
        var appsMetricsTask = hostingEnabled ? sdk.Apps.GetProjectMetricsAsync(projectId, range, cancellationToken) : null;
        var webhooksTask = manage ? sdk.Webhooks(projectId).ListAsync(cancellationToken) : null;
        var activityTask = manage
            ? sdk.Projects.ListAuditLogsAsync(projectId, new PageOptions(OverviewRoutes.ActivityLimit, null), cancellationToken: cancellationToken)
            : null;
        await Task.WhenAll(
            new Task?[] { trafficTask, databasesTask, usageTask, membersTask, appsMetricsTask, webhooksTask, activityTask }
                .OfType<Task>());

        var databases = DatabasesOf(await databasesTask, project.IsPlatform);
        var usage = await usageTask;
        var usageValue = usage switch
        {
            ProjectUsage value => value,
            ApiFailure => null,
        };
        var buckets = UsageCountOf(usage, static item => item.BucketsCount, "Object storage buckets");
        var team = await membersTask;
        var members = MembersOf(team);
        var (appsCount, appsSummary) = appsMetricsTask is null
            ? (OverviewCount.HostingOff, (OverviewAppsSummary?)null)
            : await BuildAppsAsync(sdk, projectId, range, await appsMetricsTask, usageValue, cancellationToken);
        var keys = !manage ? OverviewCount.Restricted : UsageCountOf(usage, static item => item.ApiKeysCount, "Project API keys");
        var webhooks = webhooksTask is null ? OverviewCount.Restricted : WebhooksOf(await webhooksTask);
        var (activity, activityError) = activityTask is null ? ([], null) : ActivityOf(await activityTask);
        IReadOnlyList<ProjectMemberInfo> people = team switch
        {
            ProjectMembersResponse response => response.Members,
            ApiFailure => [],
        };
        var names = await AuditNames.LoadAsync(sdk, projectId, activity, people, cancellationToken);

        List<OverviewResource> resources =
        [
            new("overview-databases", "Databases", "Database", databases, DashboardTabs.PageUrl("databases", projectId)),
            new("overview-buckets", "File buckets", "FolderOpen", buckets, DashboardTabs.PageUrl("files", projectId)),
            new("overview-keys", "API keys", "KeyRound", keys, DashboardTabs.PageUrl("keys", projectId)),
            new("overview-members", "Members", "Users", members, DashboardTabs.PageUrl("team", projectId)),
            new("overview-webhooks", "Webhooks", "RadioTower", webhooks, DashboardTabs.PageUrl("webhooks", projectId)),
        ];
        if (hostingEnabled)
        {
            resources.Add(new("overview-apps", "Apps", "Rocket", appsCount, DashboardTabs.PageUrl("apps", projectId)));
        }

        var traffic = await trafficTask;
        var neverRequested = manage && await NeverRequestedAsync(sdk, project, traffic, clock, cancellationToken);
        return new OverviewModel(project, traffic, resources, activity, names, activityError, manage, neverRequested, appsSummary);
    }

    private static async ValueTask<(OverviewCount Count, OverviewAppsSummary? Summary)> BuildAppsAsync(
        TerraScaleClient sdk,
        string projectId,
        string range,
        ProjectAppsMetricsOutcome outcome,
        ProjectUsage? usage,
        CancellationToken cancellationToken)
    {
        var appsUrl = AppsFleetRoutes.ListUrl(projectId, AppsListPanel.Apps, range);
        var issuesUrl = AppIssuesRoutes.ProjectIssuesUrl(projectId, status: "open", range: range);
        var planLimit = AppsFleetAnalysis.PlanAppLimitOf(usage);
        var planName = AppsFleetAnalysis.PlanNameOf(usage);

        return outcome switch
        {
            ProjectAppsMetricsResponse metrics => BuildAppsSuccess(projectId, metrics, appsUrl, issuesUrl, planLimit, planName),
            ApiFailure failure => await HandleAppsFailureAsync(sdk, projectId, range, failure, appsUrl, issuesUrl, planLimit, planName, cancellationToken),
        };
    }

    private static (OverviewCount Count, OverviewAppsSummary? Summary) BuildAppsSuccess(
        string projectId,
        ProjectAppsMetricsResponse metrics,
        string appsUrl,
        string issuesUrl,
        int planLimit,
        string? planName)
    {
        var hasData = metrics.Coverage.Complete || metrics.Coverage.Nodes.Count > 0;
        var risingCount = 0;
        var degradedCount = 0;
        ProjectAppMetricsRow? busiest = null;
        ProjectAppMetricsRow? failing = null;
        RisingErrorInfo failingRising = RisingErrorInfo.None;
        RisingErrorInfo busiestRising = RisingErrorInfo.None;

        if (hasData)
        {
            foreach (var row in metrics.Apps)
            {
                var rising = AppsFleetAnalysis.AnalyzeRisingErrors(row.Series);
                if (rising.IsRising)
                {
                    risingCount++;
                }

                if (string.Equals(row.State, "degraded", StringComparison.Ordinal))
                {
                    degradedCount++;
                }

                if (row.Requests > 0 && (busiest is null || row.Requests > busiest.Requests))
                {
                    busiest = row;
                    busiestRising = rising;
                }

                if (row.Errors > 0 && (failing is null
                    || row.Errors > failing.Errors
                    || (row.Errors == failing.Errors && row.ErrorRate > failing.ErrorRate)))
                {
                    failing = row;
                    failingRising = rising;
                }
            }
        }

        var alertTarget = failing?.App ?? busiest?.App ?? (metrics.Apps.Count > 0 ? metrics.Apps[0].App : null);
        var alertsUrl = alertTarget is { Length: > 0 }
            ? AppsRoutes.AppUrl(projectId, alertTarget, AppSection.Traffic) + "#app-alerts-section"
            : appsUrl;
        var firstLiveUrl = metrics.Apps.FirstOrDefault(static a => !a.NeedsRedeploy && AppFormat.SafeHttpUrl(a.Url) is not null)?.Url
            ?? metrics.Apps.FirstOrDefault(static a => AppFormat.SafeHttpUrl(a.Url) is not null)?.Url;

        var busiestSpotlight = busiest is null
            ? null
            : new OverviewAppSpotlight(
                busiest.App,
                busiest.Url,
                busiest.Requests,
                busiest.Errors,
                busiest.ErrorRate,
                busiest.P95Ms,
                busiest.LatencySamples,
                busiestRising.IsRising,
                busiestRising.Summary,
                AppsRoutes.AppUrl(projectId, busiest.App, AppSection.Traffic));

        var failingSpotlight = failing is null
            ? null
            : new OverviewAppSpotlight(
                failing.App,
                failing.Url,
                failing.Requests,
                failing.Errors,
                failing.ErrorRate,
                failing.P95Ms,
                failing.LatencySamples,
                failingRising.IsRising,
                failingRising.Summary,
                AppsRoutes.AppUrl(projectId, failing.App, AppSection.Issues));

        var detail = hasData
            ? $"{DashboardFormat.Count(metrics.Totals.ActiveApps)} active · {DashboardFormat.Count(metrics.Totals.Requests)} req"
            : "Partial data — no servers answered";
        var summary = new OverviewAppsSummary(
            metrics.Range,
            MetricsAvailable: true,
            Error: null,
            metrics.Totals,
            metrics.Coverage,
            planLimit,
            planName,
            busiestSpotlight,
            failingSpotlight,
            degradedCount,
            risingCount,
            NewIssuesCount: null,
            FiringAlertsCount: null,
            appsUrl,
            issuesUrl,
            alertsUrl,
            firstLiveUrl);
        return (new OverviewCount(metrics.Totals.Apps, detail), summary);
    }

    private static async ValueTask<(OverviewCount Count, OverviewAppsSummary? Summary)> HandleAppsFailureAsync(
        TerraScaleClient sdk,
        string projectId,
        string range,
        ApiFailure failure,
        string appsUrl,
        string issuesUrl,
        int planLimit,
        string? planName,
        CancellationToken cancellationToken)
    {
        if (failure.Code is "hosting_disabled" or "feature_disabled")
        {
            return (OverviewCount.HostingOff, null);
        }

        if (failure is NotFound)
        {
            var fallback = await sdk.Apps.ListAsync(projectId, cancellationToken);
            if (fallback is HostedReleaseAppList list)
            {
                var fallbackSummary = new OverviewAppsSummary(
                    range,
                    MetricsAvailable: false,
                    Error: null,
                    Totals: new ProjectAppsMetricsTotals(
                        list.Items.Count,
                        0,
                        list.Items.Count(static a => a.NeedsRedeploy),
                        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0),
                    Coverage: null,
                    planLimit,
                    planName,
                    BusiestApp: null,
                    MostFailingApp: null,
                    DegradedCount: 0,
                    RisingCount: 0,
                    NewIssuesCount: null,
                    FiringAlertsCount: null,
                    appsUrl,
                    issuesUrl,
                    appsUrl,
                    list.Items.FirstOrDefault(static a => AppFormat.SafeHttpUrl(a.Url) is not null)?.Url);
                return (new OverviewCount(list.Items.Count, "Hosted apps"), fallbackSummary);
            }
        }

        var error = DashboardErrorMapper.Map(failure) with { Title = "Apps unavailable" };
        var errorSummary = new OverviewAppsSummary(
            range,
            MetricsAvailable: false,
            error,
            Totals: null,
            Coverage: null,
            planLimit,
            planName,
            BusiestApp: null,
            MostFailingApp: null,
            DegradedCount: 0,
            RisingCount: 0,
            NewIssuesCount: null,
            FiringAlertsCount: null,
            appsUrl,
            issuesUrl,
            appsUrl,
            FirstLiveAppUrl: null);
        return (Failed(failure), errorSummary);
    }

    private static async ValueTask<bool> NeverRequestedAsync(
        TerraScaleClient sdk,
        ProjectInfo project,
        OverviewTraffic traffic,
        TimeProvider clock,
        CancellationToken cancellationToken) =>
        !project.IsPlatform
        && traffic.OnlySetupTraffic
        && traffic.LoadedAt - project.CreatedAt < OverviewModel.TrafficMemory
        && (traffic.Range == OverviewRoutes.LongestRange
            || (await LoadTrafficAsync(sdk, project.Id, OverviewRoutes.LongestRange, clock, cancellationToken)).OnlySetupTraffic);

    public static async ValueTask<OverviewTraffic> LoadTrafficAsync(
        TerraScaleClient sdk,
        string projectId,
        string range,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(clock);
        var outcome = await sdk.Analytics.GetAnalyticsAsync(projectId, new AnalyticsRange(range), null, cancellationToken);
        var now = clock.GetUtcNow();
        return outcome switch
        {
            ProjectAnalytics analytics => new OverviewTraffic(projectId, range, analytics, null, now),
            ApiFailure failure => new OverviewTraffic(projectId, range, null, DashboardErrorMapper.Map(failure) with { Title = "Traffic unavailable" }, now),
        };
    }

    private static OverviewCount DatabasesOf(DatabaseCapacityOutcome outcome, bool platform) => outcome switch
    {
        DatabaseCapacity { Used: { } total } capacity => new(
            (int)Math.Min(total, int.MaxValue),
            ProjectMetrics.DatabaseBreakdown(capacity, platform) ?? "Document databases"),
        DatabaseCapacity => OverviewCount.Unavailable,
        ApiFailure failure => Failed(failure),
    };

    private static OverviewCount UsageCountOf(GetProjectUsageOutcome outcome, Func<ProjectUsage, int> count, string detail) => outcome switch
    {
        ProjectUsage usage => new(count(usage), detail),
        ApiFailure failure => Failed(failure),
    };

    private static OverviewCount MembersOf(ListMembersOutcome outcome) => outcome switch
    {
        ProjectMembersResponse team => new(team.Members.Count, team.Invites.Count switch
        {
            0 => "No pending invites",
            1 => "1 pending invite",
            var pending => $"{DashboardFormat.Count(pending)} pending invites",
        }),
        ApiFailure failure => Failed(failure),
    };

    private static OverviewCount WebhooksOf(ListWebhooksOutcome outcome) => outcome switch
    {
        IReadOnlyList<WebhookInfo> items => new(items.Count, "Signed event endpoints"),
        ApiFailure failure => Failed(failure),
    };

    private static (IReadOnlyList<AuditLogEntry> Activity, DashboardError? Error) ActivityOf(ListPageOutcome<AuditLogEntry> outcome) => outcome switch
    {
        ItemPage<AuditLogEntry> page => (page.Items, null),
        ApiFailure failure => ([], DashboardErrorMapper.Map(failure) with { Title = "Activity unavailable" }),
    };

    private static OverviewCount Failed(ApiFailure failure) =>
        DashboardErrorMapper.Map(failure).NeedsAdminRole ? OverviewCount.Restricted : OverviewCount.Unavailable;
}
