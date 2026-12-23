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
        var appsTask = hostingEnabled ? sdk.Apps.ListAsync(projectId, cancellationToken) : null;
        var webhooksTask = manage ? sdk.Webhooks(projectId).ListAsync(cancellationToken) : null;
        var activityTask = manage
            ? sdk.Projects.ListAuditLogsAsync(projectId, new PageOptions(OverviewRoutes.ActivityLimit, null), cancellationToken: cancellationToken)
            : null;
        await Task.WhenAll(
            new Task?[] { trafficTask, databasesTask, usageTask, membersTask, appsTask, webhooksTask, activityTask }
                .OfType<Task>());

        var databases = DatabasesOf(await databasesTask, project.IsPlatform);
        var usage = await usageTask;
        var buckets = UsageCountOf(usage, static item => item.BucketsCount, "Object storage buckets");
        var team = await membersTask;
        var members = MembersOf(team);
        var apps = appsTask is null ? OverviewCount.HostingOff : AppsOf(await appsTask);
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
            resources.Add(new("overview-apps", "Apps", "Rocket", apps, DashboardTabs.PageUrl("apps", projectId)));
        }

        var traffic = await trafficTask;
        var neverRequested = manage && await NeverRequestedAsync(sdk, project, traffic, clock, cancellationToken);
        return new OverviewModel(project, traffic, resources, activity, names, activityError, manage, neverRequested);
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

    private static OverviewCount AppsOf(ListAppsOutcome outcome) => outcome switch
    {
        HostedAppList list => new(list.Items.Count, "Hosted apps"),
        ApiFailure failure when failure.Code is "hosting_disabled" or "feature_disabled" => OverviewCount.HostingOff,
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
