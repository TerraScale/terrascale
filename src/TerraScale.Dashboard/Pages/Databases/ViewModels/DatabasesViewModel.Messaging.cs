using System.Globalization;
using System.Text.Json;
using TerraScale.Dashboard.Pages.Databases.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Databases.ViewModels;

public sealed partial class DatabasesViewModel
{
    private static readonly JsonDocumentOptions MessagingJsonParseOptions = new() { MaxDepth = 64 };

    private const int MaxPayloadBytes = 64 * 1024;

    internal static async Task<QueueOverview> QueuesAsync(DatabaseClient db, CancellationToken cancellationToken) =>
        await db.ListQueuesAsync(cancellationToken) switch
        {
            QueueListResponse list => await WithDeadLettersAsync(
                db,
                [.. list.Queues
                    .OrderByDescending(static queue => queue.Dead > 0)
                    .ThenByDescending(static queue => QueueOverview.QueueBacklog(queue))
                    .ThenBy(static queue => queue.Name, StringComparer.Ordinal)],
                cancellationToken),
            ApiFailure failure => new QueueOverview([], [], DashboardErrorMapper.Map(failure)),
        };

    private static async Task<QueueOverview> WithDeadLettersAsync(DatabaseClient db, IReadOnlyList<QueueStats> queues, CancellationToken cancellationToken)
    {
        var dead = await Task.WhenAll(queues
            .Where(static queue => queue.Dead > 0)
            .Take(MessagingText.MaxDeadQueues)
            .Select(queue => DeadLettersAsync(db, queue.Name, cancellationToken)));
        return new QueueOverview(queues, dead, null);
    }

    internal static async Task<ChannelOverview> ChannelsAsync(DatabaseClient db, CancellationToken cancellationToken) =>
        await db.ListChannelsAsync(cancellationToken) switch
        {
            ChannelListResponse list => new ChannelOverview(
                [.. list.Channels
                    .OrderByDescending(static channel => channel.Subscribers)
                    .ThenByDescending(static channel => channel.Present)
                    .ThenByDescending(static channel => channel.Published)
                    .ThenBy(static channel => channel.Name, StringComparer.Ordinal)],
                null),
            ApiFailure failure => new ChannelOverview([], DashboardErrorMapper.Map(failure)),
        };

    private static async Task<QueueDeadLetters> DeadLettersAsync(DatabaseClient db, string queue, CancellationToken cancellationToken) =>
        await db.Queue(queue).ListDeadAsync(cancellationToken) switch
        {
            QueueDeadResponse response => new QueueDeadLetters(queue, response.Messages, null),
            ApiFailure failure => new QueueDeadLetters(queue, [], DashboardErrorMapper.Map(failure)),
        };

    public static async ValueTask<DatabaseCommandOutcome> ConfigureQueueAsync(
        TerraScaleClient sdk,
        string projectId,
        ConfigureQueueInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        var queue = input.Queue.Trim();
        if (input.Database.Length == 0 || !MessagingText.IsResourceName(queue))
        {
            return new DatabaseValidationFailed("Queue names use 1–96 letters, digits, underscores, colons or hyphens.");
        }

        if (!TryBounded(input.MaxAttempts, 1, 100, MessagingText.DefaultMaxAttempts, out var maxAttempts))
        {
            return new DatabaseValidationFailed("Max attempts must be a whole number from 1 to 100.");
        }

        if (!TryBounded(input.VisibilitySeconds, 1, 3600, MessagingText.DefaultVisibilitySeconds, out var visibility))
        {
            return new DatabaseValidationFailed("Visibility timeout must be a whole number of seconds from 1 to 3,600.");
        }

        var configuration = new QueueConfiguration(MaxAttempts: maxAttempts, VisibilitySeconds: visibility);
        return await sdk.Database(projectId, input.Database).Queue(queue).ConfigureAsync(configuration, cancellationToken) switch
        {
            QueueStats stats => new DatabaseMutated(
                input.Database,
                "Queue configured",
                $"{stats.Name} allows {DashboardFormat.Count(stats.MaxAttempts)} delivery attempts with a {MessagingText.Visibility(stats.VisibilitySeconds)} visibility timeout.",
                DatabasesRoutes.QueueFormId),
            ApiFailure failure => new DatabaseApiFailed(input.Database, failure),
        };
    }

