using System.Text.Json;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Live;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Realtime;

public sealed record RealtimeEventFeed(Func<SseClient, CancellationToken, Task> Handler) : IEndpointResponse<RealtimeEventFeed>
{
    static void IEndpointResponse<RealtimeEventFeed>.DescribeResponses(Action<Type?, int, string?> addProduces)
    {
        ArgumentNullException.ThrowIfNull(addProduces);
        addProduces(typeof(RealtimeChangePayload), StatusCodes.Status200OK, "text/event-stream");
    }

    public Task ExecuteAsync(HttpContext httpContext) => Sse.Stream(Handler, cancelOnShutdown: false).ExecuteAsync(httpContext);
}

public readonly union CollectionEventsResult(
    RealtimeEventFeed,
    ApiBadRequest,
    ApiUnauthorized,
    ApiForbidden,
    ApiNotFound,
    ApiServiceUnavailable,
    ApiInternalError);

public sealed class CollectionEventsEndpoint(
    DatabaseAccess dbAccess,
    RequestAuth auth,
    DocumentEngine engine,
    TimeProvider timeProvider,
    ChangeStreamHub? hub = null,
    LiveDatabasePin? pins = null,
    LiveUsageMeter? meter = null) : Endpoint<ChangeStreamRequest, CollectionEventsResult>
{
    public const string LastEventIdHeader = RealtimeEndpointSupport.LastEventIdHeader;

    public override void Configure()
    {
        Get("/projects/{projectId}/databases/{database}/collections/{collection}/events");
        Alias("/databases/{database}/collections/{collection}/events");
        AuthenticateInHandler();
        Tags("Realtime");
        Summary("Stream collection events");
        Description("Server-Sent Events stream of insert, update and delete changes in one collection. Filter with events and documentId; resume with Last-Event-ID or afterSeq. Requires the read scope for API keys.");
        ProducesSse();
    }

    public override async ValueTask<CollectionEventsResult> HandleAsync(ChangeStreamRequest request, CancellationToken cancellationToken)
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
            RealtimeStreamFilter filter => await WithCursorAsync(hub, filter, request.AfterSeq, cancellationToken),
        };
    }

    private async ValueTask<CollectionEventsResult> WithCursorAsync(
        ChangeStreamHub hub,
        RealtimeStreamFilter filter,
        string? afterSeq,
        CancellationToken cancellationToken)
    {
        var cursor = RealtimeEndpointSupport.ParseCursor(HttpContext, afterSeq);
        return cursor switch
        {
            RealtimeInvalidCursor invalid => new ApiBadRequest(invalid.Message, "invalid_cursor"),
            RealtimeCursor found => await AuthorizeAsync(hub, found, filter, cancellationToken),
            RealtimeNoCursor => await AuthorizeAsync(hub, null, filter, cancellationToken),
        };
    }

    private async ValueTask<CollectionEventsResult> AuthorizeAsync(ChangeStreamHub changes, RealtimeCursor? afterSeq, RealtimeStreamFilter filter, CancellationToken cancellationToken)
    {
        var collection = DatabaseAccess.RouteValue(HttpContext, "collection");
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
            AuthorizedDatabase database => await OpenAsync(changes, database, collection, afterSeq, filter, cancellationToken),
        };
    }

    private async ValueTask<CollectionEventsResult> OpenAsync(
        ChangeStreamHub changes,
        AuthorizedDatabase database,
        string collection,
        RealtimeCursor? afterSeq,
        RealtimeStreamFilter filter,
        CancellationToken cancellationToken)
    {
        var databaseKey = database.EngineKey;
        if (!Identifiers.IsValidName(collection))
        {
            return new ApiNotFound($"Collection '{collection}' was not found.", "collection_not_found");
        }

        var definition = await engine.GetCollectionAsync(databaseKey, collection, cancellationToken);
        return definition switch
        {
            CollectionNotFound nf => new ApiNotFound($"Collection '{nf.Name}' was not found.", "collection_not_found"),
            StorageFailure failure => new ApiInternalError(failure.Detail, "storage_error"),
            CollectionDefinition => changes.SubscribeCollection(
                databaseKey,
                collection,
                await RealtimeEndpointSupport.IdentifyAsync(auth, HttpContext, database.Project.Id, database.Database.Id, cancellationToken)) switch
            {
                RealtimeCapacityExceeded full => RealtimeEndpointSupport.CapacityExceeded(full),
                RealtimeSubscription subscription => Stream(changes, database.Project.Id, subscription, new RealtimeStreamScope(databaseKey, collection, filter, RealtimeEndpointSupport.EventLimit(HttpContext)), afterSeq),
            },
        };
    }

    private RealtimeEventFeed Stream(
        ChangeStreamHub changes,
        string projectId,
        RealtimeSubscription subscription,
        RealtimeStreamScope scope,
        RealtimeCursor? afterSeq)
    {
        HttpContext.Response.RegisterForDispose(subscription);
        if (scope.DatabaseKey is { Length: > 0 } dbKey && pins?.PinLease(projectId, dbKey) is { } pinLease)
        {
            HttpContext.Response.RegisterForDispose(pinLease);
        }
        var context = HttpContext;
        var usage = meter?.Start(context, projectId, ChangeStreamHub.DatabaseNameOf(scope.DatabaseKey!));
        var session = new RealtimeStreamSession(engine, changes, subscription, scope, afterSeq, ct => ReauthorizeAsync(context, ct), timeProvider, usage);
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
