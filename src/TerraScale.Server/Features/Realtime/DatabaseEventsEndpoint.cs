using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Live;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Realtime;

public readonly union DatabaseEventsResult(
    RealtimeEventFeed,
    ApiBadRequest,
    ApiUnauthorized,
    ApiForbidden,
    ApiNotFound,
    ApiConflict,
    ApiServiceUnavailable,
    ApiInternalError);

public sealed class DatabaseEventsEndpoint(
    DatabaseAccess dbAccess,
    RequestAuth auth,
    DocumentEngine engine,
    TimeProvider timeProvider,
    ChangeStreamHub? hub = null,
    LiveDatabasePin? pins = null,
    LiveUsageMeter? meter = null) : Endpoint<ChangeStreamRequest, DatabaseEventsResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/databases/{database}/events");
        Alias("/databases/{database}/events");
        AuthenticateInHandler();
        Tags("Realtime");
        Summary("Stream database events");
        Description("Server-Sent Events stream of document changes across a database. Filter with events and documentId; resume with Last-Event-ID or afterSeq. Requires the read scope for API keys.");
        ProducesSse();
    }

    public override async ValueTask<DatabaseEventsResult> HandleAsync(ChangeStreamRequest request, CancellationToken cancellationToken)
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
            RealtimeStreamFilter filter => RealtimeEndpointSupport.ParseCursor(HttpContext, request.AfterSeq) switch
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
                ApiConflict conflict => conflict,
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
            RealtimeSubscription subscription => Stream(changes, database.Project.Id, subscription, new RealtimeStreamScope(database.EngineKey, null, filter, RealtimeEndpointSupport.EventLimit(HttpContext)), cursor),
        };
    }

    private RealtimeEventFeed Stream(ChangeStreamHub changes, string projectId, RealtimeSubscription subscription, RealtimeStreamScope scope, RealtimeCursor? cursor)
    {
        HttpContext.Response.RegisterForDispose(subscription);
        if (scope.DatabaseKey is { Length: > 0 } dbKey && pins?.PinLease(projectId, dbKey) is { } pinLease)
        {
            HttpContext.Response.RegisterForDispose(pinLease);
        }
        var context = HttpContext;
        var usage = meter?.Start(context, projectId, ChangeStreamHub.DatabaseNameOf(scope.DatabaseKey!));
        var session = new RealtimeStreamSession(engine, changes, subscription, scope, cursor, ct => ReauthorizeAsync(context, ct), timeProvider, usage);
        return RealtimeEndpointSupport.Feed(context, session, usage);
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
