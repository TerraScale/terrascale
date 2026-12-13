using TerraScale.Dashboard.Pages.Health.Models;
using TerraScale.Dashboard.Pages.Health.Views;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Health.Endpoints;

internal static class HealthRenderer
{
    public static async ValueTask RenderAsync(TimeProvider clock, DatastarWriter writer, DashboardTabScope scope, CancellationToken cancellationToken)
    {
        var model = await HealthSnapshot.CaptureAsync(scope.Client, clock, cancellationToken);
        await DashboardResponses.PatchTabAsync<HealthTab>(writer, DashboardResponses.Parameters((nameof(HealthTab.Model), model)), cancellationToken);
    }
}

public sealed class HealthTabEndpoint(DashboardTabScopes scopes, TimeProvider clock) : EndpointWithoutRequest<DatastarResponse>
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
            scope => ValueTask.FromResult(DatastarResults.Stream((writer, ct) => HealthRenderer.RenderAsync(clock, writer, scope, ct))),
            cancellationToken);
}

public sealed class HealthStreamEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, TimeProvider clock)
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
        scopes.RespondStreamAsync(HttpContext, HealthRoutes.Key, scope =>
            ValueTask.FromResult(live.Periodic(HealthRoutes.Interval, (writer, _, ct) => HealthRenderer.RenderAsync(clock, writer, scope, ct))), cancellationToken);
}
