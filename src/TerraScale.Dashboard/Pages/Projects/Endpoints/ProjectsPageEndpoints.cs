using TerraScale.Dashboard.Pages.Projects.Models;
using TerraScale.Dashboard.Pages.Projects.ViewModels;
using TerraScale.Dashboard.Pages.Projects.Views;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Projects.Endpoints;

internal static class ProjectsRenderer
{
    public static async ValueTask RenderAsync(
        ProjectsViewModel viewModel,
        DatastarWriter writer,
        DashboardTabScope scope,
        DashboardLiveEvent? trigger,
        DashboardError? actionError,
        CancellationToken cancellationToken)
    {
        var model = await viewModel.LoadAsync(scope.Client, scope.ProjectId, trigger, actionError, cancellationToken);
        await scope.PatchTabAsync<ProjectsTab>(
            writer,
            DashboardResponses.Parameters((nameof(ProjectsTab.Model), model)),
            cancellationToken);
    }

    public static WorkspaceRender For(ProjectsViewModel viewModel, DashboardTabScope scope) =>
        (writer, error, cancellationToken) => RenderAsync(viewModel, writer, scope, null, error, cancellationToken);

    public static ValueTask PatchSeedReportAsync(DatastarWriter writer, StarterSeedReport report, string projectId, CancellationToken cancellationToken) =>
        writer.PatchComponentAsync<SeedReportModal>(
            DashboardResponses.Parameters((nameof(SeedReportModal.Report), report), (nameof(SeedReportModal.ProjectId), projectId)),
            DashboardTabs.ModalSelector,
            DatastarPatchMode.Inner,
            cancellationToken);
}

public sealed class ProjectsTabEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, ProjectsViewModel viewModel) : WorkspaceTabEndpoint(scopes, live)
{
    protected override string TabKey => ProjectsRoutes.Key;

    protected override ValueTask RenderAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken) =>
        ProjectsRenderer.RenderAsync(viewModel, writer, scope, null, null, cancellationToken);
}

public sealed class ProjectsStreamEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, ProjectsViewModel viewModel)
    : WorkspaceStreamEndpoint(scopes, live)
{
    protected override string TabKey => ProjectsRoutes.Key;

    protected override bool Accepts(DashboardLiveEvent live, WorkspaceView view) =>
        ProjectsRoutes.Relevant(live);

    protected override ValueTask RenderAsync(
        DatastarWriter writer,
        DashboardTabScope scope,
        WorkspaceView view,
        DashboardLiveEvent? trigger,
        CancellationToken cancellationToken) =>
        ProjectsRenderer.RenderAsync(viewModel, writer, scope, trigger, null, cancellationToken);
}

public sealed class ConnectTabEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live) : WorkspaceTabEndpoint(scopes, live)
{
    protected override string TabKey => "connect";

    protected override async ValueTask RenderAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken)
    {
        if (scope.ProjectId is not { Length: > 0 } projectId)
        {
            await ConsoleActions.PatchNoProjectAsync(writer, scope.Tab, cancellationToken);
            return;
        }

        var outcome = await scope.Client.Projects.GetProjectAsync(projectId, cancellationToken);
        await (outcome switch
        {
            ProjectInfo project => DashboardResponses.PatchTabAsync<ConnectTab>(
                writer, DashboardResponses.Parameters((nameof(ConnectTab.Project), project)), cancellationToken),
            ApiFailure failure => DashboardResponses.TabFailedAsync(
                writer, DashboardErrorMapper.Map(failure), DashboardTabs.PageUrl(TabKey, projectId), false, cancellationToken),
        });
    }
}
