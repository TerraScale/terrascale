using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Health;

public sealed class HealthTabEndpoint(DashboardTabScopes scopes, DashboardOptions options, TimeProvider timeProvider) : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Get("/app/_/tabs/health");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken) =>
        scopes.RespondAsync(HttpContext, HealthView.Key, scope => ValueTask.FromResult(HealthView.Fragment(scope, options, timeProvider.GetUtcNow())), cancellationToken);
}

public sealed class HealthStreamEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, DashboardOptions options, TimeProvider timeProvider)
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
        scopes.RespondStreamAsync(HttpContext, HealthView.Key, scope => ValueTask.FromResult(live.Periodic(
            HealthView.Interval,
            (writer, _, ct) => HealthView.RenderAsync(writer, scope, options, timeProvider.GetUtcNow(), ct))), cancellationToken);
}
