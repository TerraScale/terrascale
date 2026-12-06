using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Realtime;

public readonly union DatabaseEventsResult(
    RealtimeEventFeed,
    ApiBadRequest,
    ApiUnauthorized,
    ApiForbidden,
    ApiNotFound,
    ApiServiceUnavailable,
    ApiInternalError);

public sealed class DatabaseEventsEndpoint(
    DatabaseAccess dbAccess,
    RequestAuth auth,
    DocumentEngine engine,
    TimeProvider timeProvider,
    ChangeStreamHub? hub = null) : EndpointWithoutRequest<DatabaseEventsResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/databases/{database}/events");
        Alias("/databases/{database}/events");
        AuthenticateInHandler();
        Tags("Realtime");
        ProducesSse();
    }

    public override async ValueTask<DatabaseEventsResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (hub is null)
        {
            return DatabaseAccessResults.FeatureUnavailable("Realtime");
        }

        return RealtimeEndpointSupport.ParseFilter(HttpContext) switch
        {
            ApiBadRequest invalid => invalid,
            RealtimeStreamFilter filter => RealtimeEndpointSupport.ParseCursor(HttpContext) switch
            {
                RealtimeInvalidCursor invalid => new ApiBadRequest(invalid.Message, "invalid_cursor"),
                RealtimeCursor found => await AuthorizeAsync(hub, found, filter, cancellationToken),
                RealtimeNoCursor => await AuthorizeAsync(hub, null, filter, cancellationToken),
            },
        };
    }

    private async ValueTask<DatabaseEventsResult> AuthorizeAsync(
        ChangeStreamHub changes,
        RealtimeCursor? cursor,
        RealtimeStreamFilter filter,
        CancellationToken cancellationToken)
    {
        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => DatabaseAccessResults.From(denied) switch
            {
                ApiUnauthorized unauthorized => unauthorized,
                ApiForbidden forbidden => forbidden,
                ApiNotFound notFound => notFound,
                ApiInternalError error => error,
            },
            AuthorizedDatabase database => await OpenAsync(changes, database, cursor, filter, cancellationToken),
        };
    }

    private async ValueTask<DatabaseEventsResult> OpenAsync(
        ChangeStreamHub changes,
        AuthorizedDatabase database,
        RealtimeCursor? cursor,
        RealtimeStreamFilter filter,
        CancellationToken cancellationToken)
    {
        var identity = await RealtimeEndpointSupport.IdentifyAsync(auth, HttpContext, database.Project.Id, database.Database.Id, cancellationToken);
        return changes.SubscribeDatabase(database.EngineKey, identity) switch
        {
            RealtimeCapacityExceeded full => RealtimeEndpointSupport.CapacityExceeded(full),
            RealtimeSubscription subscription => Stream(changes, subscription, new RealtimeStreamScope(database.EngineKey, null, filter), cursor),
        };
    }

    private RealtimeEventFeed Stream(ChangeStreamHub changes, RealtimeSubscription subscription, RealtimeStreamScope scope, RealtimeCursor? cursor)
    {
        HttpContext.Response.RegisterForDispose(subscription);
        var context = HttpContext;
        var session = new RealtimeStreamSession(engine, changes, subscription, scope, cursor, ct => ReauthorizeAsync(context, ct), timeProvider);
        return new RealtimeEventFeed(session.RunAsync);
    }

    private async ValueTask<bool> ReauthorizeAsync(HttpContext context, CancellationToken cancellationToken)
    {
        RequestAuth.InvalidateCallerCache(context);
        var access = await dbAccess.AuthorizeAsync(context, cancellationToken);
        return access switch
        {
            AuthorizedDatabase => true,
            AccessDenied denied => RealtimeEndpointSupport.StillAuthorized(denied),
        };
    }
}
