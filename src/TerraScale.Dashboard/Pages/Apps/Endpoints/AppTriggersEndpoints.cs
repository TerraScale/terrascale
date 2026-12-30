using TerraScale.Dashboard.Pages.Apps.Models;
using TerraScale.Dashboard.Pages.Apps.ViewModels;
using TerraScale.Dashboard.Pages.Apps.Views.Triggers;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Apps.Endpoints;

public sealed class AppTriggersSectionProvider : IAppSectionProvider
{
    public AppSection Section => AppSection.Triggers;

    public async ValueTask<AppSectionRender> LoadAsync(AppSectionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var model = await AppTriggersViewModel.LoadForSectionAsync(context, cancellationToken);
        return new AppSectionRender(
            typeof(AppTriggersView),
            DashboardResponses.Parameters((nameof(AppTriggersView.Model), model)));
    }
}

public sealed class RunAppCronActionEndpoint(
    DashboardTabScopes scopes,
    DashboardOptions options,
    TimeProvider timeProvider,
    IEnumerable<IAppSectionProvider> sectionProviders,
    IEnumerable<IAppListPanelProvider> panelProviders)
    : AppsCommandEndpoint(scopes, options, timeProvider, sectionProviders, panelProviders)
{
    protected override string ActionPath => AppTriggersViewModelData.RunCronAction;

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        AppTriggersViewModel.RunCronAsync(scope.Client, projectId, form, cancellationToken);
}

public sealed class RetryAppQueueMessageActionEndpoint(
    DashboardTabScopes scopes,
    DashboardOptions options,
    TimeProvider timeProvider,
    IEnumerable<IAppSectionProvider> sectionProviders,
    IEnumerable<IAppListPanelProvider> panelProviders)
    : AppsCommandEndpoint(scopes, options, timeProvider, sectionProviders, panelProviders)
{
    protected override string ActionPath => AppTriggersViewModelData.RetryQueueMessageAction;

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        AppTriggersViewModel.RetryQueueMessageAsync(scope.Client, projectId, form, cancellationToken);
}

public sealed class RetryAppDeadBatchActionEndpoint(
    DashboardTabScopes scopes,
    DashboardOptions options,
    TimeProvider timeProvider,
    IEnumerable<IAppSectionProvider> sectionProviders,
    IEnumerable<IAppListPanelProvider> panelProviders)
    : AppsCommandEndpoint(scopes, options, timeProvider, sectionProviders, panelProviders)
{
    protected override string ActionPath => AppTriggersViewModelData.RetryDeadBatchAction;

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        AppTriggersViewModel.RetryDeadBatchAsync(scope.Client, projectId, form, cancellationToken);
}

public sealed class DeleteAppDeadBatchActionEndpoint(
    DashboardTabScopes scopes,
    DashboardOptions options,
    TimeProvider timeProvider,
    IEnumerable<IAppSectionProvider> sectionProviders,
    IEnumerable<IAppListPanelProvider> panelProviders)
    : AppsCommandEndpoint(scopes, options, timeProvider, sectionProviders, panelProviders)
{
    protected override string ActionPath => AppTriggersViewModelData.DeleteDeadBatchAction;

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        AppTriggersViewModel.DeleteDeadBatchAsync(scope.Client, projectId, form, cancellationToken);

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

public sealed class CancelAppJobActionEndpoint(
    DashboardTabScopes scopes,
    DashboardOptions options,
    TimeProvider timeProvider,
    IEnumerable<IAppSectionProvider> sectionProviders,
    IEnumerable<IAppListPanelProvider> panelProviders)
    : AppsCommandEndpoint(scopes, options, timeProvider, sectionProviders, panelProviders)
{
    protected override string ActionPath => AppTriggersViewModelData.CancelJobAction;

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        AppTriggersViewModel.CancelJobAsync(scope.Client, projectId, form, cancellationToken);
}

public sealed class AppTriggersFragmentEndpoint(
    DashboardTabScopes scopes,
    DashboardOptions options,
    TimeProvider timeProvider)
    : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Get($"/app/_/{AppsRoutes.Tab}/{AppTriggersViewModelData.FragmentAction}");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        var appName = DashboardUrls.Query(HttpContext, "app");
        var state = DashboardUrls.Query(HttpContext, "state");
        var cursor = DashboardUrls.Query(HttpContext, "cursor");
        var queue = DashboardUrls.Query(HttpContext, "queue");
        var deadCursor = DashboardUrls.Query(HttpContext, "deadCursor");
        var payload = DashboardUrls.Query(HttpContext, "payload");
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

                var model = await AppTriggersViewModel.LoadAsync(
                    scope.Client,
                    projectId,
                    scope.InitialProject,
                    appName.Trim(),
                    options.HostingEnabled && scope.User.Products.Apps,
                    state,
                    cursor,
                    queue,
                    deadCursor,
                    payload,
                    timeProvider,
                    cancellationToken: ct);
                await writer.PatchComponentAsync<AppTriggersView>(
                    DashboardResponses.Parameters((nameof(AppTriggersView.Model), model)),
                    $"#{AppTriggersViewModelData.SectionId}",
                    DatastarPatchMode.Outer,
                    ct);
                await DashboardResponses.TabLoadedAsync(writer, ct);
            })),
            cancellationToken);
    }
}
