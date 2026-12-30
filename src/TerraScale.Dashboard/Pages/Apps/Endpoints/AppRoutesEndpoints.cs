using TerraScale.Dashboard.Pages.Apps.Models;
using TerraScale.Dashboard.Pages.Apps.ViewModels;
using TerraScale.Dashboard.Pages.Apps.Views.Routes;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Apps.Endpoints;

public sealed class AppRoutesSectionProvider : IAppSectionProvider
{
    public AppSection Section => AppSection.Routes;

    public async ValueTask<AppSectionRender> LoadAsync(AppSectionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var model = await AppRoutesViewModel.LoadForSectionAsync(context, cancellationToken);
        return new AppSectionRender(
            typeof(AppRoutesView),
            DashboardResponses.Parameters((nameof(AppRoutesView.Model), model)));
    }
}

public sealed class AddAppDomainActionEndpoint(
    DashboardTabScopes scopes,
    DashboardOptions options,
    TimeProvider timeProvider,
    IEnumerable<IAppSectionProvider> sectionProviders,
    IEnumerable<IAppListPanelProvider> panelProviders)
    : AppsCommandEndpoint(scopes, options, timeProvider, sectionProviders, panelProviders)
{
    protected override string ActionPath => AppRoutesViewModelData.AddDomainAction;

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        AppRoutesViewModel.AddDomainAsync(scope.Client, projectId, form, cancellationToken);

    protected override ValueTask RenderTabAsync(
        DatastarWriter writer,
        DashboardTabScope scope,
        WorkspaceView view,
        CancellationToken cancellationToken) =>
        base.RenderTabAsync(writer, scope, WorkspaceView.FromQuery(HttpContext.Request.Query), cancellationToken);
}

public sealed class UpdateAppDomainTenantActionEndpoint(
    DashboardTabScopes scopes,
    DashboardOptions options,
    TimeProvider timeProvider,
    IEnumerable<IAppSectionProvider> sectionProviders,
    IEnumerable<IAppListPanelProvider> panelProviders)
    : AppsCommandEndpoint(scopes, options, timeProvider, sectionProviders, panelProviders)
{
    protected override string ActionPath => AppRoutesViewModelData.UpdateDomainTenantAction;

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        AppRoutesViewModel.UpdateDomainTenantAsync(scope.Client, projectId, form, cancellationToken);
}

public sealed class VerifyAppDomainActionEndpoint(
    DashboardTabScopes scopes,
    DashboardOptions options,
    TimeProvider timeProvider,
    IEnumerable<IAppSectionProvider> sectionProviders,
    IEnumerable<IAppListPanelProvider> panelProviders)
    : AppsCommandEndpoint(scopes, options, timeProvider, sectionProviders, panelProviders)
{
    protected override string ActionPath => AppRoutesViewModelData.VerifyDomainAction;

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        AppRoutesViewModel.VerifyDomainAsync(scope.Client, projectId, form, cancellationToken);
}

public sealed class DeleteAppDomainActionEndpoint(
    DashboardTabScopes scopes,
    DashboardOptions options,
    TimeProvider timeProvider,
    IEnumerable<IAppSectionProvider> sectionProviders,
    IEnumerable<IAppListPanelProvider> panelProviders)
    : AppsCommandEndpoint(scopes, options, timeProvider, sectionProviders, panelProviders)
{
    protected override string ActionPath => AppRoutesViewModelData.DeleteDomainAction;

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        AppRoutesViewModel.DeleteDomainAsync(scope.Client, projectId, form, cancellationToken);

    protected override async ValueTask RenderTabAsync(
        DatastarWriter writer,
        DashboardTabScope scope,
        WorkspaceView view,
        CancellationToken cancellationToken)
    {
        await writer.ExecuteScriptAsync("document.querySelectorAll('dialog.confirm-dialog[open]').forEach(d => d.close());", autoRemove: true, cancellationToken);
        await base.RenderTabAsync(writer, scope, view, cancellationToken);
    }
}

public sealed class AppRoutesFragmentEndpoint(DashboardTabScopes scopes, DashboardOptions options, TimeProvider timeProvider)
    : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Get($"/app/_/{AppsRoutes.Tab}/{AppRoutesViewModelData.FragmentAction}");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        var appName = DashboardUrls.Query(HttpContext, "app");
        return scopes.RespondAsync(
            HttpContext,
            AppsRoutes.Tab,
            scope => ValueTask.FromResult(DatastarResults.Stream(async (writer, ct) =>
            {
                if (scope.ProjectId is not { Length: > 0 } projectId)
                {
                    await ConsoleActions.PatchNoProjectAsync(writer, scope.Tab, ct);
                    return;
                }

                var model = await AppRoutesViewModel.LoadAsync(
                    scope.Client,
                    projectId,
                    scope.InitialProject,
                    string.IsNullOrWhiteSpace(appName) ? null : appName.Trim(),
                    options.HostingEnabled && scope.User.Products.Apps,
                    timeProvider,
                    cancellationToken: ct);
                await writer.PatchComponentAsync<AppRoutesView>(
                    DashboardResponses.Parameters((nameof(AppRoutesView.Model), model)),
                    $"#{AppRoutesViewModelData.SectionId}",
                    DatastarPatchMode.Outer,
                    ct);
                await DashboardResponses.TabLoadedAsync(writer, ct);
            })),
            cancellationToken);
    }
}
