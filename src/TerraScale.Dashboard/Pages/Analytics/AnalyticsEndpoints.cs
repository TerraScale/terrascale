using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Analytics;

public sealed class AnalyticsTabEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Get("/app/_/tabs/analytics");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken) =>
        scopes.RespondAsync(HttpContext, AnalyticsView.Key, scope =>
        {
            AnalyticsView.Remember(HttpContext, scope);
            return ValueTask.FromResult(AnalyticsView.Fragment(scope, timeProvider.GetUtcNow()));
        }, cancellationToken);
}

public sealed class AnalyticsStreamEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, TimeProvider timeProvider)
    : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Get("/app/_/stream/analytics");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken) =>
        scopes.RespondAsync(HttpContext, AnalyticsView.Key, scope =>
        {
            AnalyticsView.Remember(HttpContext, scope);
            return ValueTask.FromResult(live.Stream(
                scope.ProjectId,
                (writer, trigger, ct) => AnalyticsView.RenderAsync(writer, scope, trigger, timeProvider.GetUtcNow(), ct),
                AnalyticsView.Relevant));
        }, cancellationToken);
}
