using TerraScale.Dashboard.Pages.Keys.Models;
using TerraScale.Dashboard.Pages.Keys.ViewModels;
using TerraScale.Dashboard.Pages.Keys.Views;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Keys.Endpoints;

internal static class KeysRenderer
{
    public static async ValueTask RenderAsync(
        KeysViewModel viewModel,
        DatastarWriter writer,
        DashboardTabScope scope,
        WorkspaceView view,
        DashboardLiveEvent? trigger,
        CancellationToken cancellationToken)
    {
        if (scope.ProjectId is not { Length: > 0 } projectId)
        {
            await ConsoleActions.PatchNoProjectAsync(writer, scope.Tab, cancellationToken);
            return;
        }

        var model = await viewModel.LoadAsync(scope.Client, projectId, trigger, cancellationToken);
        await scope.PatchTabAsync<KeysTab>(
            writer,
            DashboardResponses.Parameters((nameof(KeysTab.Model), model), (nameof(KeysTab.OAuth), view["section"] == "oauth")),
            cancellationToken);
    }
}

public sealed class KeysTabEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, KeysViewModel viewModel) : WorkspaceTabEndpoint(scopes, live)
{
    protected override string TabKey => KeysRoutes.Key;

    protected override ValueTask RenderAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken) =>
        KeysRenderer.RenderAsync(viewModel, writer, scope, view, null, cancellationToken);
}

public sealed class KeysStreamEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, KeysViewModel viewModel) : WorkspaceStreamEndpoint(scopes, live)
{
    protected override string TabKey => KeysRoutes.Key;

    protected override bool Accepts(DashboardLiveEvent live, WorkspaceView view) => KeysRoutes.Relevant(live);

    protected override ValueTask RenderAsync(
        DatastarWriter writer,
        DashboardTabScope scope,
        WorkspaceView view,
        DashboardLiveEvent? trigger,
        CancellationToken cancellationToken) =>
        KeysRenderer.RenderAsync(viewModel, writer, scope, view, trigger, cancellationToken);
}
