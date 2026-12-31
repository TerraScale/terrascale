using System.Text.Json;
using System.Text.Json.Serialization;

namespace TerraScale.Engine;

public sealed record QueueRateLimit(int Messages, int Seconds = 1);

public sealed record QueueSubscription(string Topic, JsonElement? Filter = null);

public sealed record QueueOptions(
    bool Paused = false,
    int? DeduplicationSeconds = null,
    bool ContentDeduplication = false,
    int? MaxInFlight = null,
    QueueRateLimit? RateLimit = null,
    IReadOnlyList<QueueSubscription>? Topics = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool DropExpired = false)
{
    public const int DefaultDeduplicationSeconds = 86_400;
    public const int MaxDeduplicationSeconds = 604_800;
    public const int MaxInFlightLimit = 100_000;
    public const int MaxRateMessages = 1_000_000;
    public const int MaxRateSeconds = 3_600;
    public const int MaxTopics = 20;

    public static readonly QueueOptions Default = new();

    [JsonIgnore] public long DeduplicationMs => (DeduplicationSeconds ?? DefaultDeduplicationSeconds) * 1000L;

    [JsonIgnore] public bool LimitsDelivery => Paused || MaxInFlight is not null || RateLimit is not null;

    public static bool TryParse(JsonElement value, out QueueOptions? options)
    {
        options = null;
        try { options = value.ValueKind == JsonValueKind.Object ? value.Deserialize<QueueOptions>(EngineJson.Options) : null; }
        catch (JsonException) { return false; }
        return options is not null || value.ValueKind == JsonValueKind.Null;
    }

    internal string? Problem()
    {
        if (new QueueOptionsChange(Paused, DeduplicationSeconds, ContentDeduplication, MaxInFlight, RateLimit).Problem() is { } problem) { return problem; }
        if (Topics is null) { return null; }
        if (Topics.Count > MaxTopics) { return $"A queue can receive at most {MaxTopics} topics."; }
        foreach (var entry in Topics)
        {
            if (entry is null || !QueueStore.ValidName(entry.Topic)) { return "Use a topic name of 1–96 letters, digits, underscores, colons or hyphens."; }
            if (entry.Filter is { } filter && QueueFilter.Problem(filter) is { } filterProblem) { return filterProblem; }
        }
        return null;
    }
}

public sealed record QueueOptionsChange(
    bool? Paused = null,
    int? DeduplicationSeconds = null,
    bool? ContentDeduplication = null,
    int? MaxInFlight = null,
    QueueRateLimit? RateLimit = null,
    bool? DropExpired = null)
{
    internal string? Problem() => this switch
    {
        { DeduplicationSeconds: < 1 or > QueueOptions.MaxDeduplicationSeconds } => $"deduplicationSeconds must be between 1 and {QueueOptions.MaxDeduplicationSeconds}.",
        { MaxInFlight: < 0 or > QueueOptions.MaxInFlightLimit } => $"maxInFlight must be between 0 and {QueueOptions.MaxInFlightLimit}; 0 removes the limit.",
        { RateLimit: { Messages: < 0 or > QueueOptions.MaxRateMessages } } => $"rateLimit.messages must be between 0 and {QueueOptions.MaxRateMessages}; 0 removes the limit.",
        { RateLimit: { Seconds: < 1 or > QueueOptions.MaxRateSeconds } } => $"rateLimit.seconds must be between 1 and {QueueOptions.MaxRateSeconds}.",
        _ => null,
    };

    internal QueueOptions Apply(QueueOptions current) => current with
    {
        Paused = Paused ?? current.Paused,
        DeduplicationSeconds = DeduplicationSeconds ?? current.DeduplicationSeconds,
        ContentDeduplication = ContentDeduplication ?? current.ContentDeduplication,
        MaxInFlight = MaxInFlight is null ? current.MaxInFlight : MaxInFlight == 0 ? null : MaxInFlight,
        RateLimit = RateLimit is null ? current.RateLimit : RateLimit.Messages == 0 ? null : RateLimit,
        DropExpired = DropExpired ?? current.DropExpired,
    };
}

public sealed record PublishTopicCommand(string Topic, IReadOnlyList<QueueSend> Messages)
{
    public const int MaxMessages = 100;
    public const int MaxQueues = 100;
    public const int MaxCopies = 1_000;
    public const int MaxCopiedBytes = 8 * 1024 * 1024;
}
public sealed record SubscribeQueueCommand(string Queue, string Topic, JsonElement? Filter = null, bool Remove = false);
public sealed record ListTopicsCommand(string? Topic = null);
public sealed record CancelQueueMessageCommand(string Queue, string Id);
public sealed record ReleaseQueueMessagesCommand(string Queue, IReadOnlyList<AckQueueBatchItem> Messages);
public sealed record QueueReleased(int Released, IReadOnlyList<string> Lost);

public sealed record TopicDelivery(string Queue, string Id, bool Duplicate);
public sealed record TopicReceipt(IReadOnlyList<TopicDelivery> Queues);
public sealed record TopicPublished(IReadOnlyList<TopicReceipt> Messages);
public sealed record TopicSubscriber(string Queue, JsonElement? Filter = null);
public sealed record QueueTopic(string Topic, IReadOnlyList<TopicSubscriber> Queues);
public sealed record QueueTopics(IReadOnlyList<QueueTopic> Topics);
