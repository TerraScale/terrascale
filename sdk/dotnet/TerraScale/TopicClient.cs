using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace TerraScale;

public sealed record TopicSubscriber(string Queue, JsonElement? Filter = null);

public sealed record QueueTopic(string Topic, IReadOnlyList<TopicSubscriber> Queues);

public sealed record TopicList(IReadOnlyList<QueueTopic> Topics);

public sealed record TopicDelivery(string Queue, string Id, bool Duplicate);

public sealed record TopicPublished(IReadOnlyList<TopicDelivery> Queues);

public sealed record TopicBatchPublished(IReadOnlyList<TopicPublished> Messages);

internal sealed record TopicSubscribeWire(JsonElement? Filter);

public readonly union PublishTopicOutcome(TopicPublished, ApiFailure) : ISdkOutcome<PublishTopicOutcome>
{
    static PublishTopicOutcome ISdkOutcome<PublishTopicOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union PublishTopicBatchOutcome(TopicBatchPublished, ApiFailure) : ISdkOutcome<PublishTopicBatchOutcome>
{
    static PublishTopicBatchOutcome ISdkOutcome<PublishTopicBatchOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union GetTopicOutcome(QueueTopic, ApiFailure) : ISdkOutcome<GetTopicOutcome>
{
    static GetTopicOutcome ISdkOutcome<GetTopicOutcome>.FromFailure(ApiFailure failure) => failure;
}

public readonly union ListTopicsOutcome(TopicList, ApiFailure) : ISdkOutcome<ListTopicsOutcome>
{
    static ListTopicsOutcome ISdkOutcome<ListTopicsOutcome>.FromFailure(ApiFailure failure) => failure;
}

public sealed class TopicClient
{
    public const int MaxBatchMessages = 100;

    private readonly SdkTransport _transport;
    private readonly string _path;
    private readonly ApiFailure? _invalidName;

    internal TopicClient(SdkTransport transport, string databasePath, string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        _transport = transport;
        Name = name;
        _invalidName = MessagingNames.Validate("topic", name);
        _path = $"{databasePath}/topics/{SdkPath.Segment(name)}";
    }

    public string Name { get; }

    public Task<GetTopicOutcome> GetAsync(CancellationToken cancellationToken = default) => _invalidName is { } invalid
        ? Task.FromResult<GetTopicOutcome>(invalid)
        : _transport.GetAsync<QueueTopic, GetTopicOutcome>(_path, SdkWireJsonContext.Default.QueueTopic, static topic => topic, cancellationToken);

    public Task<PublishTopicOutcome> PublishAsync(JsonElement body, QueueSendOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (_invalidName is { } invalid)
        {
            return Task.FromResult<PublishTopicOutcome>(invalid);
        }
        if (NativeQueueClient.ToWire(body, options, out var failure) is not { } wire)
        {
            return Task.FromResult<PublishTopicOutcome>(failure!.Value);
        }
        return _transport.SendBodyAsync<QueueSendWire, TopicPublished, PublishTopicOutcome>(
            HttpMethod.Post, $"{_path}/publish", wire, SdkWireJsonContext.Default.QueueSendWire, SdkWireJsonContext.Default.TopicPublished, static published => published, cancellationToken);
    }

    public Task<PublishTopicOutcome> PublishAsync<T>(T body, QueueSendOptions? options = null, CancellationToken cancellationToken = default) =>
        PublishAsync(ToElement(body), options, cancellationToken);

    public Task<PublishTopicOutcome> PublishAsync<T>(T body, JsonTypeInfo<T> typeInfo, QueueSendOptions? options = null, CancellationToken cancellationToken = default) =>
        PublishAsync(JsonSerializer.SerializeToElement(body, typeInfo), options, cancellationToken);

    public Task<PublishTopicBatchOutcome> PublishBatchAsync(IReadOnlyList<QueueBatchMessage> messages, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (_invalidName is { } invalid)
        {
            return Task.FromResult<PublishTopicBatchOutcome>(invalid);
        }
        if (messages.Count is 0 or > MaxBatchMessages)
        {
            return Task.FromResult<PublishTopicBatchOutcome>(MessagingNames.Invalid($"A topic batch holds 1 to {MaxBatchMessages} messages."));
        }
        var wires = new QueueSendWire[messages.Count];
        for (var i = 0; i < wires.Length; i++)
        {
            if (NativeQueueClient.ToWire(messages[i].Body, messages[i].Options, out var failure) is not { } wire)
            {
                return Task.FromResult<PublishTopicBatchOutcome>(failure!.Value);
            }
            wires[i] = wire;
        }
        return _transport.SendBodyAsync<QueueBatchWire, TopicBatchPublished, PublishTopicBatchOutcome>(
            HttpMethod.Post, $"{_path}/batch", new QueueBatchWire(wires), SdkWireJsonContext.Default.QueueBatchWire, SdkWireJsonContext.Default.TopicBatchPublished, static published => published, cancellationToken);
    }

    public Task<ConfigureQueueOutcome> SubscribeAsync(string queue, JsonElement? filter = null, CancellationToken cancellationToken = default) => Invalid(queue) is { } invalid
        ? Task.FromResult<ConfigureQueueOutcome>(invalid)
        : _transport.SendBodyAsync<TopicSubscribeWire, QueueStats, ConfigureQueueOutcome>(
            HttpMethod.Put, QueuePath(queue), new TopicSubscribeWire(filter), SdkWireJsonContext.Default.TopicSubscribeWire, SdkWireJsonContext.Default.QueueStats, static stats => stats, cancellationToken);

    public Task<ConfigureQueueOutcome> SubscribeAsync(string queue, IReadOnlyDictionary<string, object?> filter, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        return SubscribeAsync(queue, SdkDynamicWriter.ToElement(filter), cancellationToken);
    }

    public Task<ConfigureQueueOutcome> UnsubscribeAsync(string queue, CancellationToken cancellationToken = default) => Invalid(queue) is { } invalid
        ? Task.FromResult<ConfigureQueueOutcome>(invalid)
        : _transport.DeleteAsync<QueueStats, ConfigureQueueOutcome>(QueuePath(queue), SdkWireJsonContext.Default.QueueStats, static stats => stats, cancellationToken);

    private string QueuePath(string queue) => $"{_path}/queues/{SdkPath.Segment(queue)}";

    private ApiFailure? Invalid(string queue)
    {
        ArgumentNullException.ThrowIfNull(queue);
        return _invalidName ?? MessagingNames.Validate("queue", queue);
    }

    private JsonElement ToElement<T>(T body) => body is IReadOnlyDictionary<string, object?> fields
        ? SdkDynamicWriter.ToElement(fields)
        : JsonSerializer.SerializeToElement(body, TerraScaleCodecRegistry.ResolveWithCodec<T>(_transport.UserJsonOptions).TypeInfo);
}
