using TerraScale.Dashboard.Pages.Apps.Models;
using TerraScale.Dashboard.Pages.Apps.ViewModels;
using TerraScale.Dashboard.Pages.Apps.Views;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Apps.Endpoints;

public sealed class AppsTabEndpoint(
    DashboardTabScopes scopes,
    DashboardLiveFeed live,
    DashboardOptions options,
    TimeProvider timeProvider,
    IEnumerable<IAppSectionProvider> sectionProviders,
    IEnumerable<IAppListPanelProvider> panelProviders) : WorkspaceTabEndpoint(scopes, live)
{
    private readonly IReadOnlyList<IAppSectionProvider> _sectionProviders = [.. sectionProviders];
    private readonly IReadOnlyList<IAppListPanelProvider> _panelProviders = [.. panelProviders];

    protected override string TabKey => AppsRoutes.Tab;

    protected override ValueTask RenderAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken) =>
        RenderAppsAsync(writer, scope, view, options.HostingEnabled && scope.User.Products.Apps, timeProvider, _sectionProviders, _panelProviders, cancellationToken);

    internal static async ValueTask RenderAppsAsync(
        DatastarWriter writer,
        DashboardTabScope scope,
        WorkspaceView view,
        bool hostingEnabled,
        TimeProvider timeProvider,
        IReadOnlyList<IAppSectionProvider> sectionProviders,
        IReadOnlyList<IAppListPanelProvider> panelProviders,
        CancellationToken cancellationToken)
    {
        if (scope.ProjectId is not { Length: > 0 })
        {
            await ConsoleActions.PatchNoProjectAsync(writer, scope.Tab, cancellationToken);
            return;
        }

        switch (await AppsViewModel.LoadPageAsync(scope, view, hostingEnabled, timeProvider, sectionProviders, panelProviders, cancellationToken))
        {
            case AppsTabModel list:
                await DashboardResponses.PatchTabAsync<AppsTab>(writer, DashboardResponses.Parameters((nameof(AppsTab.Model), list)), cancellationToken);
                break;
            case AppShellModel shell:
                await DashboardResponses.PatchTabAsync<AppShell>(writer, DashboardResponses.Parameters((nameof(AppShell.Model), shell)), cancellationToken);
                break;
        }
    }
}

public abstract class AppsCommandEndpoint(
    DashboardTabScopes scopes,
    DashboardOptions options,
    TimeProvider timeProvider,
    IEnumerable<IAppSectionProvider> sectionProviders,
    IEnumerable<IAppListPanelProvider> panelProviders) : ConsoleCommandEndpoint(scopes)
{
    private readonly IReadOnlyList<IAppSectionProvider> _sectionProviders = [.. sectionProviders];
    private readonly IReadOnlyList<IAppListPanelProvider> _panelProviders = [.. panelProviders];

    protected TimeProvider Clock => timeProvider;

    protected override string TabKey => AppsRoutes.Tab;

    protected override ValueTask RenderTabAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken) =>
        AppsTabEndpoint.RenderAppsAsync(writer, scope, view, options.HostingEnabled && scope.User.Products.Apps, timeProvider, _sectionProviders, _panelProviders, cancellationToken);
}

public sealed class RollbackAppActionEndpoint(
    DashboardTabScopes scopes,
    DashboardOptions options,
    TimeProvider timeProvider,
    IEnumerable<IAppSectionProvider> sectionProviders,
    IEnumerable<IAppListPanelProvider> panelProviders) : AppsCommandEndpoint(scopes, options, timeProvider, sectionProviders, panelProviders)
{
    protected override string ActionPath => AppsRoutes.RollbackAction;

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        AppReleasesViewModel.RollbackAsync(scope.Client, projectId, form, cancellationToken);
}

public sealed class PromotePreviewActionEndpoint(
    DashboardTabScopes scopes,
    DashboardOptions options,
    TimeProvider timeProvider,
    IEnumerable<IAppSectionProvider> sectionProviders,
    IEnumerable<IAppListPanelProvider> panelProviders) : AppsCommandEndpoint(scopes, options, timeProvider, sectionProviders, panelProviders)
{
    protected override string ActionPath => AppsRoutes.PreviewPromoteAction;

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        AppReleasesViewModel.PromotePreviewAsync(scope.Client, projectId, form, cancellationToken);
}

public sealed class DeletePreviewActionEndpoint(
    DashboardTabScopes scopes,
    DashboardOptions options,
    TimeProvider timeProvider,
    IEnumerable<IAppSectionProvider> sectionProviders,
    IEnumerable<IAppListPanelProvider> panelProviders) : AppsCommandEndpoint(scopes, options, timeProvider, sectionProviders, panelProviders)
{
    protected override string ActionPath => AppsRoutes.PreviewDeleteAction;

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        AppReleasesViewModel.DeletePreviewAsync(scope.Client, projectId, form, cancellationToken);
}

public sealed class StartRolloutActionEndpoint(
    DashboardTabScopes scopes,
    DashboardOptions options,
    TimeProvider timeProvider,
    IEnumerable<IAppSectionProvider> sectionProviders,
    IEnumerable<IAppListPanelProvider> panelProviders) : AppsCommandEndpoint(scopes, options, timeProvider, sectionProviders, panelProviders)
{
    protected override string ActionPath => AppsRoutes.RolloutStartAction;

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        AppReleasesViewModel.StartRolloutAsync(scope.Client, projectId, form, cancellationToken);
}