    public static async ValueTask<DatabaseCommandOutcome> SendQueueMessageAsync(
        TerraScaleClient sdk,
        string projectId,
        SendQueueMessageInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        var queue = input.Queue.Trim();
        if (input.Database.Length == 0 || !MessagingText.IsResourceName(queue))
        {
            return new DatabaseValidationFailed("Queue names use 1–96 letters, digits, underscores, colons or hyphens.");
        }

        if (!TryBounded(input.DelaySeconds, 0, MessagingText.MaxDelaySeconds, 0, out var delaySeconds))
        {
            return new DatabaseValidationFailed("Delay must be a whole number of seconds from 0 to 86,400.");
        }

        var group = input.Group.Trim();
        if (group.Length > MessagingText.MaxQueueKeyLength)
        {
            return new DatabaseValidationFailed($"Use at most {MessagingText.MaxQueueKeyLength} characters for the FIFO group.");
        }

        var dedup = input.DeduplicationId.Trim();
        if (dedup.Length > MessagingText.MaxQueueKeyLength)
        {
            return new DatabaseValidationFailed($"Use at most {MessagingText.MaxQueueKeyLength} characters for the deduplication ID.");
        }

        if (!TryParseJsonPayload(input.Body, out var body, out var error))
        {
            return new DatabaseValidationFailed(error!);
        }

        var options = delaySeconds > 0 || group.Length > 0 || dedup.Length > 0
            ? new QueueSendOptions(
                Delay: delaySeconds > 0 ? TimeSpan.FromSeconds(delaySeconds) : null,
                DeduplicationId: dedup.Length > 0 ? dedup : null,
                Group: group.Length > 0 ? group : null)
            : null;

        return await sdk.Database(projectId, input.Database).Queue(queue).SendAsync(body, options, cancellationToken) switch
        {
            QueueSent { Duplicate: true } duplicate => new DatabaseMutated(
                input.Database,
                "Duplicate message skipped",
                $"Deduplication ID matched existing message {StorageText.ShortId(duplicate.Id)} on {queue}.",
                DatabasesRoutes.QueueSendFormId),
            QueueSent sent => new DatabaseMutated(
                input.Database,
                "Message enqueued",
                delaySeconds > 0
                    ? $"Scheduled {StorageText.ShortId(sent.Id)} on {queue} with a {MessagingText.Visibility(delaySeconds)} delay."
                    : $"Enqueued {StorageText.ShortId(sent.Id)} on {queue}.",
                DatabasesRoutes.QueueSendFormId),
            ApiFailure failure => new DatabaseApiFailed(input.Database, failure),
        };
    }

    public static async ValueTask<DatabaseCommandOutcome> ReplayDeadAsync(
        TerraScaleClient sdk,
        string projectId,
        ReplayDeadInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        if (input.Database.Length == 0 || !MessagingText.IsResourceName(input.Queue) || input.MessageId.Length == 0)
        {
            return new DatabaseValidationFailed("Choose a dead message to replay.");
        }

        return await sdk.Database(projectId, input.Database).Queue(input.Queue).ReplayAsync(input.MessageId, cancellationToken) switch
        {
            QueueMutation mutation => new DatabaseMutated(
                input.Database,
                "Message replayed",
                $"{StorageText.ShortId(mutation.Id)} is ready again on {input.Queue}."),
            ApiFailure failure => new DatabaseApiFailed(input.Database, failure),
        };
    }

