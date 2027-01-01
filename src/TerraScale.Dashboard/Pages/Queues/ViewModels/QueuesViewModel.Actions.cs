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
    private const int MaxPayloadBytes = 256 * 1024;
    private const int MaxDelaySeconds = 7 * 86_400;
    private const int MaxExpirySeconds = 14 * 86_400;
    private const int MaxSignatureLength = 240;
    private static readonly JsonDocumentOptions ParseOptions = new() { MaxDepth = 64 };

    public static async ValueTask<QueueActionOutcome> ConfigureAsync(
        TerraScaleClient sdk,
        string projectId,
        string database,
        string queue,
        string maxAttemptsRaw,
        string visibilityRaw,
        CancellationToken cancellationToken,
        bool resetNewForm = true,
        QueueLimitFields? limits = null)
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

        var configuration = new QueueConfiguration(MaxAttempts: attempts, VisibilitySeconds: visibility);
        if (limits is not null)
        {
            switch (WithLimits(configuration, limits))
            {
                case QueueConfiguration extended:
                    configuration = extended;
                    break;
                case QueueActionInvalid invalid:
                    return invalid;
            }
        }

        return await sdk.Database(projectId, database).Queue(queue).ConfigureAsync(configuration, cancellationToken) switch
        {
            QueueStats stats => new QueueActionSuccess(
                "Queue saved",
                $"{stats.Name} now uses {QueueText.Limits(stats)}.",
                database,
                stats.Name,
                resetNewForm ? QueuesRoutes.NewFormId : null),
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
        string priorityRaw,
        string expiryRaw,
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

        TimeSpan? delay = null;
        if (delayRaw.Trim() is { Length: > 0 } trimmedDelay)
        {
            if (!int.TryParse(trimmedDelay, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) || seconds is < 0 or > MaxDelaySeconds)
            {
                return new QueueActionInvalid("Delay must be between 0 and 604,800 seconds (7 days).");
            }

            if (seconds > 0)
            {
                delay = TimeSpan.FromSeconds(seconds);
            }
        }

        if (!TryNumber(priorityRaw, 0, 9, out var priority))
        {
            return new QueueActionInvalid("Priority must be between 0 and 9.");
        }

        if (priority is > 0 && group.Trim().Length > 0)
        {
            return new QueueActionInvalid("Messages in a group are delivered in order, so they cannot have a priority.");
        }

        if (!TryNumber(expiryRaw, 1, MaxExpirySeconds, out var expiry))
        {
            return new QueueActionInvalid("Expiry must be between 1 and 1,209,600 seconds (14 days).");
        }

        var options = new QueueSendOptions(
            Delay: delay,
            DeduplicationId: deduplicationId.Trim() is { Length: > 0 } d ? d : null,
            Group: group.Trim() is { Length: > 0 } g ? g : null)
        {
            Priority = priority is > 0 ? priority : null,
            ExpiresIn = expiry is { } expirySeconds ? TimeSpan.FromSeconds(expirySeconds) : null,
        };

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
        for (var page = 0; page < 10; page++)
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
        string olderThanDays,
        string limit,
        string confirmName,
        CancellationToken cancellationToken)
    {
        if (database.Length == 0 || !QueueText.IsName(queue))
        {
            return new QueueActionInvalid("Select a queue.");
        }

        var byAge = state == "dead-by-age";
        if (!byAge && (!QueueText.IsPurgeableState(state) || olderThanDays.Length > 0 || limit.Length > 0))
        {
            return new QueueActionInvalid("Only ready, delayed, or dead messages can be purged.");
        }

        if (!string.Equals(queue, confirmName.Trim(), StringComparison.Ordinal))
        {
            return new QueueActionInvalid($"Type {queue} to confirm purge.");
        }

        var client = sdk.Database(projectId, database).Queue(queue);
        if (byAge)
        {
            if (!int.TryParse(olderThanDays, NumberStyles.None, CultureInfo.InvariantCulture, out var days) || days is < 1 or > 366)
            {
                return new QueueActionInvalid("Choose an age between 1 and 366 days.");
            }
            if (!int.TryParse(limit, NumberStyles.None, CultureInfo.InvariantCulture, out var batchSize) || batchSize is < 1 or > 100_000)
            {
                return new QueueActionInvalid("Choose a limit between 1 and 100,000 messages.");
            }
            return await client.PurgeDeadAsync(TimeSpan.FromDays(days), batchSize, cancellationToken) switch
            {
                QueuePurgeResponse r => new QueueActionSuccess(
                    "Dead letters purged",
                    $"Removed {DashboardFormat.Count(r.Purged)} from {queue}." + (r.More ? " More may remain. Repeat to remove another batch." : string.Empty),
                    database,
                    queue),
                ApiFailure failure => new QueueActionApiError(failure),
            };
        }

        return await client.PurgeAsync(state, cancellationToken) switch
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
        var raw = lastError ?? deadReason;
        if (string.Equals(NormalizeSignature(raw), signature, StringComparison.Ordinal))
        {
            return true;
        }

        if (string.Equals(NormalizeSignature(raw), signature, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var legacyRaw = string.IsNullOrWhiteSpace(lastError) ? deadReason ?? "unknown" : lastError.Trim();
        var line = legacyRaw.Split('\n', 2)[0].Trim();
        if (line.Length > 180)
        {
            line = line[..180];
        }

        return string.Equals(line, signature, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeSignature(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "Unknown error";
        }

        var value = raw.Trim();
        if (value.Length > 512)
        {
            value = value[..512];
        }

        value = IsoTimestampRegex().Replace(value, "<ts>");
        value = EmailRegex().Replace(value, "<email>");
        value = UuidRegex().Replace(value, "<id>");
        value = IpRegex().Replace(value, "<ip>");
        value = HexTokenRegex().Replace(value, "<id>");
        value = PrefixedIdRegex().Replace(value, "<id>");
        value = NumberRegex().Replace(value, "<num>");
        value = WhitespaceRegex().Replace(value, " ").Trim();
        if (value.Length > MaxSignatureLength)
        {
            return value[..MaxSignatureLength];
        }

        return value.Length == 0 ? "Unknown error" : value;
    }

    [GeneratedRegex(@"\b\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:Z|[+-]\d{2}:?\d{2})?\b", RegexOptions.CultureInvariant)]
    private static partial Regex IsoTimestampRegex();

    [GeneratedRegex(@"\b[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}\b", RegexOptions.CultureInvariant)]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b", RegexOptions.CultureInvariant)]
    private static partial Regex UuidRegex();

    [GeneratedRegex(@"\b(?:\d{1,3}\.){3}\d{1,3}\b", RegexOptions.CultureInvariant)]
    private static partial Regex IpRegex();

    [GeneratedRegex(@"\b(?:0x)?[0-9a-fA-F]{12,}\b", RegexOptions.CultureInvariant)]
    private static partial Regex HexTokenRegex();

    [GeneratedRegex(@"\b[a-z]{2,12}_[A-Za-z0-9]{10,}\b", RegexOptions.CultureInvariant)]
    private static partial Regex PrefixedIdRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9])\d+(?:\.\d+)?", RegexOptions.CultureInvariant)]
    private static partial Regex NumberRegex();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();
}
