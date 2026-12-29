using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using TerraScale.Dashboard.Pages.Queues.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Queues.ViewModels;

public readonly record struct QueueActionSuccess(string Title, string Message, string Database, string Queue, string? ResetFormId = null, bool Deleted = false);
public readonly record struct QueueActionInvalid(string Message);
public readonly record struct QueueActionApiError(ApiFailure Failure);
public readonly union QueueActionOutcome(QueueActionSuccess, QueueActionInvalid, QueueActionApiError);

public sealed partial class QueuesViewModel
{
    private const int MaxPayloadBytes = 64 * 1024;
    private static readonly JsonDocumentOptions ParseOptions = new() { MaxDepth = 64 };

    public static async ValueTask<QueueActionOutcome> ConfigureAsync(
        TerraScaleClient sdk,
        string projectId,
        string database,
        string queue,
        string maxAttemptsRaw,
        string visibilityRaw,
        CancellationToken cancellationToken)
    {
        if (database.Length == 0)
        {
            return new QueueActionInvalid("Select a database.");
        }

        if (!QueueText.IsName(queue))
        {
            return new QueueActionInvalid("Queue names use 1 to 96 letters, digits, underscores, colons, or hyphens.");
        }

        if (!int.TryParse(maxAttemptsRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var attempts) || attempts is < 1 or > 100)
        {
            return new QueueActionInvalid("Max attempts must be between 1 and 100.");
        }

        if (!int.TryParse(visibilityRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var visibility) || visibility is < 1 or > 3600)
        {
            return new QueueActionInvalid("Visibility timeout must be between 1 and 3,600 seconds.");
        }

        return await sdk.Database(projectId, database).Queue(queue).ConfigureAsync(new QueueConfiguration(MaxAttempts: attempts, VisibilitySeconds: visibility), cancellationToken) switch
        {
            QueueStats stats => new QueueActionSuccess(
                "Queue saved",
                $"{stats.Name} now uses {QueueText.Attempts(stats.MaxAttempts)} and a {QueueText.Visibility(stats.VisibilitySeconds)} lease.",
                database,
                stats.Name,
                QueuesRoutes.NewFormId),
            ApiFailure failure => new QueueActionApiError(failure),
        };
    }

    public static async ValueTask<QueueActionOutcome> SendAsync(
        TerraScaleClient sdk,
        string projectId,
        string database,
        string queue,
        string bodyRaw,
        string delayRaw,
        string group,
        string deduplicationId,
        CancellationToken cancellationToken)
    {
        if (database.Length == 0)
        {
            return new QueueActionInvalid("Select a database.");
        }

        if (!QueueText.IsName(queue))
        {
            return new QueueActionInvalid("Queue names use 1 to 96 letters, digits, underscores, colons, or hyphens.");
        }

        if (bodyRaw.Length > MaxPayloadBytes)
        {
            return new QueueActionInvalid("Message body must be 64 KiB or smaller.");
        }

        JsonElement body;
        try
        {
            using var doc = JsonDocument.Parse(bodyRaw, ParseOptions);
            body = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return new QueueActionInvalid("Message body must be valid JSON.");
        }

        TimeSpan? delay = null;
        if (delayRaw.Trim() is { Length: > 0 } trimmedDelay)
        {
            if (!int.TryParse(trimmedDelay, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) || seconds is < 0 or > 86400)
            {
                return new QueueActionInvalid("Delay must be between 0 and 86,400 seconds.");
            }

            if (seconds > 0)
            {
                delay = TimeSpan.FromSeconds(seconds);
            }
        }

        var options = delay is not null || group.Trim().Length > 0 || deduplicationId.Trim().Length > 0
            ? new QueueSendOptions(
                Delay: delay,
                DeduplicationId: deduplicationId.Trim() is { Length: > 0 } d ? d : null,
                Group: group.Trim() is { Length: > 0 } g ? g : null)
            : null;

        return await sdk.Database(projectId, database).Queue(queue).SendAsync(body, options, cancellationToken) switch
        {
            QueueSent receipt => new QueueActionSuccess(
                receipt.Duplicate ? "Duplicate ignored" : "Message sent",
                receipt.Duplicate ? $"{queue} already received this deduplication ID ({QueueText.ShortMessageId(receipt.Id)})." : $"Enqueued {QueueText.ShortMessageId(receipt.Id)} into {queue}.",
                database,
                queue,
                QueuesRoutes.SendFormId),
            ApiFailure failure => new QueueActionApiError(failure),
        };
    }

