using TerraScale.Dashboard.Pages.Admin.ViewModels;
using TerraScale.Dashboard.Pages.Apps.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Apps.ViewModels;

internal static class AppsViewModel
{
    internal readonly union AppsPage(AppsTabModel, AppShellModel);

    internal static async ValueTask<AppsPage> LoadPageAsync(
        DashboardTabScope scope,
        WorkspaceView view,
        bool hostingEnabled,
        TimeProvider timeProvider,
        IReadOnlyList<IAppSectionProvider> sectionProviders,
        IReadOnlyList<IAppListPanelProvider> panelProviders,
        CancellationToken cancellationToken)
    {
        var projectId = scope.RequireProjectId;
        var now = timeProvider.GetUtcNow();
        var appName = view[AppsRoutes.AppQuery];
        if (AppsRoutes.IsValidName(appName))
        {
            var section = AppsRoutes.ParseSection(view[AppsRoutes.SectionQuery]);
            var shell = await LoadShellAsync(
                scope.Client,
                projectId,
                scope.InitialProject,
                appName,
                section,
                view,
                hostingEnabled,
                now,
                sectionProviders,
                cancellationToken);
            if (shell.Body is AppSettingsModel { CanManage: true } settings)
            {
                shell = shell with { Body = settings with { Repositories = await Endpoints.GitHubTrustEndpoint.LoadAsync(scope, appName, cancellationToken) } };
            }
            return shell.Error is not null ? shell : shell with
            {
                Viewer = scope.User,
                TenantId = section is AppSection.Traces or AppSection.Issues or AppSection.Logs ? view["tenantId"] : null,
                Suspensions = await AdminSuspensionsViewModel.ForProjectAsync(scope, cancellationToken),
            };
        }

        var panel = AppsRoutes.ParsePanel(view[AppsRoutes.PanelQuery]);
        var list = await LoadListAsync(
            scope.Client,
            projectId,
            scope.InitialProject,
            panel,
            view,
            hostingEnabled,
            now,
            panelProviders,
            cancellationToken);
        return list.Error is not null ? list : list with
        {
            Viewer = scope.User,
            Suspensions = await AdminSuspensionsViewModel.ForProjectAsync(scope, cancellationToken),
        };
    }

    internal static async ValueTask<AppsTabModel> LoadListAsync(
        TerraScaleClient client,
        string projectId,
        ProjectInfo? initialProject,
        AppsListPanel panel,
        WorkspaceView view,
        bool hostingEnabled,
        DateTimeOffset now,
        IReadOnlyList<IAppListPanelProvider> panelProviders,
        CancellationToken cancellationToken)
    {
        var access = await ResolveAccessAsync(client, projectId, initialProject, cancellationToken);
        if (access is DashboardError accessError)
        {
            return new AppsTabModel(projectId, [], false, now, panel, Error: accessError);
        }

        var granted = access switch
        {
            Access value => value,
            DashboardError => default,
        };

        if (!hostingEnabled)
        {
            return new AppsTabModel(
                projectId,
                [],
                false,
                now,
                panel,
                Error: DashboardErrorMapper.Map(new ServiceUnavailable("hosting_disabled", "App hosting is disabled.", null)));
        }

        var panelProvider = panel == AppsListPanel.Apps
            ? null
            : panelProviders.FirstOrDefault(p => p.Panel == panel);

        if (panel != AppsListPanel.Apps)
        {
            if (panelProvider is null)
            {
                return new AppsTabModel(projectId, [], granted.CanManage, now, panel, HasPanelProvider: false);
            }

            var panelContext = new AppListPanelContext(
                client,
                projectId,
                granted.CanManage,
                granted.IsOwner,
                view,
                now,
                AppsRoutes.ListUrl(projectId, panel),
                AppsRoutes.ListFragmentUrl(projectId, panel));
            var render = await panelProvider.LoadAsync(panelContext, cancellationToken);
            return new AppsTabModel(projectId, [], granted.CanManage, now, panel, render, HasPanelProvider: true);
        }

        var range = AppsFleetRoutes.ParseRange(view[AppsFleetRoutes.RangeQuery]);
        var sort = AppsFleetRoutes.ParseSort(view[AppsFleetRoutes.SortQuery]);
        var descending = AppsFleetRoutes.ParseDescending(view[AppsFleetRoutes.DirQuery], sort);
        var query = AppsFleetRoutes.CleanQuery(view[AppsFleetRoutes.SearchQuery]);

        var metricsTask = client.Apps.GetProjectMetricsAsync(projectId, range, cancellationToken);
        var usageTask = client.Billing.GetProjectUsageAsync(projectId, cancellationToken);
        await Task.WhenAll(metricsTask, usageTask);

        var usage = await usageTask switch
        {
            ProjectUsage value => value,
            ApiFailure => null,
        };
        var planLimit = AppsFleetAnalysis.PlanAppLimitOf(usage);
        var planName = AppsFleetAnalysis.PlanNameOf(usage);

        var metricsOutcome = await metricsTask;
        var list = metricsOutcome switch
        {
            ProjectAppsMetricsResponse metrics => BuildMetricsList(
                projectId,
                metrics,
                granted.CanManage,
                now,
                panel,
                sort,
                descending,
                query,
                planLimit,
                planName),
            ApiFailure failure => await HandleMetricsFailureAsync(
                client,
                projectId,
                failure,
                granted.CanManage,
                now,
                panel,
                range,
                sort,
                descending,
                query,
                planLimit,
                planName,
                cancellationToken),
        };
        return list with { IsOwner = granted.IsOwner };
    }

