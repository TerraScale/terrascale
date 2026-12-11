using TerraScale.Dashboard.Pages.Auth.Models;
using TerraScale.Dashboard.Pages.Auth.ViewModels;
using TerraScale.Dashboard.Pages.Auth.Views;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Auth.Endpoints;

public sealed class FeatureGatesTabEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live) : WorkspaceTabEndpoint(scopes, live)
{
    protected override string TabKey => FeatureGatesModel.Tab;

    protected override ValueTask RenderAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken) =>
        RenderGatesAsync(writer, scope, view, cancellationToken);

    internal static async ValueTask RenderGatesAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken)
    {
        if (scope.ProjectId is not { Length: > 0 } projectId)
        {
            await ConsoleActions.PatchNoProjectAsync(writer, scope.Tab, cancellationToken);
            return;
        }

        var model = await FeatureGatesViewModel.LoadAsync(scope.Client, projectId, view[FeatureGatesModel.Selection], cancellationToken);
        await DashboardResponses.PatchTabAsync<FeatureGatesTab>(writer, DashboardResponses.Parameters((nameof(FeatureGatesTab.Model), model)), cancellationToken);
    }
}

public sealed class ChangeFeatureGateEndpoint(DashboardTabScopes scopes) : ConsoleCommandEndpoint(scopes)
{
    protected override string TabKey => FeatureGatesModel.Tab;

    protected override string ActionPath => FeatureGatesModel.Action;

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        FeatureGatesViewModel.ChangeAsync(scope.Client, projectId, form, cancellationToken);

    protected override ValueTask RenderTabAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken) =>
        FeatureGatesTabEndpoint.RenderGatesAsync(writer, scope, view, cancellationToken);
}
