using System.Text.Json;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Databases;

namespace TerraScale.Server.Features.Queues;

public sealed class ListTopicsEndpoint(DatabaseAccess dbAccess, TenantReadView reads, QueueService queues) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get(QueueEndpointSupport.ProjectTopics);
        Alias(QueueEndpointSupport.DatabaseTopics);
        AuthenticateInHandler();
        Tags(QueueEndpointSupport.Tag);
        Summary("List topics");
        Description("Lists the topics of the database with the queues that receive each of them and their filters. A topic exists as long as at least one queue receives it. Requires the read scope for API keys.");
        Produces<TopicListResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var access = await QueueEndpointSupport.AuthorizeAsync(dbAccess, HttpContext, cancellationToken);
        if (access.Database is not { } db) { return access.Error!; }
        if (await QueueEndpointSupport.TemplateAsync(reads, db, static () => QueueEndpointSupport.Ok(new TopicListResponse([])), cancellationToken) is { } empty) { return empty; }
        var outcome = await queues.ExecuteAsync(db.EngineKey, new ListTopicsCommand(), 0, cancellationToken);
        return QueueEndpointSupport.Result(outcome, result =>
        {
            if (result is not QueueTopics topics) { return null; }
            QueueEndpointSupport.Work(HttpContext, read: topics.Topics.Count);
            return QueueEndpointSupport.Ok(new TopicListResponse(topics.Topics));
        }, HttpContext);
    }
}

public sealed class GetTopicEndpoint(DatabaseAccess dbAccess, TenantReadView reads, QueueService queues) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get(QueueEndpointSupport.ProjectTopics + "/{topic}");
        Alias(QueueEndpointSupport.DatabaseTopics + "/{topic}");
        AuthenticateInHandler();
        Tags(QueueEndpointSupport.Tag);
        Summary("Get topic");
        Description("Returns the queues that receive the topic and their filters. A topic that no queue receives has an empty list. Requires the read scope for API keys.");
        Produces<QueueTopic>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var access = await QueueEndpointSupport.AuthorizeAsync(dbAccess, HttpContext, cancellationToken);
        if (access.Database is not { } db) { return access.Error!; }
        var name = QueueEndpointSupport.Topic(HttpContext);
        if (await QueueEndpointSupport.TemplateAsync(reads, db, () => QueueEndpointSupport.Ok(new QueueTopic(name, [])), cancellationToken) is { } empty) { return empty; }
        var outcome = await queues.ExecuteAsync(db.EngineKey, new ListTopicsCommand(name), 0, cancellationToken);
        return QueueEndpointSupport.Result(outcome, result =>
        {
            if (result is not QueueTopics { Topics: var topics }) { return null; }
            QueueEndpointSupport.Work(HttpContext, read: 1);
            return QueueEndpointSupport.Ok(topics.Count > 0 ? topics[0] : new QueueTopic(name, []));
        }, HttpContext);
    }
}