    private static AppsTabModel BuildMetricsList(
        string projectId,
        ProjectAppsMetricsResponse metrics,
        bool canManage,
        DateTimeOffset now,
        AppsListPanel panel,
        string sort,
        bool descending,
        string? query,
        int planLimit,
        string? planName)
    {
        var allRows = new AppsFleetRow[metrics.Apps.Count];
        var appInfos = new HostedReleaseAppInfo[metrics.Apps.Count];
        var hasServerData = metrics.Coverage.Complete || metrics.Coverage.Nodes.Count > 0;
        for (var i = 0; i < metrics.Apps.Count; i++)
        {
            var item = metrics.Apps[i];
            var rising = AppsFleetAnalysis.AnalyzeRisingErrors(item.Series);
            allRows[i] = new AppsFleetRow(
                item.App,
                item.Url,
                item.Version,
                item.LastDeploy,
                hasServerData ? item.State : (item.NeedsRedeploy ? "needs_redeploy" : "unknown"),
                item.NeedsRedeploy,
                item.RolloutPercent,
                hasServerData ? item : null,
                hasServerData ? rising : RisingErrorInfo.None);
            appInfos[i] = new HostedReleaseAppInfo(
                projectId,
                item.App,
                item.Url,
                item.Version,
                item.LastDeploy,
                item.NeedsRedeploy,
                []);
        }

        var visible = AppsFleetAnalysis.FilterAndSort(allRows, query, sort, descending);
        var fleet = new AppsFleetViewData(
            metrics.Range,
            sort,
            descending,
            query,
            metrics.Totals,
            metrics.Coverage,
            allRows,
            visible,
            planLimit,
            planName,
            MetricsNotice: null,
            metrics.Start,
            metrics.End,
            metrics.StepSeconds);
        return new AppsTabModel(projectId, appInfos, canManage, now, panel, Fleet: fleet);
    }

    private static async ValueTask<AppsTabModel> HandleMetricsFailureAsync(
        TerraScaleClient client,
        string projectId,
        ApiFailure failure,
        bool canManage,
        DateTimeOffset now,
        AppsListPanel panel,
        string range,
        string sort,
        bool descending,
        string? query,
        int planLimit,
        string? planName,
        CancellationToken cancellationToken)
    {
        if (failure is NotFound)
        {
            return await client.Apps.ListAsync(projectId, cancellationToken) switch
            {
                HostedReleaseAppList apps => BuildFallbackList(
                    projectId,
                    apps.Items,
                    canManage,
                    now,
                    panel,
                    range,
                    sort,
                    descending,
                    query,
                    planLimit,
                    planName,
                    "Metrics are not available on this server version."),
                ApiFailure listFailure => new AppsTabModel(projectId, [], canManage, now, panel, Error: DashboardErrorMapper.Map(listFailure)),
            };
        }

        return new AppsTabModel(projectId, [], canManage, now, panel, Error: DashboardErrorMapper.Map(failure));
    }

