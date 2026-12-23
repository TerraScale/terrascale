using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Live;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Realtime;

public readonly union ProjectEventsResult(
    RealtimeEventFeed,
    ApiBadRequest,
    ApiUnauthorized,
    ApiForbidden,
    ApiNotFound,
    ApiConflict,
    ApiServiceUnavailable,
    ApiInternalError);

public sealed class ProjectEventsEndpoint(
    RequestAuth auth,
    DocumentEngine engine,
    TimeProvider timeProvider,
    ChangeStreamHub? hub = null,
    LiveUsageMeter? meter = null) : Endpoint<ProjectEventsRequest, ProjectEventsResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/events");
        Alias("/events");
        AuthenticateInHandler();
        Tags("Realtime");
        Summary("Stream project events");
        Description("Server-Sent Events stream of document changes across every ordinary database in the project. Tenant database changes stream only on that database's own event streams. Filter with events and documentId. Requires the read scope for API keys. API keys may omit /projects/{projectId}; the project is inferred from the key.");
        ProducesSse();
    }

    public override async ValueTask<ProjectEventsResult> HandleAsync(ProjectEventsRequest request, CancellationToken cancellationToken)
    {
        if (hub is null)
        {
            return DatabaseAccessResults.FeatureUnavailable("Realtime");
        }

        if (RealtimeEndpointSupport.ParseMaxEventBytes(request.MaxEventBytes) is ApiBadRequest badLimit)
        {
            return badLimit;
        }

        return RealtimeEndpointSupport.ParseFilter(request.Events, request.DocumentId) switch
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
                ApiConflict conflict => conflict,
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
        var usage = meter?.Start(context, projectId, string.Empty);
        var session = new RealtimeStreamSession(
            engine,
            changes,
            subscription,
            new RealtimeStreamScope(null, null, filter, RealtimeEndpointSupport.EventLimit(HttpContext)),
            null,
            ct => ReauthorizeAsync(context, projectId, ct),
            timeProvider, usage);
        return RealtimeEndpointSupport.Feed(context, session, usage);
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