public sealed class SubscribeTopicEndpoint(DatabaseAccess dbAccess, TenantDatabaseActivation activation, QueueService queues) : Endpoint<TopicSubscribeRequest, IResult>
{
    public override void Configure()
    {
        Put(QueueEndpointSupport.ProjectTopics + "/{topic}/queues/{queue}");
        Alias(QueueEndpointSupport.DatabaseTopics + "/{topic}/queues/{queue}");
        AuthenticateInHandler();
        Tags(QueueEndpointSupport.Tag);
        Summary("Add queue to topic");
        Description("Lets the queue receive every message published to the topic, or only those that match filter. Creates the queue if needed, and replaces the filter when the queue already receives the topic. filter maps field names of the body, with dots for nested fields, to a value, a list of values, or conditions: eq, ne, in, nin, gt, gte, lt, lte, prefix and exists. All fields must match. A queue can receive up to 20 topics and a topic can have up to 100 queues. Requires the admin scope for API keys.");
        Produces<QueueStats>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(TopicSubscribeRequest request, CancellationToken cancellationToken)
    {
        var access = await QueueEndpointSupport.AuthorizeAsync(dbAccess, HttpContext, cancellationToken);
        if (access.Database is not { } db) { return access.Error!; }
        if (await QueueEndpointSupport.ActivateAsync(activation, HttpContext, db, cancellationToken) is { } blocked) { return blocked; }
        var filter = request.Filter is { ValueKind: not (JsonValueKind.Undefined or JsonValueKind.Null) } wanted ? wanted : (JsonElement?)null;
        var outcome = await queues.ExecuteAsync(db.EngineKey, new SubscribeQueueCommand(QueueEndpointSupport.Queue(HttpContext), QueueEndpointSupport.Topic(HttpContext), filter), 0, cancellationToken);
        return QueueEndpointSupport.Result(outcome, result => result is QueueStats stats ? Changed(HttpContext, stats) : null, HttpContext);
    }

    internal static IResult Changed(HttpContext context, QueueStats stats)
    {
        QueueEndpointSupport.Work(context, written: 1);
        return QueueEndpointSupport.Ok(stats);
    }
}

public sealed class UnsubscribeTopicEndpoint(DatabaseAccess dbAccess, QueueService queues) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete(QueueEndpointSupport.ProjectTopics + "/{topic}/queues/{queue}");
        Alias(QueueEndpointSupport.DatabaseTopics + "/{topic}/queues/{queue}");
        AuthenticateInHandler();
        Tags(QueueEndpointSupport.Tag);
        Summary("Remove queue from topic");
        Description("Stops the queue from receiving the topic. Messages that are already in the queue stay there. Requires the admin scope for API keys.");
        Produces<QueueStats>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var access = await QueueEndpointSupport.AuthorizeAsync(dbAccess, HttpContext, cancellationToken);
        if (access.Database is not { } db) { return access.Error!; }
        var outcome = await queues.ExecuteAsync(db.EngineKey, new SubscribeQueueCommand(QueueEndpointSupport.Queue(HttpContext), QueueEndpointSupport.Topic(HttpContext), Remove: true), 0, cancellationToken);
        return QueueEndpointSupport.Result(outcome, result => result is QueueStats stats ? SubscribeTopicEndpoint.Changed(HttpContext, stats) : null, HttpContext);
    }
}

public sealed class PublishTopicEndpoint(DatabaseAccess dbAccess, TenantDatabaseActivation activation, QueueService queues, Replication.FleetKeyAccess fleet) : Endpoint<QueueSendRequest, IResult>
{
    public override void Configure()
    {
        Post(QueueEndpointSupport.ProjectTopics + "/{topic}/publish");
        Alias(QueueEndpointSupport.DatabaseTopics + "/{topic}/publish");
        AuthenticateInHandler();
        Tags(QueueEndpointSupport.Tag);
        Summary("Publish message");
        Description("Puts one copy of the message into every queue that receives the topic and whose filter matches, all in one commit: either every queue gets it or none. Takes the same fields as a send; a deduplicationId counts in each queue on its own. Answers with one entry per queue, and with an empty list when no queue wants the message. Requires the write scope for API keys.");
        Produces<TopicPublishResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status402PaymentRequired);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(QueueSendRequest request, CancellationToken cancellationToken) =>
        await TopicPublishing.RunAsync(HttpContext, dbAccess, activation, queues, fleet, [request], static published => new TopicPublishResponse(published.Messages[0].Queues), cancellationToken);
}

public sealed class PublishTopicBatchEndpoint(DatabaseAccess dbAccess, TenantDatabaseActivation activation, QueueService queues, Replication.FleetKeyAccess fleet) : Endpoint<QueueBatchRequest, IResult>
{
    public override void Configure()
    {
        Post(QueueEndpointSupport.ProjectTopics + "/{topic}/batch");
        Alias(QueueEndpointSupport.DatabaseTopics + "/{topic}/batch");
        AuthenticateInHandler();
        Tags(QueueEndpointSupport.Tag);
        Summary("Publish messages");
        Description("Publishes 1 to 100 messages in one commit and answers with one entry per message in order. One call can create at most 1,000 messages and 8 MiB in all queues together. Requires the write scope for API keys.");
        Produces<TopicBatchResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status402PaymentRequired);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(QueueBatchRequest request, CancellationToken cancellationToken) =>
        await TopicPublishing.RunAsync(HttpContext, dbAccess, activation, queues, fleet, request.Messages, static published => new TopicBatchResponse([.. published.Messages.Select(static message => new TopicPublishResponse(message.Queues))]), cancellationToken);
}