    private static AppsTabModel BuildFallbackList(
        string projectId,
        IReadOnlyList<HostedReleaseAppInfo> apps,
        bool canManage,
        DateTimeOffset now,
        AppsListPanel panel,
        string range,
        string sort,
        bool descending,
        string? query,
        int planLimit,
        string? planName,
        string notice)
    {
        var allRows = new AppsFleetRow[apps.Count];
        for (var i = 0; i < apps.Count; i++)
        {
            var app = apps[i];
            var state = app.NeedsRedeploy ? "needs_redeploy" : "unknown";
            allRows[i] = new AppsFleetRow(
                app.Name,
                app.Url,
                app.Version,
                app.UpdatedAt,
                state,
                app.NeedsRedeploy,
                null,
                null,
                RisingErrorInfo.None,
                app.Releases.Count);
        }

        var visible = AppsFleetAnalysis.FilterAndSort(allRows, query, sort, descending);
        var fleet = new AppsFleetViewData(
            range,
            sort,
            descending,
            query,
            Totals: null,
            Coverage: null,
            allRows,
            visible,
            planLimit,
            planName,
            notice,
            Start: null,
            End: null,
            StepSeconds: 0);
        return new AppsTabModel(projectId, apps, canManage, now, panel, Fleet: fleet);
    }

    internal static async ValueTask<AppShellModel> LoadShellAsync(
        TerraScaleClient client,
        string projectId,
        ProjectInfo? initialProject,
        string appName,
        AppSection section,
        WorkspaceView view,
        bool hostingEnabled,
        DateTimeOffset now,
        IReadOnlyList<IAppSectionProvider> sectionProviders,
        CancellationToken cancellationToken)
    {
        var pageUrl = AppsRoutes.AppUrl(projectId, appName, section);
        var access = await ResolveAccessAsync(client, projectId, initialProject, cancellationToken);
        if (access is DashboardError accessError)
        {
            return new AppShellModel(projectId, appName, section, false, false, null, null, null, AppNoBody.Instance, now, accessError, pageUrl);
        }

        var granted = access switch
        {
            Access value => value,
            DashboardError => default,
        };

        if (!hostingEnabled)
        {
            return new AppShellModel(
                projectId,
                appName,
                section,
                false,
                false,
                null,
                null,
                null,
                AppNoBody.Instance,
                now,
                DashboardErrorMapper.Map(new ServiceUnavailable("hosting_disabled", "App hosting is disabled.", null)),
                pageUrl);
        }

        var appOutcome = await client.Apps.GetAsync(projectId, appName, cancellationToken);
        if (appOutcome is ApiFailure appFailure)
        {
            return new AppShellModel(
                projectId,
                appName,
                section,
                granted.CanManage,
                granted.IsOwner,
                null,
                null,
                null,
                AppNoBody.Instance,
                now,
                DashboardErrorMapper.Map(appFailure),
                pageUrl);
        }

        var app = appOutcome switch
        {
            HostedReleaseAppInfo info => info,
            ApiFailure => default!,
        };

        var refreshUrl = AppsRoutes.FragmentUrl(projectId, appName, section);

        switch (section)
        {
            case AppSection.Overview:
                {
                    var overview = await AppOverviewViewModel.LoadAsync(client, projectId, app, granted.CanManage, now, cancellationToken);
                    return new AppShellModel(projectId, appName, section, granted.CanManage, granted.IsOwner, app, overview.Rollout, overview.RollbackGuard, overview, now, RetryUrl: pageUrl);
                }

            case AppSection.Releases:
                {
                    var releases = await AppReleasesViewModel.LoadAsync(client, projectId, app, granted.CanManage, view, now, cancellationToken);
                    return new AppShellModel(projectId, appName, section, granted.CanManage, granted.IsOwner, app, releases.Rollout, releases.RollbackGuard, releases, now, RetryUrl: pageUrl);
                }

            case AppSection.Settings:
                {
                    var rolloutOutcome = await client.Apps.GetRolloutAsync(projectId, appName, cancellationToken);
                    AppRolloutInfo? rollout = null;
                    HostedRollbackGuardInfo? guard = null;
                    DashboardError? guardError = null;
                    switch (rolloutOutcome)
                    {
                        case HostedAppRolloutStatus status:
                            rollout = status.Rollout;
                            guard = status.RollbackGuard;
                            break;
                        case ApiFailure failure:
                            guardError = DashboardErrorMapper.Map(failure);
                            break;
                    }

                    var settings = new AppSettingsModel(projectId, app, granted.CanManage, now, guard, guardError);
                    return new AppShellModel(projectId, appName, section, granted.CanManage, granted.IsOwner, app, rollout, guard, settings, now, RetryUrl: pageUrl);
                }

            case AppSection.Traffic:
            case AppSection.Issues:
            case AppSection.Logs:
            case AppSection.Traces:
            case AppSection.Analytics:
            case AppSection.Routes:
            case AppSection.Triggers:
            case AppSection.Secrets:
            case AppSection.Assets:
                {
                    var provider = sectionProviders.FirstOrDefault(p => p.Section == section);
                    if (provider is null)
                    {
                        var label = AppsRoutes.SectionLabel(section);
                        var unavailable = new AppSectionUnavailable(section, $"{label} is not wired yet", $"The {label.ToLowerInvariant()} view for {app.Name} is not registered in this build.");
                        return new AppShellModel(projectId, appName, section, granted.CanManage, granted.IsOwner, app, null, null, unavailable, now, RetryUrl: pageUrl);
                    }

                    var context = new AppSectionContext(client, projectId, app, granted.CanManage, granted.IsOwner, view, now, pageUrl, refreshUrl);
                    var render = await provider.LoadAsync(context, cancellationToken);
                    return new AppShellModel(projectId, appName, section, granted.CanManage, granted.IsOwner, app, null, null, render, now, RetryUrl: pageUrl);
                }

            default:
                throw new ArgumentOutOfRangeException(nameof(section));
        }
    }

