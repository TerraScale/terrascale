using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Shell;

public sealed class TabStreamFallbackEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, TimeProvider timeProvider)
    : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Get("/app/_/stream/{tab}");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken) =>
        scopes.RespondAsync(HttpContext, DashboardUrls.Route(HttpContext, "tab"), scope => ValueTask.FromResult(
            live.Stream(scope.ProjectId, (writer, trigger, ct) => DashboardResponses.PatchTabAsync<TabPending>(
                writer,
                TabPendingParameters.For(scope, timeProvider.GetUtcNow(), trigger),
                ct), static live => live.Kind != DashboardLiveKinds.MetricsFlushed)), cancellationToken);
}
