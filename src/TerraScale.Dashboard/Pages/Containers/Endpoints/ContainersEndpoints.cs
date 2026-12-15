using TerraScale.Dashboard.Pages.Containers.Models;
using TerraScale.Dashboard.Pages.Containers.ViewModels;
using TerraScale.Dashboard.Pages.Containers.Views;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Containers.Endpoints;

public sealed class ContainersTabEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live) : WorkspaceTabEndpoint(scopes, live)
{
    protected override string TabKey => ContainersTabModel.Tab;

    protected override ValueTask RenderAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken) =>
        RenderContainersAsync(writer, scope, cancellationToken);

    internal static async ValueTask RenderContainersAsync(DatastarWriter writer, DashboardTabScope scope, CancellationToken cancellationToken)
    {
        if (scope.ProjectId is not { Length: > 0 } projectId)
        {
            await ConsoleActions.PatchNoProjectAsync(writer, scope.Tab, cancellationToken);
            return;
        }

        var model = await ContainersViewModel.LoadAsync(scope.Client, projectId, scope.InitialProject, cancellationToken);
        await DashboardResponses.PatchTabAsync<ContainersTab>(writer, DashboardResponses.Parameters((nameof(ContainersTab.Model), model)), cancellationToken);
    }
}

public sealed class DeployContainerActionEndpoint(DashboardTabScopes scopes) : ConsoleCommandEndpoint(scopes)
{
    protected override string TabKey => ContainersTabModel.Tab;

    protected override string ActionPath => ContainersTabModel.Deploy;

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        ContainersViewModel.DeployAsync(scope.Client, projectId, form, cancellationToken);

    protected override ValueTask RenderTabAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken) =>
        ContainersTabEndpoint.RenderContainersAsync(writer, scope, cancellationToken);
}

public sealed class RollbackContainerActionEndpoint(DashboardTabScopes scopes) : ConsoleCommandEndpoint(scopes)
{
    protected override string TabKey => ContainersTabModel.Tab;

    protected override string ActionPath => ContainersTabModel.Rollback;

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        ContainersViewModel.RollbackAsync(scope.Client, projectId, form, cancellationToken);

    protected override ValueTask RenderTabAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken) =>
        ContainersTabEndpoint.RenderContainersAsync(writer, scope, cancellationToken);
}
