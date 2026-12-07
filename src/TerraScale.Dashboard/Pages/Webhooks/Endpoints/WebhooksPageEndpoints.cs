using TerraScale.Dashboard.Pages.Webhooks.Models;
using TerraScale.Dashboard.Pages.Webhooks.ViewModels;
using TerraScale.Dashboard.Pages.Webhooks.Views;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Webhooks.Endpoints;

internal static class WebhooksRenderer
{
    public static DatastarResponse Fragment(WebhooksViewModel viewModel, DashboardTabScope scope, string? selectedId) =>
        DatastarResults.Stream((writer, cancellationToken) => RenderAsync(viewModel, writer, scope, selectedId, null, cancellationToken));

    public static async ValueTask RenderAsync(
        WebhooksViewModel viewModel,
        DatastarWriter writer,
        DashboardTabScope scope,
        string? selectedId,
        DashboardLiveEvent? trigger,
        CancellationToken cancellationToken)
    {
        if (scope.ProjectId is not { Length: > 0 } projectId)
        {
            await ConsoleActions.PatchNoProjectAsync(writer, scope.Tab, cancellationToken);
            return;
        }

        var model = await viewModel.LoadAsync(scope.Client, projectId, selectedId, trigger, cancellationToken);
        await DashboardResponses.PatchTabAsync<WebhooksTab>(writer, DashboardResponses.Parameters((nameof(WebhooksTab.Model), model)), cancellationToken);
    }
}

public sealed class WebhooksTabEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, WebhooksViewModel viewModel) : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Get("/app/_/tabs/webhooks");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken)
    {
        var query = HttpContext.Request.Query;
        var selected = WebhooksRequest.SelectedOf(HttpContext);
        return scopes.RespondAsync(
            HttpContext,
            WebhooksRoutes.Key,
            scope => ValueTask.FromResult(DatastarResults.Stream(async (writer, ct) =>
            {
                var rendered = live.RenderMark();
                await WebhooksRenderer.RenderAsync(viewModel, writer, scope, selected, null, ct);
                await DashboardResponses.RepointStreamAsync(writer, DashboardLiveFeed.WithRenderMark(DashboardTabs.StreamUrl(WebhooksRoutes.Key, scope.ProjectId, query), rendered), ct);
                await DashboardResponses.TabLoadedAsync(writer, ct);
            })),
            cancellationToken);
    }
}

public sealed class WebhooksStreamEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, WebhooksViewModel viewModel)
    : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Get("/app/_/stream/webhooks");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken) =>
        scopes.RespondStreamAsync(HttpContext, WebhooksRoutes.Key, scope =>
        {
            var selected = WebhooksRequest.SelectedOf(HttpContext);
            return ValueTask.FromResult(live.Stream(
                scope,
                (writer, trigger, ct) => WebhooksRenderer.RenderAsync(viewModel, writer, scope, selected, trigger, ct),
                WebhooksRoutes.Relevant,
                DashboardUrls.Query(HttpContext, DashboardLiveFeed.RenderedQuery)));
        }, cancellationToken);
}
