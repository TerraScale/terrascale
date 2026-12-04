using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Shell;

public sealed class TabFallbackEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Get("/app/_/tabs/{tab}");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken) =>
        scopes.RespondAsync(HttpContext, DashboardUrls.Route(HttpContext, "tab"), scope => ValueTask.FromResult(
            DatastarResults.Stream((writer, ct) => DashboardResponses.PatchTabAsync<TabPending>(
                writer,
                TabPendingParameters.For(scope, timeProvider.GetUtcNow(), null),
                ct))), cancellationToken);
}
