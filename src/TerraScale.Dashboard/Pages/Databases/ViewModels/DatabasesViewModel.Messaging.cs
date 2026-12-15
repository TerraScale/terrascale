using System.Globalization;
using System.Text.Json;
using TerraScale.Dashboard.Pages.Databases.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Databases.ViewModels;

public sealed partial class DatabasesViewModel
{
    private static readonly JsonDocumentOptions BroadcastParseOptions = new() { MaxDepth = 64 };

    private const int MaxBroadcastBytes = 64 * 1024;

    internal static async Task<QueueOverview> QueuesAsync(DatabaseClient db, CancellationToken cancellationToken) =>
        await db.ListQueuesAsync(cancellationToken) switch
        {
            QueueListResponse list => await WithDeadLettersAsync(
                db,
                [.. list.Queues.OrderByDescending(static queue => queue.Dead > 0).ThenBy(static queue => queue.Name, StringComparer.Ordinal)],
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
                [.. list.Channels.OrderByDescending(static channel => channel.Subscribers).ThenBy(static channel => channel.Name, StringComparer.Ordinal)],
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

        var raw = input.Data.Trim();
        if (raw.Length == 0)
        {
            raw = "null";
        }

        if (System.Text.Encoding.UTF8.GetByteCount(raw) > MaxBroadcastBytes)
        {
            return new DatabaseValidationFailed("Keep the payload under 64 KiB.");
        }

        JsonElement data;
        try
        {
            using var document = JsonDocument.Parse(raw, BroadcastParseOptions);
            data = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return new DatabaseValidationFailed("The payload must be valid JSON.");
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
