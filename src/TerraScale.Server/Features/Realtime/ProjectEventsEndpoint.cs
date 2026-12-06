using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Realtime;

public readonly union ProjectEventsResult(
    RealtimeEventFeed,
    ApiBadRequest,
    ApiUnauthorized,
    ApiForbidden,
    ApiNotFound,
    ApiServiceUnavailable,
    ApiInternalError);

public sealed class ProjectEventsEndpoint(
    RequestAuth auth,
    DocumentEngine engine,
    TimeProvider timeProvider,
    ChangeStreamHub? hub = null) : EndpointWithoutRequest<ProjectEventsResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/events");
        AuthenticateInHandler();
        Tags("Realtime");
        ProducesSse();
    }

    public override async ValueTask<ProjectEventsResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (hub is null)
        {
            return DatabaseAccessResults.FeatureUnavailable("Realtime");
        }

        return RealtimeEndpointSupport.ParseFilter(HttpContext) switch
        {
            ApiBadRequest invalid => invalid,
            RealtimeStreamFilter filter => await AuthorizeAsync(hub, filter, cancellationToken),
        };
    }

    private async ValueTask<ProjectEventsResult> AuthorizeAsync(ChangeStreamHub changes, RealtimeStreamFilter filter, CancellationToken cancellationToken)
    {
        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => DatabaseAccessResults.From(denied) switch
            {
                ApiUnauthorized unauthorized => unauthorized,
                ApiForbidden forbidden => forbidden,
                ApiNotFound notFound => notFound,
                ApiInternalError error => error,
            },
            AuthorizedProjectAccess project => await OpenAsync(changes, project.Project.Id, filter, cancellationToken),
        };
    }

    private async ValueTask<ProjectEventsResult> OpenAsync(ChangeStreamHub changes, string projectId, RealtimeStreamFilter filter, CancellationToken cancellationToken)
    {
        var identity = await RealtimeEndpointSupport.IdentifyAsync(auth, HttpContext, projectId, null, cancellationToken);
        return changes.SubscribeProject(projectId, identity) switch
        {
            RealtimeCapacityExceeded full => RealtimeEndpointSupport.CapacityExceeded(full),
            RealtimeSubscription subscription => Stream(changes, subscription, projectId, filter),
        };
    }

    private RealtimeEventFeed Stream(ChangeStreamHub changes, RealtimeSubscription subscription, string projectId, RealtimeStreamFilter filter)
    {
        HttpContext.Response.RegisterForDispose(subscription);
        var context = HttpContext;
        var session = new RealtimeStreamSession(
            engine,
            changes,
            subscription,
            new RealtimeStreamScope(null, null, filter),
            null,
            ct => ReauthorizeAsync(context, projectId, ct),
            timeProvider);
        return new RealtimeEventFeed(session.RunAsync);
    }

    private async ValueTask<bool> ReauthorizeAsync(HttpContext context, string projectId, CancellationToken cancellationToken)
    {
        RequestAuth.InvalidateCallerCache(context);
        var access = await auth.AuthorizeProjectAsync(context, projectId, cancellationToken);
        return access switch
        {
            AuthorizedProjectAccess => true,
            AccessDenied denied => RealtimeEndpointSupport.StillAuthorized(denied),
        };
    }
}
