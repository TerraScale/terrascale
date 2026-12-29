using System.Text.Json;
using TerraScale.Dashboard.Pages.Databases.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Databases.ViewModels;

public sealed partial class DatabasesViewModel
{
    private static readonly JsonDocumentOptions MessagingJsonParseOptions = new() { MaxDepth = 64 };

    private const int MaxPayloadBytes = 64 * 1024;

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
}