public sealed class UpdateRolloutActionEndpoint(
    DashboardTabScopes scopes,
    DashboardOptions options,
    TimeProvider timeProvider,
    IEnumerable<IAppSectionProvider> sectionProviders,
    IEnumerable<IAppListPanelProvider> panelProviders) : AppsCommandEndpoint(scopes, options, timeProvider, sectionProviders, panelProviders)
{
    protected override string ActionPath => AppsRoutes.RolloutUpdateAction;

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        AppReleasesViewModel.UpdateRolloutAsync(scope.Client, projectId, form, cancellationToken);
}

public sealed class FinishRolloutActionEndpoint(
    DashboardTabScopes scopes,
    DashboardOptions options,
    TimeProvider timeProvider,
    IEnumerable<IAppSectionProvider> sectionProviders,
    IEnumerable<IAppListPanelProvider> panelProviders) : AppsCommandEndpoint(scopes, options, timeProvider, sectionProviders, panelProviders)
{
    protected override string ActionPath => AppsRoutes.RolloutFinishAction;

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        AppReleasesViewModel.FinishRolloutAsync(scope.Client, projectId, form, cancellationToken);
}

public sealed class AbortRolloutActionEndpoint(
    DashboardTabScopes scopes,
    DashboardOptions options,
    TimeProvider timeProvider,
    IEnumerable<IAppSectionProvider> sectionProviders,
    IEnumerable<IAppListPanelProvider> panelProviders) : AppsCommandEndpoint(scopes, options, timeProvider, sectionProviders, panelProviders)
{
    protected override string ActionPath => AppsRoutes.RolloutAbortAction;

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        AppReleasesViewModel.AbortRolloutAsync(scope.Client, projectId, form, cancellationToken);
}

public sealed class SetAutoRollbackActionEndpoint(
    DashboardTabScopes scopes,
    DashboardOptions options,
    TimeProvider timeProvider,
    IEnumerable<IAppSectionProvider> sectionProviders,
    IEnumerable<IAppListPanelProvider> panelProviders) : AppsCommandEndpoint(scopes, options, timeProvider, sectionProviders, panelProviders)
{
    protected override string ActionPath => AppsRoutes.AutoRollbackSetAction;

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        AppReleasesViewModel.SetAutoRollbackAsync(scope.Client, projectId, form, cancellationToken);
}

public sealed class DisableAutoRollbackActionEndpoint(
    DashboardTabScopes scopes,
    DashboardOptions options,
    TimeProvider timeProvider,
    IEnumerable<IAppSectionProvider> sectionProviders,
    IEnumerable<IAppListPanelProvider> panelProviders) : AppsCommandEndpoint(scopes, options, timeProvider, sectionProviders, panelProviders)
{
    protected override string ActionPath => AppsRoutes.AutoRollbackDisableAction;

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        AppReleasesViewModel.DisableAutoRollbackAsync(scope.Client, projectId, form, cancellationToken);
}

public sealed class SetAppPinActionEndpoint(
    DashboardTabScopes scopes,
    DashboardOptions options,
    TimeProvider timeProvider,
    IEnumerable<IAppSectionProvider> sectionProviders,
    IEnumerable<IAppListPanelProvider> panelProviders) : AppsCommandEndpoint(scopes, options, timeProvider, sectionProviders, panelProviders)
{
    protected override string ActionPath => AppsRoutes.PinSetAction;

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        AppReleasesViewModel.SetPinAsync(scope.Client, projectId, form, cancellationToken);
}

public sealed class DeleteAppPinActionEndpoint(
    DashboardTabScopes scopes,
    DashboardOptions options,
    TimeProvider timeProvider,
    IEnumerable<IAppSectionProvider> sectionProviders,
    IEnumerable<IAppListPanelProvider> panelProviders) : AppsCommandEndpoint(scopes, options, timeProvider, sectionProviders, panelProviders)
{
    protected override string ActionPath => AppsRoutes.PinDeleteAction;

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        AppReleasesViewModel.DeletePinAsync(scope.Client, projectId, form, cancellationToken);
}

public sealed class DeleteAppActionEndpoint(
    DashboardTabScopes scopes,
    DashboardOptions options,
    TimeProvider timeProvider,
    IEnumerable<IAppSectionProvider> sectionProviders,
    IEnumerable<IAppListPanelProvider> panelProviders) : AppsCommandEndpoint(scopes, options, timeProvider, sectionProviders, panelProviders)
{
    protected override string ActionPath => AppsRoutes.DeleteAction;

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        AppsViewModel.DeleteAsync(scope.Client, projectId, form, cancellationToken);

    protected override async ValueTask RenderTabAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken)
    {
        await writer.ExecuteScriptAsync("document.querySelectorAll('dialog.confirm-dialog[open]').forEach(d => d.close());", autoRemove: true, cancellationToken);
        await base.RenderTabAsync(writer, scope, view, cancellationToken);
    }
}
