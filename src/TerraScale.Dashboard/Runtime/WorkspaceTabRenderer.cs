using Microsoft.AspNetCore.Components;
using TerraScale.Dashboard.Pages.Account.Models;
using TerraScale.Dashboard.Pages.Account.ViewModels;
using TerraScale.Dashboard.Pages.Account.Views;
using TerraScale.Dashboard.Pages.Admin.Endpoints;
using TerraScale.Dashboard.Pages.Admin.Views;
using TerraScale.Dashboard.Pages.Analytics.Models;
using TerraScale.Dashboard.Pages.Analytics.ViewModels;
using TerraScale.Dashboard.Pages.Analytics.Views;
using TerraScale.Dashboard.Pages.Apps.Models;
using TerraScale.Dashboard.Pages.Apps.ViewModels;
using TerraScale.Dashboard.Pages.Apps.Views;
using TerraScale.Dashboard.Pages.Audit.Models;
using TerraScale.Dashboard.Pages.Audit.ViewModels;
using TerraScale.Dashboard.Pages.Audit.Views;
using TerraScale.Dashboard.Pages.Auth.Models;
using TerraScale.Dashboard.Pages.Auth.ViewModels;
using TerraScale.Dashboard.Pages.Auth.Views;
using TerraScale.Dashboard.Pages.Billing.Models;
using TerraScale.Dashboard.Pages.Billing.ViewModels;
using TerraScale.Dashboard.Pages.Billing.Views;
using TerraScale.Dashboard.Pages.Containers.Models;
using TerraScale.Dashboard.Pages.Containers.ViewModels;
using TerraScale.Dashboard.Pages.Containers.Views;
using TerraScale.Dashboard.Pages.Databases.Models;
using TerraScale.Dashboard.Pages.Databases.ViewModels;
using TerraScale.Dashboard.Pages.Databases.Views;
using TerraScale.Dashboard.Pages.Explorer.Models;
using TerraScale.Dashboard.Pages.Explorer.ViewModels;
using TerraScale.Dashboard.Pages.Explorer.Views;
using TerraScale.Dashboard.Pages.Files.Models;
using TerraScale.Dashboard.Pages.Files.ViewModels;
using TerraScale.Dashboard.Pages.Files.Views;
using TerraScale.Dashboard.Pages.Functions.Models;
using TerraScale.Dashboard.Pages.Functions.ViewModels;
using TerraScale.Dashboard.Pages.Functions.Views;
using TerraScale.Dashboard.Pages.Health.Models;
using TerraScale.Dashboard.Pages.Health.Views;
using TerraScale.Dashboard.Pages.Keys.Models;
using TerraScale.Dashboard.Pages.Keys.ViewModels;
using TerraScale.Dashboard.Pages.Keys.Views;
using TerraScale.Dashboard.Pages.Overview.Models;
using TerraScale.Dashboard.Pages.Overview.ViewModels;
using TerraScale.Dashboard.Pages.Overview.Views;
using TerraScale.Dashboard.Pages.Projects.Models;
using TerraScale.Dashboard.Pages.Projects.ViewModels;
using TerraScale.Dashboard.Pages.Projects.Views;
using TerraScale.Dashboard.Pages.Channels.Models;
using TerraScale.Dashboard.Pages.Channels.ViewModels;
using TerraScale.Dashboard.Pages.Channels.Views;
using TerraScale.Dashboard.Pages.Queues.Models;
using TerraScale.Dashboard.Pages.Queues.ViewModels;
using TerraScale.Dashboard.Pages.Queues.Views;
using TerraScale.Dashboard.Pages.Setup.Models;
using TerraScale.Dashboard.Pages.Setup.ViewModels;
using TerraScale.Dashboard.Pages.Setup.Views;
using TerraScale.Dashboard.Pages.Shell.Models;
using TerraScale.Dashboard.Pages.Team.Models;
using TerraScale.Dashboard.Pages.Team.ViewModels;
using TerraScale.Dashboard.Pages.Team.Views;
using TerraScale.Dashboard.Pages.Usage.Models;
using TerraScale.Dashboard.Pages.Usage.ViewModels;
using TerraScale.Dashboard.Pages.Usage.Views;
using TerraScale.Dashboard.Pages.Webhooks.Models;
using TerraScale.Dashboard.Pages.Webhooks.ViewModels;
using TerraScale.Dashboard.Pages.Webhooks.Views;
using TerraScale.Endpoints.Razor;

namespace TerraScale.Dashboard.Runtime;

public sealed record InitialTabContent(MarkupString Html, string? StreamUrl, string? CanonicalScript = null);

