using TerraScale.Dashboard.Pages.Health.Models;
using TerraScale.Dashboard.Pages.Health.ViewModels;
using TerraScale.Dashboard.Pages.Health.Views;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Health.Endpoints;

internal static class HealthRenderer
{
    public static DatastarResponse Fragment(HealthViewModel viewModel, DashboardTabScope scope) =>
        DatastarResults.Stream((writer, cancellationToken) => RenderAsync(viewModel, writer, scope, cancellationToken));

    public static async ValueTask RenderAsync(
        HealthViewModel viewModel,
        DatastarWriter writer,
        DashboardTabScope scope,
        CancellationToken cancellationToken)
    {
        var model = await viewModel.LoadAsync(scope.Client, cancellationToken);
        await DashboardResponses.PatchTabAsync<HealthTab>(writer, DashboardResponses.Parameters((nameof(HealthTab.Model), model)), cancellationToken);
    }
}

public sealed class HealthTabEndpoint(DashboardTabScopes scopes, HealthViewModel viewModel) : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Get("/app/_/tabs/health");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken) =>
        scopes.RespondAsync(
            HttpContext,
            HealthRoutes.Key,
            scope => ValueTask.FromResult(HealthRenderer.Fragment(viewModel, scope)),
            cancellationToken);
}

public sealed class HealthStreamEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, HealthViewModel viewModel)
    : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Get("/app/_/stream/health");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken) =>
        scopes.RespondStreamAsync(HttpContext, HealthRoutes.Key, scope => ValueTask.FromResult(live.Periodic(
            HealthRoutes.Interval,
            (writer, _, ct) => HealthRenderer.RenderAsync(viewModel, writer, scope, ct))), cancellationToken);
}