    public static async ValueTask<QueueActionOutcome> ReplayOneAsync(
        TerraScaleClient sdk,
        string projectId,
        string database,
        string queue,
        string messageId,
        CancellationToken cancellationToken)
    {
        if (database.Length == 0 || !QueueText.IsName(queue) || messageId.Trim().Length == 0)
        {
            return new QueueActionInvalid("Select a dead letter to replay.");
        }

        return await sdk.Database(projectId, database).Queue(queue).ReplayAsync(messageId.Trim(), cancellationToken) switch
        {
            QueueReplayResponse r => new QueueActionSuccess(
                "Message replayed",
                r.Replayed > 0 ? $"Moved {QueueText.ShortMessageId(messageId)} back to ready." : "Message was no longer in dead letters.",
                database,
                queue),
            ApiFailure failure => new QueueActionApiError(failure),
        };
    }

    public static async ValueTask<QueueActionOutcome> ReplaySelectedAsync(
        TerraScaleClient sdk,
        string projectId,
        string database,
        string queue,
        string messageIdsRaw,
        CancellationToken cancellationToken)
    {
        var ids = messageIdsRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)
            .Take(100)
            .ToArray();
        if (database.Length == 0 || !QueueText.IsName(queue) || ids.Length == 0)
        {
            return new QueueActionInvalid("Select at least one dead letter to replay.");
        }

