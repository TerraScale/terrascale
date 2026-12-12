using TerraScale.Dashboard.Pages.Apps.Models;
using TerraScale.Dashboard.Pages.Apps.ViewModels;
using TerraScale.Dashboard.Pages.Apps.Views;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Apps.Endpoints;

public sealed class AppsTabEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live) : WorkspaceTabEndpoint(scopes, live)
{
    protected override string TabKey => AppsTabModel.Tab;

    protected override ValueTask RenderAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken) =>
        RenderAppsAsync(writer, scope, cancellationToken);

    internal static async ValueTask RenderStacksAsync(DatastarWriter writer, DashboardTabScope scope, CancellationToken cancellationToken)
    {
        if (scope.ProjectId is not { Length: > 0 } projectId)
        {
            await ConsoleActions.PatchNoProjectAsync(writer, scope.Tab, cancellationToken);
            return;
        }

        var model = await AppsViewModel.LoadStacksAsync(scope.Client, projectId, cancellationToken);
        await writer.PatchComponentAsync<StacksPanel>(DashboardResponses.Parameters((nameof(StacksPanel.Model), model)),
            "#" + model.PanelId, DatastarPatchMode.Outer, cancellationToken);
        await writer.PatchComponentAsync<StacksTabCount>(DashboardResponses.Parameters((nameof(StacksTabCount.Model), model)),
            "#" + model.CountId, DatastarPatchMode.Outer, cancellationToken);
    }

    internal static async ValueTask RenderAppsAsync(DatastarWriter writer, DashboardTabScope scope, CancellationToken cancellationToken)
    {
        if (scope.ProjectId is not { Length: > 0 } projectId)
        {
            await ConsoleActions.PatchNoProjectAsync(writer, scope.Tab, cancellationToken);
            return;
        }

        var model = await AppsViewModel.LoadAsync(scope.Client, projectId, cancellationToken);
        await DashboardResponses.PatchTabAsync<AppsTab>(writer, DashboardResponses.Parameters((nameof(AppsTab.Model), model)), cancellationToken);
    }
}

public sealed class StacksPanelEndpoint(DashboardTabScopes scopes) : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Get(AppsTabModel.StacksRoute);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        return scopes.RespondAsync(
            HttpContext,
            AppsTabModel.Tab,
            scope => ValueTask.FromResult(DatastarResults.Stream((writer, ct) => AppsTabEndpoint.RenderStacksAsync(writer, scope, ct))),
            cancellationToken);
    }
}

public sealed class RollbackStackActionEndpoint(DashboardTabScopes scopes) : ConsoleCommandEndpoint(scopes)
{
    protected override string TabKey => AppsTabModel.Tab;

    protected override string ActionPath => AppsTabModel.StackRollback;

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        AppsViewModel.RollbackStackAsync(scope.Client, projectId, form, cancellationToken);

    protected override ValueTask RenderTabAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken) =>
        AppsTabEndpoint.RenderStacksAsync(writer, scope, cancellationToken);
}

public sealed class RollbackAppActionEndpoint(DashboardTabScopes scopes) : ConsoleCommandEndpoint(scopes)
{
    protected override string TabKey => AppsTabModel.Tab;

    protected override string ActionPath => AppsTabModel.Rollback;

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        AppsViewModel.RollbackAsync(scope.Client, projectId, form, cancellationToken);

    protected override ValueTask RenderTabAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken) =>
        AppsTabEndpoint.RenderAppsAsync(writer, scope, cancellationToken);
}

public sealed class DeployAppActionEndpoint(DashboardTabScopes scopes) : ConsoleCommandEndpoint(scopes)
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
        AppsTabEndpoint.RenderAppsAsync(writer, scope, cancellationToken);
}