    public static async ValueTask<DatabaseCommandOutcome> ReplayAllDeadAsync(
        TerraScaleClient sdk,
        string projectId,
        ReplayAllDeadInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        var queue = input.Queue.Trim();
        if (input.Database.Length == 0 || !MessagingText.IsResourceName(queue))
        {
            return new DatabaseValidationFailed("Choose a queue whose dead letters you want to replay.");
        }

        var client = sdk.Database(projectId, input.Database).Queue(queue);
        var deadList = await client.ListDeadAsync(cancellationToken);
        if (deadList is ApiFailure listFailure)
        {
            return new DatabaseApiFailed(input.Database, listFailure);
        }

        var messages = deadList switch
        {
            QueueDeadResponse response => response.Messages,
            ApiFailure => [],
        };
        if (messages.Count == 0)
        {
            return new DatabaseMutated(input.Database, "No dead letters left", $"No dead messages remain on {queue}.");
        }

        if (!string.Equals(input.MessageIds, string.Join(",", messages.Select(static m => m.Id)), StringComparison.Ordinal))
        {
            return new DatabaseValidationFailed("The dead letters changed. Refresh and review the list before replaying.");
        }

        var replayed = 0;
        ApiFailure? firstFailure = null;
        foreach (var message in messages)
        {
            switch (await client.ReplayAsync(message.Id, cancellationToken))
            {
                case QueueMutation:
                    replayed++;
                    break;
                case ApiFailure failure:
                    firstFailure ??= failure;
                    break;
            }
        }

        if (replayed == 0 && firstFailure is not null)
        {
            return new DatabaseApiFailed(input.Database, firstFailure.Value);
        }

        var label = replayed == 1 ? "1 dead message" : $"{DashboardFormat.Count(replayed)} dead messages";
        var suffix = firstFailure is not null ? $" ({DashboardFormat.Count(messages.Count - replayed)} could not be replayed)." : ".";
        return new DatabaseMutated(
            input.Database,
            "Dead letters replayed",
            $"Moved {label} back to ready on {queue}{suffix}");
    }

    public static async ValueTask<DatabaseCommandOutcome> BroadcastAsync(
        TerraScaleClient sdk,
        string projectId,
        BroadcastInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        var channel = input.Channel.Trim();
        var eventName = input.Event.Trim();
        if (input.Database.Length == 0 || !MessagingText.IsResourceName(channel))
        {
            return new DatabaseValidationFailed("Channel names use 1–96 letters, digits, underscores, colons or hyphens.");
        }

        if (eventName.Length is 0 or > MessagingText.MaxNameLength)
        {
            return new DatabaseValidationFailed("Enter an event name up to 96 characters.");
        }

        if (!TryParseJsonPayload(input.Data, out var data, out var error))
        {
            return new DatabaseValidationFailed(error!);
        }

        return await sdk.Database(projectId, input.Database).Channel(channel).BroadcastAsync(eventName, data, cancellationToken) switch
        {
            ChannelPublished => new DatabaseMutated(
                input.Database,
                "Event published",
                $"Published {eventName} to {channel}."),
            ApiFailure failure => new DatabaseApiFailed(input.Database, failure),
        };
    }

    private static bool TryParseJsonPayload(string rawInput, out JsonElement payload, out string? error)
    {
        var raw = rawInput.Trim();
        if (raw.Length == 0)
        {
            raw = "null";
        }

        if (System.Text.Encoding.UTF8.GetByteCount(raw) > MaxPayloadBytes)
        {
            payload = default;
            error = "Keep the payload under 64 KiB.";
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(raw, MessagingJsonParseOptions);
            payload = document.RootElement.Clone();
            error = null;
            return true;
        }
        catch (JsonException)
        {
            payload = default;
            error = "The payload must be valid JSON.";
            return false;
        }
    }

    private static bool TryBounded(string raw, int min, int max, int fallback, out int value)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            value = fallback;
            return true;
        }

        return int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value) && value >= min && value <= max;
    }
}
