using TerraScale.Dashboard.Pages.Apps.Models;
using TerraScale.Dashboard.Pages.Apps.ViewModels;
using TerraScale.Dashboard.Pages.Apps.Views;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Apps.Endpoints;

public sealed class AppsTabEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, DashboardOptions options) : WorkspaceTabEndpoint(scopes, live)
{
    protected override string TabKey => AppsTabModel.Tab;

    protected override ValueTask RenderAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken) =>
        RenderAppsAsync(writer, scope, options.HostingEnabled, cancellationToken);

    internal static async ValueTask RenderAppsAsync(DatastarWriter writer, DashboardTabScope scope, bool hostingEnabled, CancellationToken cancellationToken)
    {
        if (scope.ProjectId is not { Length: > 0 } projectId)
        {
            await ConsoleActions.PatchNoProjectAsync(writer, scope.Tab, cancellationToken);
            return;
        }

        var model = await AppsViewModel.LoadAsync(scope.Client, projectId, scope.InitialProject, hostingEnabled, cancellationToken);
        await DashboardResponses.PatchTabAsync<AppsTab>(writer, DashboardResponses.Parameters((nameof(AppsTab.Model), model)), cancellationToken);
    }
}

public sealed class RollbackAppActionEndpoint(DashboardTabScopes scopes, DashboardOptions options) : ConsoleCommandEndpoint(scopes)
{
    protected override string TabKey => AppsTabModel.Tab;

    protected override string ActionPath => AppsTabModel.Rollback;

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        AppsViewModel.RollbackAsync(scope.Client, projectId, form, cancellationToken);

    protected override ValueTask RenderTabAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken) =>
        AppsTabEndpoint.RenderAppsAsync(writer, scope, options.HostingEnabled, cancellationToken);
}

public sealed class DeployAppActionEndpoint(DashboardTabScopes scopes, DashboardOptions options) : ConsoleCommandEndpoint(scopes)
{
    protected override string TabKey => AppsTabModel.Tab;

    protected override string ActionPath => AppsTabModel.Deploy;

    protected override async ValueTask<ConsoleCommandOutcome> CommandAsync(
        DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken)
    {
        var file = HttpContext.Request.HasFormContentType
            ? (await HttpContext.Request.ReadFormAsync(cancellationToken)).Files.GetFile("component")
            : null;
        return await AppsViewModel.DeployAsync(scope.Client, projectId, form, file, cancellationToken);
    }

    protected override ValueTask RenderTabAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken) =>
        AppsTabEndpoint.RenderAppsAsync(writer, scope, options.HostingEnabled, cancellationToken);
}

public sealed class DeleteAppActionEndpoint(DashboardTabScopes scopes, DashboardOptions options) : ConsoleCommandEndpoint(scopes)
{
    protected override string TabKey => AppsTabModel.Tab;

    protected override string ActionPath => AppsTabModel.Delete;

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        AppsViewModel.DeleteAsync(scope.Client, projectId, form, cancellationToken);

    protected override async ValueTask RenderTabAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken)
    {
        await writer.ExecuteScriptAsync("document.querySelectorAll('dialog.confirm-dialog[open]').forEach(d => d.close());", autoRemove: true, cancellationToken);
        await AppsTabEndpoint.RenderAppsAsync(writer, scope, options.HostingEnabled, cancellationToken);
    }
}
