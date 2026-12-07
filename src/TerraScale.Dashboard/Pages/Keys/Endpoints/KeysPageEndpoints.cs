using TerraScale.Dashboard.Pages.Keys.Models;
using TerraScale.Dashboard.Pages.Keys.ViewModels;
using TerraScale.Dashboard.Pages.Keys.Views;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Keys.Endpoints;

internal static class KeysRenderer
{
    public static DatastarResponse Fragment(KeysViewModel viewModel, DashboardTabScope scope) =>
        DatastarResults.Stream((writer, cancellationToken) => RenderAsync(viewModel, writer, scope, null, cancellationToken));

    public static async ValueTask RenderAsync(
        KeysViewModel viewModel,
        DatastarWriter writer,
        DashboardTabScope scope,
        DashboardLiveEvent? trigger,
        CancellationToken cancellationToken)
    {
        if (scope.ProjectId is not { Length: > 0 } projectId)
        {
            await ConsoleActions.PatchNoProjectAsync(writer, scope.Tab, cancellationToken);
            return;
        }

        var model = await viewModel.LoadAsync(scope.Client, projectId, trigger, cancellationToken);
        await DashboardResponses.PatchTabAsync<KeysTab>(writer, DashboardResponses.Parameters((nameof(KeysTab.Model), model)), cancellationToken);
    }
}

public sealed class KeysTabEndpoint(DashboardTabScopes scopes, KeysViewModel viewModel) : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Get("/app/_/tabs/keys");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken) =>
        scopes.RespondAsync(HttpContext, KeysRoutes.Key, scope => ValueTask.FromResult(KeysRenderer.Fragment(viewModel, scope)), cancellationToken);
}

public sealed class KeysStreamEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, KeysViewModel viewModel)
    : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Get("/app/_/stream/keys");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken) =>
        scopes.RespondStreamAsync(
            HttpContext,
            KeysRoutes.Key,
            scope => ValueTask.FromResult(live.Stream(
                scope,
                (writer, trigger, ct) => KeysRenderer.RenderAsync(viewModel, writer, scope, trigger, ct),
                KeysRoutes.Relevant)),
            cancellationToken);
}