    internal static async ValueTask<ConsoleCommandOutcome> DeleteAsync(
        TerraScaleClient client,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken)
    {
        var name = form["app"];
        if (!AppsRoutes.IsValidName(name))
        {
            return new ConsoleInvalid("Choose an app", "Refresh Apps and select an app to delete.");
        }

        var typed = form[DashboardConfirm.NameField].Trim();
        if (!string.Equals(typed, name, StringComparison.Ordinal))
        {
            return new ConsoleInvalid(
                "Name does not match",
                typed.Length == 0
                    ? "Type the app name to confirm deletion. Nothing was deleted."
                    : $"The name you typed does not match '{name}'. Nothing was deleted.");
        }

        return await client.Apps.DeleteAsync(projectId, name, cancellationToken) switch
        {
            DeletedAppResponse => new ConsoleRedirected(AppsRoutes.ListUrl(projectId)),
            ApiFailure failure => new ConsoleApiFailed(failure),
        };
    }

    private static async ValueTask<AccessOutcome> ResolveAccessAsync(
        TerraScaleClient client,
        string projectId,
        ProjectInfo? initialProject,
        CancellationToken cancellationToken)
    {
        if (initialProject?.Id == projectId)
        {
            return AccessOf(initialProject);
        }

        return await client.Projects.GetProjectAsync(projectId, cancellationToken) switch
        {
            ProjectInfo project => AccessOf(project),
            ApiFailure failure => DashboardErrorMapper.Map(failure),
        };
    }

    private static Access AccessOf(ProjectInfo project) => new(
        project.Role is ProjectRoles.Owner or ProjectRoles.Admin,
        project.Role is ProjectRoles.Owner);

    private readonly record struct Access(bool CanManage, bool IsOwner);

    private readonly union AccessOutcome(Access, DashboardError);
}
