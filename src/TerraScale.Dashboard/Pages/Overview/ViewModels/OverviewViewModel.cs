using TerraScale.Dashboard.Pages.Overview.Models;
using TerraScale.Dashboard.Pages.Projects.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Overview.ViewModels;

public static class OverviewViewModel
{
    public static ValueTask<OverviewModel> LoadAsync(TerraScaleClient sdk, ProjectInfo project, CancellationToken cancellationToken) =>
        LoadAsync(sdk, project, hostingEnabled: true, cancellationToken);

    public static async ValueTask<OverviewModel> LoadAsync(
        TerraScaleClient sdk,
        ProjectInfo project,
        bool hostingEnabled,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(project);
        var projectId = project.Id;
        var manage = project.Role is ProjectRoles.Owner or ProjectRoles.Admin;
        var trafficTask = sdk.Analytics.GetMetricsSummaryAsync(projectId, new AnalyticsRange(OverviewRoutes.TrafficRange), cancellationToken);
        var databasesTask = sdk.Projects.GetDatabaseCapacityAsync(projectId, cancellationToken);
        var bucketsTask = PagedListing.BucketsAsync(sdk.Files(projectId), cancellationToken);
        var membersTask = sdk.Projects.ListMembersAsync(projectId, cancellationToken);
        var appsTask = hostingEnabled ? sdk.Apps.ListAsync(projectId, cancellationToken) : null;
        var keysTask = manage ? PagedListing.ApiKeysAsync(sdk, projectId, cancellationToken) : null;
        var webhooksTask = manage ? sdk.Webhooks(projectId).ListAsync(cancellationToken) : null;
        var activityTask = manage
            ? sdk.Projects.ListAuditLogsAsync(projectId, new PageOptions(OverviewRoutes.ActivityLimit, null), cancellationToken: cancellationToken)
            : null;
        await Task.WhenAll(
            new Task?[] { trafficTask, databasesTask, bucketsTask, membersTask, appsTask, keysTask, webhooksTask, activityTask }
                .OfType<Task>());

        var (traffic, trafficError) = TrafficOf(await trafficTask);
        var databases = DatabasesOf(await databasesTask, project.IsPlatform);
        var buckets = CountOf(await bucketsTask, "Object storage buckets");
        var (members, invites) = MembersOf(await membersTask);
        var apps = appsTask is null ? OverviewCount.Unavailable : AppsOf(await appsTask);
        var (keys, keyUsed) = keysTask is null ? (OverviewCount.Restricted, (bool?)null) : KeysOf(await keysTask);
        var webhooks = webhooksTask is null ? OverviewCount.Restricted : WebhooksOf(await webhooksTask);
        var (activity, activityError) = activityTask is null ? ([], null) : ActivityOf(await activityTask);

        IReadOnlyList<OverviewResource> resources =
        [
            new("overview-databases", "Databases", "Database", databases, DashboardTabs.PageUrl("databases", projectId)),
            new("overview-buckets", "File buckets", "FolderOpen", buckets, DashboardTabs.PageUrl("files", projectId)),
            new("overview-keys", "API keys", "KeyRound", keys, DashboardTabs.PageUrl("keys", projectId)),
            new("overview-members", "Members", "Users", members, DashboardTabs.PageUrl("team", projectId)),
            new("overview-webhooks", "Webhooks", "RadioTower", webhooks, DashboardTabs.PageUrl("webhooks", projectId)),
            new("overview-apps", "Apps", "Rocket", apps, DashboardTabs.PageUrl("apps", projectId)),
        ];

        return new OverviewModel(
            project,
            traffic,
            trafficError,
            resources,
            project.IsPlatform ? [] : StepsFor(project, manage, databases, keys, keyUsed, traffic, members, invites),
            activity,
            activityError,
            manage);
    }

    private static List<OverviewStep> StepsFor(
        ProjectInfo project,
        bool manage,
        OverviewCount databases,
        OverviewCount keys,
        bool? keyUsed,
        MetricsSummary? traffic,
        OverviewCount members,
        int invites)
    {
        var projectId = project.Id;
        var write = project.Role is ProjectRoles.Owner or ProjectRoles.Admin or ProjectRoles.Member;
        List<OverviewStep> steps = [];
        if (write || databases.Value > 0)
        {
            steps.Add(new(
                "overview-step-database",
                "Create a database",
                "Each database is isolated in its own file and placed in the regions you choose.",
                databases.Value > 0,
                OverviewRoutes.PageUrl("databases", projectId, "#databases-create"),
                "Create database"));
        }

        if (manage)
        {
            steps.Add(new(
                "overview-step-key",
                "Create an API key",
                "Scoped keys let your app and scripts call this project.",
                keys.Value > 0,
                OverviewRoutes.PageUrl("keys", projectId, "#keys-api-form"),
                "Create key"));
        }

        var connected = keyUsed ?? (traffic is { Requests: > 0 });
        steps.Add(new(
            "overview-step-connect",
            manage ? "Send your first request" : "Send a request in the last 24 hours",
            "Install an SDK and paste the prefilled snippet from Connect.",
            connected,
            DashboardTabs.ConnectAnchor,
            "Open Connect",
            InPage: true));

        if (manage && !project.IsPersonal)
        {
            steps.Add(new(
                "overview-step-team",
                "Invite a teammate",
                "Share this project with roles from viewer to admin.",
                members.Value > 1 || invites > 0,
                OverviewRoutes.PageUrl("team", projectId, "#team-invite-drawer"),
                "Invite"));
        }

        return steps;
    }

    private static (MetricsSummary? Traffic, DashboardError? Error) TrafficOf(GetMetricsSummaryOutcome outcome) => outcome switch
    {
        MetricsSummary summary => (summary, null),
        ApiFailure failure => (null, DashboardErrorMapper.Map(failure) with { Title = "Traffic unavailable" }),
    };

    private static OverviewCount DatabasesOf(DatabaseCapacityOutcome outcome, bool platform) => outcome switch
    {
        DatabaseCapacity { Used: { } total } capacity => new(
            (int)Math.Min(total, int.MaxValue),
            ProjectMetrics.DatabaseBreakdown(capacity, platform) ?? "Document databases"),
        DatabaseCapacity => OverviewCount.Unavailable,
        ApiFailure failure => Failed(failure),
    };

    private static (OverviewCount Keys, bool? AnyUsed) KeysOf(PagedListingOutcome<ApiKeyInfo> outcome) => outcome switch
    {
        IReadOnlyList<ApiKeyInfo> items => (new(items.Count, "Project API keys"), items.Any(static key => key.LastUsedAt is not null)),
        ApiFailure failure => (Failed(failure), null),
    };

    private static OverviewCount CountOf<T>(PagedListingOutcome<T> outcome, string detail) => outcome switch
    {
        IReadOnlyList<T> items => new(items.Count, detail),
        ApiFailure failure => Failed(failure),
    };

    private static (OverviewCount Members, int Invites) MembersOf(ListMembersOutcome outcome) => outcome switch
    {
        ProjectMembersResponse team => (
            new(team.Members.Count, team.Invites.Count switch
            {
                0 => "No pending invites",
                1 => "1 pending invite",
                var pending => $"{DashboardFormat.Count(pending)} pending invites",
            }),
            team.Invites.Count),
        ApiFailure failure => (Failed(failure), 0),
    };

    private static OverviewCount AppsOf(ListAppsOutcome outcome) => outcome switch
    {
        HostedAppList list => new(list.Items.Count, "Hosted apps"),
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
