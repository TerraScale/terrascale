using System.Text.Json;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Realtime;

public sealed record RealtimeEventFeed(Func<SseClient, CancellationToken, Task> Handler) : IEndpointResponse<RealtimeEventFeed>
{
    static void IEndpointResponse<RealtimeEventFeed>.DescribeResponses(Action<Type?, int, string?> addProduces) =>
        ArgumentNullException.ThrowIfNull(addProduces);

    public Task ExecuteAsync(HttpContext httpContext) => Sse.Stream(Handler).ExecuteAsync(httpContext);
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
    DocumentEngine engine,
    TimeProvider timeProvider,
    ChangeStreamHub? hub = null) : EndpointWithoutRequest<CollectionEventsResult>
{
    public const string LastEventIdHeader = "Last-Event-ID";

    public override void Configure()
    {
        Get("/projects/{projectId}/databases/{database}/collections/{collection}/events");
        AuthenticateInHandler();
        Tags("Realtime");
        ProducesSse();
    }

    public override async ValueTask<CollectionEventsResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (hub is null)
        {
            return DatabaseAccessResults.FeatureUnavailable("Realtime");
        }

        var cursor = RealtimeCursorParser.Parse(
            HttpContext.Request.Headers[LastEventIdHeader].ToString(),
            HttpContext.Request.Query.TryGetValue("afterSeq", out var afterSeq) ? afterSeq.ToString() : null);
        return cursor switch
        {
            RealtimeInvalidCursor invalid => new ApiBadRequest(invalid.Message, "invalid_cursor"),
            RealtimeCursor found => await AuthorizeAsync(hub, found.AfterSeq, cancellationToken),
            RealtimeNoCursor => await AuthorizeAsync(hub, null, cancellationToken),
        };
    }

    private async ValueTask<CollectionEventsResult> AuthorizeAsync(ChangeStreamHub changes, long? afterSeq, CancellationToken cancellationToken)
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
            AuthorizedDatabase database => await OpenAsync(changes, database.EngineKey, collection, afterSeq, cancellationToken),
        };
    }

    private async ValueTask<CollectionEventsResult> OpenAsync(
        ChangeStreamHub changes,
        string databaseKey,
        string collection,
        long? afterSeq,
        CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidName(collection))
        {
            return new ApiNotFound($"Collection '{collection}' was not found.", "collection_not_found");
        }

        var definition = await engine.GetCollectionAsync(databaseKey, collection, cancellationToken);
        return definition switch
        {
            CollectionNotFound nf => new ApiNotFound($"Collection '{nf.Name}' was not found.", "collection_not_found"),
            StorageFailure failure => new ApiInternalError(failure.Detail, "storage_error"),
            CollectionDefinition => changes.SubscribeCollection(databaseKey, collection) switch
            {
                RealtimeCapacityExceeded full => new ApiServiceUnavailable(
                    $"Realtime subscriber capacity of {full.MaxSubscribers} is exhausted.",
                    "realtime_capacity_exceeded",
                    full.RetryAfter),
                RealtimeSubscription subscription => Stream(changes, subscription, databaseKey, collection, afterSeq),
            },
        };
    }

    private RealtimeEventFeed Stream(
        ChangeStreamHub changes,
        RealtimeSubscription subscription,
        string databaseKey,
        string collection,
        long? afterSeq)
    {
        HttpContext.Response.RegisterForDispose(subscription);
        var session = new RealtimeStreamSession(engine, changes, subscription, databaseKey, collection, afterSeq, timeProvider);
        return new RealtimeEventFeed(session.RunAsync);
    }
}

public sealed class RealtimeStreamSession(
    DocumentEngine engine,
    ChangeStreamHub hub,
    RealtimeSubscription subscription,
    string databaseKey,
    string collection,
    long? afterSeq,
    TimeProvider timeProvider)
{
    private readonly HashSet<long> _caughtUp = [];
    private string? _lastEventId;

    public async Task RunAsync(SseClient sse, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sse);
        using var owned = subscription;
        using var heartbeatScope = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var heartbeat = HeartbeatAsync(sse, heartbeatScope.Token);
        try
        {
            await sse.CommentAsync("subscribed", cancellationToken);
            if (afterSeq is { } cursor && !await CatchUpAsync(sse, cursor, cancellationToken))
            {
                return;
            }

            await DrainLiveAsync(sse, cursor: afterSeq ?? long.MinValue, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (IOException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        finally
        {
            await heartbeatScope.CancelAsync();
            await heartbeat;
        }
    }

    private async ValueTask<bool> CatchUpAsync(SseClient sse, long cursor, CancellationToken cancellationToken)
    {
        var limit = hub.Config.MaxCatchup;
        var read = await engine.ReadOpLogForCollectionSinceAsync(databaseKey, collection, cursor, limit, cancellationToken);
        switch (read)
        {
            case IReadOnlyList<OpLogEntry> entries:
                foreach (var entry in entries)
                {
                    if (hub.ToPayload(databaseKey, entry, includeDocument: true) is { } payload)
                    {
                        await SendAsync(sse, payload, cancellationToken);
                    }

                    _caughtUp.Add(entry.Seq);
                    _lastEventId = RealtimeChangePayload.FormatEventId(entry.Seq, entry.Hlc);
                }

                if (entries.Count >= limit)
                {
                    await SendOverflowAsync(sse, "catchup_limit", cancellationToken);
                    return false;
                }

                return true;
            case StorageFailure:
                await SendOverflowAsync(sse, "catchup_unavailable", cancellationToken);
                return false;
        }

        return false;
    }

    private async ValueTask DrainLiveAsync(SseClient sse, long cursor, CancellationToken cancellationToken)
    {
        var reader = subscription.Reader;
        while (await reader.WaitToReadAsync(cancellationToken))
        {
            while (reader.TryRead(out var payload))
            {
                if (payload.Seq <= cursor || _caughtUp.Contains(payload.Seq))
                {
                    continue;
                }

                await SendAsync(sse, payload, cancellationToken);
            }
        }

        if (subscription.Overflowed)
        {
            await SendOverflowAsync(sse, "buffer_full", cancellationToken);
        }
    }

    private async ValueTask SendAsync(SseClient sse, RealtimeChangePayload payload, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(payload, ServerJson.Options);
        await sse.SendEventAsync(payload.EventType, [json], payload.EventId, cancellationToken: cancellationToken);
        _lastEventId = payload.EventId;
    }

    private async ValueTask SendOverflowAsync(SseClient sse, string reason, CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(new RealtimeOverflowPayload(reason, _lastEventId), ServerJson.Options);
        await sse.SendEventAsync(RealtimeEventTypes.Overflow, [json], cancellationToken: cancellationToken);
    }

    private async Task HeartbeatAsync(SseClient sse, CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new PeriodicTimer(hub.Config.HeartbeatInterval, timeProvider);
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                await sse.CommentAsync("heartbeat", cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (IOException)
        {
            return;
        }
    }
}