public sealed class WorkspaceTabRenderer(
    RazorFragmentRenderer razor,
    DashboardLiveFeed live,
    DashboardOptions options,
    DashboardTabScopes tabScopes,
    TimeProvider timeProvider,
    AccountViewModel accountViewModel,
    AnalyticsViewModel analyticsViewModel,
    AuditViewModel auditViewModel,
    BillingViewModel billingViewModel,
    DatabasesViewModel databasesViewModel,
    ExplorerViewModel explorerViewModel,
    FilesViewModel filesViewModel,
    KeysViewModel keysViewModel,
    ProjectsViewModel projectsViewModel,
    QueuesViewModel queuesViewModel,
    ChannelsViewModel channelsViewModel,
    SetupViewModel setupViewModel,
    TeamViewModel teamViewModel,
    UsageViewModel usageViewModel,
    WebhooksViewModel webhooksViewModel,
    IEnumerable<IAppSectionProvider> appSectionProviders,
    IEnumerable<IAppListPanelProvider> appListPanelProviders)
{
    private readonly IReadOnlyList<IAppSectionProvider> _appSectionProviders = [.. appSectionProviders];
    private readonly IReadOnlyList<IAppListPanelProvider> _appListPanelProviders = [.. appListPanelProviders];
    public async ValueTask<InitialTabContent?> RenderAsync(
        DashboardUser user,
        TerraScaleClient client,
        DashboardTab tab,
        ShellState state,
        IQueryCollection query,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(tab);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(query);

        var activeProject = state.ActiveProject;
        if (((tab.ProjectScoped || tab.Key == DashboardTabs.DefaultKey) && activeProject is null)
            || tab.Key != DashboardTabs.AdminKey && string.Equals(activeProject?.Id?.Trim(), options.PlatformProjectId, StringComparison.Ordinal))
        {
            return null;
        }

        var view = WorkspaceView.FromQuery(query);
        if (tab.Key == BillingRoutes.Key && BillingRoutes.CheckoutOf(view[BillingRoutes.CheckoutQuery]) is not null)
        {
            return null;
        }

        var scope = new DashboardTabScope(user, client, tab, activeProject?.Id) { InitialProject = activeProject, InitialShell = state };
        var streamUrl = BuildStreamUrl(tab, scope, view, query);
        var (html, canonicalScript) = await RenderFragmentAsync(tab, scope, view, state, cancellationToken);
        return html is null ? null : new InitialTabContent(new MarkupString(html), streamUrl, canonicalScript);
    }

    private string? BuildStreamUrl(
        DashboardTab tab,
        DashboardTabScope scope,
        WorkspaceView view,
        IQueryCollection query)
    {
        if (!tab.Live)
        {
            return null;
        }

        var baseUrl = DashboardTabs.FeedUrl(tab, scope.ProjectId, query);
        var mark = tab.Key == HealthRoutes.Key
            ? live.RenderMark()
            : live.PrimeRenderMark(scope, includeProjectDocuments: tab.Key == ExplorerRoutes.Key && ExplorerRoutes.FollowsDocuments(ExplorerState.From(view)));
        return mark is not null ? DashboardLiveFeed.WithRenderMark(baseUrl, mark) : baseUrl;
    }

    private async ValueTask<(string? Html, string? CanonicalScript)> RenderFragmentAsync(
        DashboardTab tab,
        DashboardTabScope scope,
        WorkspaceView view,
        ShellState state,
        CancellationToken cancellationToken)
    {
        switch (tab.Key)
        {
            case OverviewRoutes.Key:
                {
                    var project = scope.InitialProject!;
                    var model = await OverviewViewModel.LoadAsync(scope.Client, project, OverviewRoutes.RangeOf(view), options.HostingEnabled && scope.User.Products.Apps, timeProvider, cancellationToken);
                    var html = await razor.RenderAsync<OverviewTab>(
                        DashboardResponses.Parameters((nameof(OverviewTab.Model), model)),
                        cancellationToken);
                    return (html, null);
                }

            case ProjectsRoutes.Key:
                {
                    var model = await projectsViewModel.LoadAsync(scope, null, null, cancellationToken);
                    var html = await razor.RenderAsync<ProjectsTab>(
                        DashboardResponses.Parameters((nameof(ProjectsTab.Model), model)),
                        cancellationToken);
                    return (html, null);
                }

            case DatabasesRoutes.Key:
                {
                    var model = await databasesViewModel.LoadAsync(
                        scope.Client,
                        scope.RequireProjectId,
                        view,
                        DatabasesQuery.From(view),
                        true,
                        null,
                        null,
                        cancellationToken);
                    model = (await model.WithDirectoryDetailsAsync(scope.Client, view, cancellationToken)) with
                    {
                        CanCreateDatabase = scope.InitialProject is null || ProjectsModel.CanCreateDatabase(scope.InitialProject),
                        UserId = scope.User.Id,
                    };
                    var html = await razor.RenderAsync<DatabasesTab>(
                        DashboardResponses.Parameters((nameof(DatabasesTab.Model), model)),
                        cancellationToken);
                    return (html, model.Canonical?.ReplaceScript());
                }

            case ExplorerRoutes.Key:
                {
                    var model = await explorerViewModel.LoadAsync(scope, ExplorerState.From(view), null, null, cancellationToken);
                    var html = await razor.RenderAsync<ExplorerTab>(
                        DashboardResponses.Parameters((nameof(ExplorerTab.Model), model)),
                        cancellationToken);
                    return (html, null);
                }

            case FilesRoutes.Key:
                {
                    var model = await filesViewModel.LoadAsync(
                        scope.Client,
                        scope.RequireProjectId,
                        scope.InitialProject,
                        view[FilesRoutes.BucketField],
                        FilesRoutes.PrefixOf(view),
                        FilesRoutes.CursorOf(view),
                        null,
                        null,
                        cancellationToken);
                    var html = await razor.RenderAsync<FilesTab>(
                        DashboardResponses.Parameters((nameof(FilesTab.Model), model)),
                        cancellationToken);
                    return (html, null);
                }

            case ChannelsRoutes.Key:
                {
                    var db = view["db"].Trim();
                    var range = view["range"].Trim();
                    var model = await channelsViewModel.LoadAsync(
                        scope,
                        db.Length > 0 ? db : null,
                        range.Length > 0 ? range : null,
                        cancellationToken);
                    var html = await razor.RenderAsync<ChannelsTab>(
                        DashboardResponses.Parameters((nameof(ChannelsTab.Model), (object?)model)),
                        cancellationToken);
                    return (html, null);
                }

            case QueuesRoutes.Key:
                {
                    var model = await queuesViewModel.LoadAsync(
                        scope,
                        tabScopes,
                        QueuesQuery.From(view),
                        cancellationToken);
                    var html = await razor.RenderAsync<QueuesTab>(
                        DashboardResponses.Parameters((nameof(QueuesTab.Model), model)),
                        cancellationToken);
                    return (html, null);
                }

            case FunctionsRoutes.Key:
                {
                    var html = await FunctionsViewModel.LoadAsync(scope, view, cancellationToken) switch
                    {
                        FunctionPageModel page => await razor.RenderAsync<FunctionPage>(DashboardResponses.Parameters((nameof(FunctionPage.Model), page)), cancellationToken),
                        FunctionsListModel list => await razor.RenderAsync<FunctionsList>(DashboardResponses.Parameters((nameof(FunctionsList.Model), list)), cancellationToken),
                    };
                    return (html, null);
                }

            case AppsTabModel.Tab:
                {
                    var html = await AppsViewModel.LoadPageAsync(scope, view, options.HostingEnabled && scope.User.Products.Apps, timeProvider, _appSectionProviders, _appListPanelProviders, cancellationToken) switch
                    {
                        AppsTabModel list => await razor.RenderAsync<AppsTab>(
                            DashboardResponses.Parameters((nameof(AppsTab.Model), list)),
                            cancellationToken),
                        AppShellModel shell => await razor.RenderAsync<AppShell>(
                            DashboardResponses.Parameters((nameof(AppShell.Model), shell)),
                            cancellationToken),
                    };
                    return (html, null);
                }

            case ContainersTabModel.Tab:
                {
                    var model = await ContainersViewModel.LoadAsync(scope.Client, scope.RequireProjectId, scope.InitialProject, options.ContainersEnabled, options.ContainerUsageEnabled, cancellationToken);
                    var html = await razor.RenderAsync<ContainersTab>(
                        DashboardResponses.Parameters((nameof(ContainersTab.Model), model)),
                        cancellationToken);
                    return (html, null);
                }

            case WebhooksRoutes.Key:
                {
                    var model = await webhooksViewModel.LoadAsync(
                        scope.Client,
                        scope.RequireProjectId,
                        WebhooksRoutes.SelectedOf(view),
                        WebhooksRoutes.BeforeOf(view),
                        WebhooksRoutes.DatabaseOf(view),
                        WebhooksRoutes.TenantOf(view),
                        null,
                        cancellationToken);
                    var html = await razor.RenderAsync<WebhooksTab>(
                        DashboardResponses.Parameters((nameof(WebhooksTab.Model), model)),
                        cancellationToken);
                    return (html, null);
                }

            case AuthSections.Tab:
                {
                    var section = AuthSections.Find(view[AuthSections.Query]);
                    var model = await AuthTabViewModel.LoadAsync(
                        scope.Client,
                        scope.RequireProjectId,
                        section,
                        view,
                        scope.InitialProject,
                        options.HostingEnabled && scope.User.Products.Apps,
                        cancellationToken);
                    var html = await razor.RenderAsync<AuthTab>(
                        DashboardResponses.Parameters((nameof(AuthTab.Model), model)),
                        cancellationToken);
                    return (html, null);
                }

            case KeysRoutes.Key:
                {
                    var model = await keysViewModel.LoadAsync(scope, null, cancellationToken);
                    var html = await razor.RenderAsync<KeysTab>(
                        DashboardResponses.Parameters((nameof(KeysTab.Model), model)),
                        cancellationToken);
                    return (html, null);
                }

            case TeamRoutes.Key:
                {
                    var model = await teamViewModel.LoadAsync(
                        scope,
                        scope.RequireProjectId,
                        null,
                        cancellationToken);
                    var section = view["section"] switch
                    {
                        "invites" => "invites",
                        "roles" => "roles",
                        "members" => "members",
                        _ => null,
                    };
                    var html = await razor.RenderAsync<TeamTab>(
                        DashboardResponses.Parameters(
                            (nameof(TeamTab.Model), model),
                            (nameof(TeamTab.Section), section)),
                        cancellationToken);
                    return (html, null);
                }

            case AuditRoutes.Key:
                {
                    var model = await auditViewModel.LoadAsync(
                        scope,
                        scope.RequireProjectId,
                        AuditRoutes.ActionOf(view),
                        AuditRoutes.CategoryOf(view),
                        AuditRoutes.CursorOf(view),
                        null,
                        cancellationToken);
                    var html = await razor.RenderAsync<AuditTab>(
                        DashboardResponses.Parameters((nameof(AuditTab.Model), model)),
                        cancellationToken);
                    return (html, null);
                }

            case AnalyticsRoutes.Key:
                {
                    var model = await analyticsViewModel.LoadAsync(scope.Client, scope.RequireProjectId, view, null, null, cancellationToken);
                    var html = await razor.RenderAsync<AnalyticsTab>(
                        DashboardResponses.Parameters((nameof(AnalyticsTab.Model), model)),
                        cancellationToken);
                    return (html, null);
                }

            case HealthRoutes.Key:
                {
                    var model = await HealthSnapshot.CaptureAsync(scope.Client, timeProvider, cancellationToken);
                    var html = await razor.RenderAsync<HealthTab>(
                        DashboardResponses.Parameters((nameof(HealthTab.Model), model)),
                        cancellationToken);
                    return (html, null);
                }

            case UsageRoutes.Key:
                {
                    var model = await usageViewModel.LoadAsync(scope, null, cancellationToken, view["scope"]);
                    var html = await razor.RenderAsync<UsageTab>(
                        DashboardResponses.Parameters((nameof(UsageTab.Model), model)),
                        cancellationToken);
                    return (html, null);
                }

            case BillingRoutes.Key:
                {
                    var model = await billingViewModel.LoadAsync(scope, null, cancellationToken);
                    var html = await razor.RenderAsync<BillingTab>(
                        DashboardResponses.Parameters((nameof(BillingTab.Model), model)),
                        cancellationToken);
                    return (html, null);
                }

            case SetupRoutes.Key:
                {
                    var model = await setupViewModel.LoadAsync(scope, view, cancellationToken);
                    var html = await razor.RenderAsync<SetupTab>(
                        DashboardResponses.Parameters((nameof(SetupTab.Model), model)),
                        cancellationToken);
                    return (html, null);
                }

            case AccountRoutes.Key:
                {
                    var model = await accountViewModel.LoadAsync(scope, null, null, cancellationToken);
                    var html = await razor.RenderAsync<AccountTab>(
                        DashboardResponses.Parameters((nameof(AccountTab.Model), model)),
                        cancellationToken);
                    return (html, null);
                }

            case DashboardTabs.AdminKey:
                {
                    var model = await AdminRenderer.LoadAsync(scope, options, view, cancellationToken);
                    var html = await razor.RenderAsync<AdminTab>(
                        DashboardResponses.Parameters((nameof(AdminTab.Model), model)),
                        cancellationToken);
                    return (html, null);
                }
            case AuthTabModel.ConsoleTab:
                {
                    if (!state.PlatformOwner)
                    {
                        return (null, null);
                    }

                    var sectionKey = view[AuthSections.Query];
                    var section = AuthTab.ConsoleSections.Contains(sectionKey, StringComparer.Ordinal)
                        ? AuthSections.Find(sectionKey)
                        : AuthSections.Find(AuthSections.LoginPage);
                    var model = await AuthTabViewModel.LoadAsync(
                        scope.Client,
                        options.PlatformProjectId,
                        section,
                        view,
                        initialProject: null,
                        hostingEnabled: false,
                        cancellationToken);
                    var html = await razor.RenderAsync<AuthTab>(
                        DashboardResponses.Parameters((nameof(AuthTab.Model), model with { Console = true, Apps = [] })),
                        cancellationToken);
                    return (html, null);
                }

            default:
                return (null, null);
        }
    }
}