internal static class TopicPublishing
{
    public static async ValueTask<IResult> RunAsync<TAnswer>(
        HttpContext context,
        DatabaseAccess dbAccess,
        TenantDatabaseActivation activation,
        QueueService queues,
        Replication.FleetKeyAccess fleet,
        IReadOnlyList<QueueSendRequest>? messages,
        Func<TopicPublished, TAnswer> answer,
        CancellationToken cancellationToken)
    {
        var access = await QueueEndpointSupport.AuthorizeAsync(dbAccess, context, cancellationToken);
        if (access.Database is not { } db) { return access.Error!; }
        if (messages is not { Count: > 0 and <= PublishTopicCommand.MaxMessages })
        {
            return QueueEndpointSupport.Invalid($"messages must contain 1 to {PublishTopicCommand.MaxMessages} items.");
        }

        var sends = new QueueSend[messages.Count];
        for (var i = 0; i < sends.Length; i++)
        {
            if (QueueEndpointSupport.CheckLabel(db, messages[i]?.Tenant, fleet) is { } denied) { return denied; }
            if (!QueueEndpointSupport.TryToSend(messages[i], out sends[i], out var error)) { return QueueEndpointSupport.Invalid($"messages[{i}]: {error}"); }
        }

        if (sends.Any(static send => send.Tenant is not null) && await QueueEndpointSupport.CheckLabelsAsync(context, db, fleet) is { } blocked) { return blocked; }
        if (await QueueEndpointSupport.ActivateAsync(activation, context, db, cancellationToken) is { } inactive) { return inactive; }
        var outcome = await queues.ExecuteAsync(db.EngineKey, new PublishTopicCommand(QueueEndpointSupport.Topic(context), sends), 0, cancellationToken);
        return QueueEndpointSupport.Result(outcome, result =>
        {
            if (result is not TopicPublished published) { return null; }
            QueueEndpointSupport.Work(context, written: published.Messages.Sum(static message => message.Queues.Count(static queue => !queue.Duplicate)));
            return QueueEndpointSupport.Ok(answer(published));
        }, context);
    }
}

public sealed class CancelQueueMessageEndpoint(DatabaseAccess dbAccess, QueueService queues) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete(QueueEndpointSupport.ProjectBase + "/{queue}/messages/{id}");
        Alias(QueueEndpointSupport.DatabaseBase + "/{queue}/messages/{id}");
        AuthenticateInHandler();
        Tags(QueueEndpointSupport.Tag);
        Summary("Cancel message");
        Description("Removes one ready, delayed or dead message, such as a reminder that is no longer needed. Answers 409 message_in_flight when a worker has the message right now and 404 message_not_found when it is gone. Requires the write scope for API keys.");
        Produces<QueueSettleResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var access = await QueueEndpointSupport.AuthorizeAsync(dbAccess, HttpContext, cancellationToken);
        if (access.Database is not { } db) { return access.Error!; }
        var outcome = await queues.ExecuteAsync(db.EngineKey, new CancelQueueMessageCommand(QueueEndpointSupport.Queue(HttpContext), DatabaseAccess.RouteValue(HttpContext, "id")), 0, cancellationToken);
        return QueueEndpointSupport.Result(outcome, result =>
        {
            if (result is not QueueMutation mutation) { return null; }
            QueueEndpointSupport.Work(HttpContext, written: 1);
            return QueueEndpointSupport.Ok(new QueueSettleResponse(mutation.Id));
        }, HttpContext);
    }
}
