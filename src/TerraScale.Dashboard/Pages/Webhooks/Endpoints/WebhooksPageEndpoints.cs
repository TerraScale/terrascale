using TerraScale.Dashboard.Pages.Webhooks.Models;
using TerraScale.Dashboard.Pages.Webhooks.ViewModels;
using TerraScale.Dashboard.Pages.Webhooks.Views;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Webhooks.Endpoints;

internal static class WebhooksRenderer
{
    public static async ValueTask RenderAsync(
        WebhooksViewModel viewModel,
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

        var model = await viewModel.LoadAsync(scope.Client, projectId, WebhooksRoutes.SelectedOf(view), WebhooksRoutes.BeforeOf(view), WebhooksRoutes.DatabaseOf(view), WebhooksRoutes.TenantOf(view), trigger, cancellationToken);
        await scope.PatchTabAsync<WebhooksTab>(writer, DashboardResponses.Parameters((nameof(WebhooksTab.Model), model)), cancellationToken);
    }
}

public sealed class WebhooksTabEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, WebhooksViewModel viewModel) : WorkspaceTabEndpoint(scopes, live)
{
    protected override string TabKey => WebhooksRoutes.Key;

    protected override ValueTask RenderAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken) =>
        WebhooksRenderer.RenderAsync(viewModel, writer, scope, view, null, cancellationToken);
}

public sealed class WebhooksStreamEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, WebhooksViewModel viewModel) : WorkspaceStreamEndpoint(scopes, live)
{
    protected override string TabKey => WebhooksRoutes.Key;

    protected override bool Accepts(DashboardLiveEvent live, WorkspaceView view) => WebhooksRoutes.Relevant(live);

    protected override ValueTask RenderAsync(
        DatastarWriter writer,
        DashboardTabScope scope,
        WorkspaceView view,
        DashboardLiveEvent? trigger,
        CancellationToken cancellationToken) =>
        WebhooksRenderer.RenderAsync(viewModel, writer, scope, view, trigger, cancellationToken);
}
