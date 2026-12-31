using System.Globalization;
using System.Text;
using System.Text.Json;
using TerraScale.Dashboard.Pages.Queues.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Queues.ViewModels;

public sealed record QueueLimitFields(
    string DeduplicationSeconds,
    bool ContentDeduplication,
    bool DropExpired,
    string MaxInFlight,
    string RateMessages,
    string RateSeconds);

public readonly union QueueLimitsOutcome(QueueConfiguration, QueueActionInvalid);

public readonly union QueueBodyOutcome(JsonElement, QueueActionInvalid);

public sealed partial class QueuesViewModel
{
    public static async ValueTask<QueueActionOutcome> PauseAsync(
        TerraScaleClient sdk,
        string projectId,
        string database,
        string queue,
        bool paused,
        CancellationToken cancellationToken)
    {
        if (database.Length == 0 || !QueueText.IsName(queue))
        {
            return new QueueActionInvalid("Select a queue.");
        }

        var client = sdk.Database(projectId, database).Queue(queue);
        return await (paused ? client.PauseAsync(cancellationToken) : client.ResumeAsync(cancellationToken)) switch
        {
            QueueStats => new QueueActionSuccess(
                paused ? "Queue paused" : "Queue resumed",
                paused ? $"Consumers of {queue} get no messages until you resume it." : $"Consumers of {queue} get messages again.",
                database,
                queue),
            ApiFailure failure => new QueueActionApiError(failure),
        };
    }

    public static async ValueTask<QueueActionOutcome> CancelAsync(
        TerraScaleClient sdk,
        string projectId,
        string database,
        string queue,
        string messageId,
        CancellationToken cancellationToken)
    {
        if (database.Length == 0 || !QueueText.IsName(queue) || messageId.Trim().Length == 0)
        {
            return new QueueActionInvalid("Select a message to delete.");
        }

        return await sdk.Database(projectId, database).Queue(queue).CancelAsync(messageId.Trim(), cancellationToken) switch
        {
            QueueMutation => new QueueActionSuccess(
                "Message deleted",
                $"Removed {QueueText.ShortMessageId(messageId.Trim())} from {queue}.",
                database,
                queue),
            ApiFailure failure => new QueueActionApiError(failure),
        };
    }

    public static async ValueTask<QueueActionOutcome> FollowAsync(
        TerraScaleClient sdk,
        string projectId,
        string database,
        string queue,
        string topic,
        string filterRaw,
        CancellationToken cancellationToken)
    {
        if (TopicProblem(database, queue, topic) is { } problem)
        {
            return new QueueActionInvalid(problem);
        }

        JsonElement? filter = null;
        if (filterRaw.Trim().Length > 0)
        {
            if (ParseBody(filterRaw) is not JsonElement { ValueKind: JsonValueKind.Object } parsed)
            {
                return new QueueActionInvalid("The filter must be a JSON object, for example {\"country\": \"BR\"}.");
            }

            filter = parsed;
        }

        return await sdk.Database(projectId, database).Topic(topic).SubscribeAsync(queue, filter, cancellationToken) switch
        {
            QueueStats => new QueueActionSuccess(
                "Topic followed",
                filter is null ? $"{queue} gets every message of {topic}." : $"{queue} gets the messages of {topic} that match the filter.",
                database,
                queue,
                QueuesRoutes.FollowFormId),
            ApiFailure failure => new QueueActionApiError(failure),
        };
    }

    public static async ValueTask<QueueActionOutcome> UnfollowAsync(
        TerraScaleClient sdk,
        string projectId,
        string database,
        string queue,
        string topic,
        CancellationToken cancellationToken)
    {
        if (TopicProblem(database, queue, topic) is { } problem)
        {
            return new QueueActionInvalid(problem);
        }

        return await sdk.Database(projectId, database).Topic(topic).UnsubscribeAsync(queue, cancellationToken) switch
        {
            QueueStats => new QueueActionSuccess("Topic removed", $"{queue} no longer follows {topic}.", database, queue),
            ApiFailure failure => new QueueActionApiError(failure),
        };
    }

    public static async ValueTask<QueueActionOutcome> PublishAsync(
        TerraScaleClient sdk,
        string projectId,
        string database,
        string queue,
        string topic,
        string bodyRaw,
        CancellationToken cancellationToken)
    {
        if (TopicProblem(database, queue, topic) is { } problem)
        {
            return new QueueActionInvalid(problem);
        }

        JsonElement body;
        switch (ParseBody(bodyRaw))
        {
            case JsonElement parsed:
                body = parsed;
                break;
            case QueueActionInvalid invalid:
                return invalid;
            default:
                return new QueueActionInvalid("Message body must be valid JSON.");
        }

        return await sdk.Database(projectId, database).Topic(topic).PublishAsync(body, cancellationToken: cancellationToken) switch
        {
            TopicPublished { Queues.Count: 0 } => new QueueActionSuccess("No queue matched", $"No filter of {topic} matches this message, so no queue got it.", database, queue),
            TopicPublished published => new QueueActionSuccess(
                "Message published",
                $"{topic} sent it to {string.Join(", ", published.Queues.Take(5).Select(static delivery => delivery.Queue))}{(published.Queues.Count > 5 ? $" and {DashboardFormat.Count(published.Queues.Count - 5)} more" : string.Empty)}.",
                database,
                queue,
                QueuesRoutes.PublishFormId),
            ApiFailure failure => new QueueActionApiError(failure),
        };
    }

    private static string? TopicProblem(string database, string queue, string topic) =>
        database.Length == 0 || !QueueText.IsName(queue) ? "Select a queue."
        : !QueueText.IsName(topic) ? "Topic names use 1 to 96 letters, digits, underscores, colons, or hyphens."
        : null;

    private static QueueBodyOutcome ParseBody(string raw)
    {
        if (Encoding.UTF8.GetByteCount(raw) > MaxPayloadBytes)
        {
            return new QueueActionInvalid("Message body must be 256 KiB or smaller.");
        }

        try
        {
            using var doc = JsonDocument.Parse(raw, ParseOptions);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return new QueueActionInvalid("Message body must be valid JSON.");
        }
    }

    private static QueueLimitsOutcome WithLimits(QueueConfiguration configuration, QueueLimitFields limits)
    {
        if (!TryNumber(limits.DeduplicationSeconds, 1, 604_800, out var deduplication))
        {
            return new QueueActionInvalid("Deduplication time must be between 1 and 604,800 seconds (7 days).");
        }

        if (!TryNumber(limits.MaxInFlight, 0, 100_000, out var inFlight))
        {
            return new QueueActionInvalid("Messages in flight must be between 1 and 100,000, or empty for no limit.");
        }

        if (!TryNumber(limits.RateMessages, 0, 1_000_000, out var messages) || !TryNumber(limits.RateSeconds, 1, 3_600, out var seconds))
        {
            return new QueueActionInvalid("The delivery rate takes 1 to 1,000,000 messages in 1 to 3,600 seconds, or no messages value for no limit.");
        }

        return configuration with
        {
            DeduplicationSeconds = deduplication,
            ContentDeduplication = limits.ContentDeduplication,
            DropExpired = limits.DropExpired,
            MaxInFlight = inFlight ?? 0,
            RateLimit = new QueueRateLimit(messages ?? 0, seconds ?? 1),
        };
    }

    private static bool TryNumber(string raw, int min, int max, out int? value)
    {
        value = null;
        if (raw.Trim() is not { Length: > 0 } text)
        {
            return true;
        }

        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) || number < min || number > max)
        {
            return false;
        }

        value = number;
        return true;
    }
}