        return await sdk.Database(projectId, database).Queue(queue).ReplayAsync(ids, cancellationToken) switch
        {
            QueueReplayResponse r => new QueueActionSuccess(
                "Dead letters replayed",
                $"Moved {DashboardFormat.Count(r.Replayed)} {(r.Replayed == 1 ? "message" : "messages")} back to ready.",
                database,
                queue),
            ApiFailure failure => new QueueActionApiError(failure),
        };
    }

    public static async ValueTask<QueueActionOutcome> ReplayGroupAsync(
        TerraScaleClient sdk,
        string projectId,
        string database,
        string queue,
        string signature,
        CancellationToken cancellationToken)
    {
        if (database.Length == 0 || !QueueText.IsName(queue) || signature.Length == 0)
        {
            return new QueueActionInvalid("Select an error group to replay.");
        }

        var client = sdk.Database(projectId, database).Queue(queue);
        var ids = new List<string>();
        string? cursor = null;
        for (var page = 0; page < 5; page++)
        {
            switch (await client.ListMessagesAsync(new QueueBrowseOptions(QueueText.DeadState, 100, cursor), cancellationToken))
            {
                case QueueMessagesResponse response:
                    foreach (var message in response.Messages)
                    {
                        if (MatchesErrorSignature(message.LastError, message.DeadReason, signature))
                        {
                            ids.Add(message.Id);
                        }
                    }

                    cursor = response.NextCursor;
                    break;
                case ApiFailure failure:
                    return new QueueActionApiError(failure);
            }

            if (cursor is null)
            {
                break;
            }
        }

        if (ids.Count == 0)
        {
            return new QueueActionInvalid("No matching dead letters remain on the scanned pages.");
        }

        long totalReplayed = 0;
        for (var offset = 0; offset < ids.Count; offset += 100)
        {
            var chunk = ids.Skip(offset).Take(100).ToArray();
            switch (await client.ReplayAsync(chunk, cancellationToken))
            {
                case QueueReplayResponse response:
                    totalReplayed += response.Replayed;
                    break;
                case ApiFailure failure:
                    return new QueueActionApiError(failure);
            }
        }

        return new QueueActionSuccess(
            "Error group replayed",
            $"Moved {DashboardFormat.Count(totalReplayed)} matching {(totalReplayed == 1 ? "message" : "messages")} back to ready.",
            database,
            queue);
    }

    public static async ValueTask<QueueActionOutcome> ReplayAllAsync(
        TerraScaleClient sdk,
        string projectId,
        string database,
        string queue,
        CancellationToken cancellationToken)
    {
        if (database.Length == 0 || !QueueText.IsName(queue))
        {
            return new QueueActionInvalid("Select a queue.");
        }

        return await sdk.Database(projectId, database).Queue(queue).ReplayAllAsync(cancellationToken) switch
        {
            QueueReplayResponse r => new QueueActionSuccess(
                "All dead letters replayed",
                $"Moved {DashboardFormat.Count(r.Replayed)} {(r.Replayed == 1 ? "message" : "messages")} back to ready.",
                database,
                queue),
            ApiFailure failure => new QueueActionApiError(failure),
        };
    }

    public static async ValueTask<QueueActionOutcome> PurgeAsync(
        TerraScaleClient sdk,
        string projectId,
        string database,
        string queue,
        string state,
        string confirmName,
        CancellationToken cancellationToken)
    {
        if (database.Length == 0 || !QueueText.IsName(queue))
        {
            return new QueueActionInvalid("Select a queue.");
        }

        if (!QueueText.IsPurgeableState(state))
        {
            return new QueueActionInvalid("Only ready, delayed, or dead messages can be purged.");
        }

        if (!string.Equals(queue, confirmName.Trim(), StringComparison.Ordinal))
        {
            return new QueueActionInvalid($"Type {queue} to confirm purge.");
        }

        return await sdk.Database(projectId, database).Queue(queue).PurgeAsync(state, cancellationToken) switch
        {
            QueuePurgeResponse r => new QueueActionSuccess(
                "Messages purged",
                $"Removed {DashboardFormat.Count(r.Purged)} {state} {(r.Purged == 1 ? "message" : "messages")} from {queue}.",
                database,
                queue),
            ApiFailure failure => new QueueActionApiError(failure),
        };
    }

    public static async ValueTask<QueueActionOutcome> DeleteAsync(
        TerraScaleClient sdk,
        string projectId,
        string database,
        string queue,
        bool force,
        string confirmName,
        CancellationToken cancellationToken)
    {
        if (database.Length == 0 || !QueueText.IsName(queue))
        {
            return new QueueActionInvalid("Select a queue.");
        }

        if (!string.Equals(queue, confirmName.Trim(), StringComparison.Ordinal))
        {
            return new QueueActionInvalid($"Type {queue} to confirm delete.");
        }

        return await sdk.Database(projectId, database).Queue(queue).DeleteAsync(force, cancellationToken) switch
        {
            QueueDeletedResponse => new QueueActionSuccess(
                "Queue deleted",
                $"Deleted {queue} from {database}.",
                database,
                queue,
                Deleted: true),
            ApiFailure failure => new QueueActionApiError(failure),
        };
    }

    private static bool MatchesErrorSignature(string? lastError, string? deadReason, string signature)
    {
        var raw = ErrorSignature(lastError, deadReason);
        if (string.Equals(raw, signature, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var normalized = NormalizeSignature(raw);
        return string.Equals(normalized, signature, StringComparison.OrdinalIgnoreCase);
    }

    private static string ErrorSignature(string? lastError, string? deadReason)
    {
        var raw = string.IsNullOrWhiteSpace(lastError) ? deadReason ?? "unknown" : lastError.Trim();
        var line = raw.Split('\n', 2)[0].Trim();
        return line.Length > 180 ? line[..180] : line;
    }

    private static string NormalizeSignature(string raw)
    {
        var text = IpRegex().Replace(raw, "<ip>");
        text = UuidRegex().Replace(text, "<id>");
        text = UlidRegex().Replace(text, "<id>");
        text = NumberRegex().Replace(text, "<num>");
        return text;
    }

    [GeneratedRegex(@"\b\d{1,3}(?:\.\d{1,3}){3}\b")]
    private static partial Regex IpRegex();

    [GeneratedRegex(@"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b")]
    private static partial Regex UuidRegex();

    [GeneratedRegex(@"\b[0-9A-HJKMNP-TV-Z]{26}\b", RegexOptions.IgnoreCase)]
    private static partial Regex UlidRegex();

    [GeneratedRegex(@"\d+")]
    private static partial Regex NumberRegex();
}
