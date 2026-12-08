using TerraScale.Engine;
using TerraScale.Engine.Replication;

namespace TerraScale.Server.Features.Webhooks;

public sealed partial class WebhookEventBridge
{
    public static readonly TimeSpan BehindLogInterval = TimeSpan.FromMinutes(5);

    private readonly Dictionary<string, (long RestoreEpoch, long Seq)> _ahead = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _pendingSince = new(StringComparer.Ordinal);
    private DateTimeOffset _behindLoggedAt = DateTimeOffset.MinValue;

    private long? AheadOf(LocalConsumerPosition position, bool rewinding)
    {
        if (rewinding || takeover.IsSettled())
        {
            _ahead.Remove(position.DatabaseKey);
            return null;
        }

        if (_ahead.TryGetValue(position.DatabaseKey, out var ahead)
            && ahead.RestoreEpoch == position.RestoreEpoch
            && ahead.Seq > (position.Mark?.Seq ?? 0))
        {
            return ahead.Seq;
        }

        _ahead.Remove(position.DatabaseKey);
        return null;
    }

    private static void Own(List<NewWebhookDelivery> deliveries, Dictionary<string, int> entryOf, int from, int entry)
    {
        for (var i = from; i < deliveries.Count; i++)
        {
            entryOf[deliveries[i].Id] = entry;
        }
    }

    private async ValueTask<OutboxStep> QueueScannedAsync(
        LocalConsumerPosition position,
        IReadOnlyList<OpLogEntry> entries,
        List<NewWebhookDelivery> deliveries,
        Dictionary<string, int> entryOf,
        string state,
        bool hasMore,
        bool ahead,
        bool rewinding,
        CancellationToken cancellationToken,
        long tailSeq = 0)
    {
        if (await DropRecordedAsync(deliveries, _bridgeStartedAt, cancellationToken) is { } dropFailure)
        {
            return RetryLater(dropFailure.Message);
        }

        var cutoff = time.GetUtcNow() - WebhookTakeover.Grace;
        int? held = null;
        if (deliveries.Count > 0 && !takeover.IsSettled())
        {
            foreach (var delivery in deliveries)
            {
                if (Ulid.Parse(delivery.Id).Time <= cutoff && entryOf[delivery.Id] is var entry && (held is not { } first || entry < first))
                {
                    held = entry;
                }
            }
        }

        if (held is null && !ahead)
        {
            if (await EnqueueScannedAsync(deliveries, cancellationToken) is { } failed)
            {
                return RetryLater(failed.Message);
            }

            return !hasMore && tailSeq > (entries.Count > 0 ? entries[^1].Seq : position.Mark?.Seq ?? 0)
                ? await AdvanceToAsync(position, tailSeq, null, state, false, cancellationToken)
                : await AdvanceCursorAsync(position, entries, state, hasMore, cancellationToken);
        }

        List<NewWebhookDelivery> fresh = held is null ? deliveries : [.. deliveries.Where(delivery => Ulid.Parse(delivery.Id).Time > cutoff)];
        if (await EnqueueScannedAsync(fresh, cancellationToken) is { } freshFailure)
        {
            return RetryLater(freshFailure.Message);
        }

        if (!ahead && held is { } boundary && boundary > 0)
        {
            OutboxStep? stop = await AdvanceCursorAsync(position, [.. entries.Take(boundary)], state, false, cancellationToken) switch
            {
                OutboxDone => null,
                OutboxMore more => more,
                OutboxRetry retry => retry,
            };
            if (stop is { } stopped)
            {
                return stopped;
            }
        }

        var reached = entries.Count > 0 ? entries[^1].Seq : tailSeq;
        if (reached > (position.Mark?.Seq ?? 0))
        {
            _ahead[position.DatabaseKey] = (position.RestoreEpoch, reached);
        }

        if (hasMore && !(rewinding && held == 0))
        {
            return new OutboxMore();
        }

        return new OutboxRetry();
    }

    private async ValueTask<WebhookStorageFailure?> EnqueueScannedAsync(List<NewWebhookDelivery> deliveries, CancellationToken cancellationToken)
    {
        if (deliveries.Count == 0)
        {
            return null;
        }

        return await EnqueueDeliveriesAsync(deliveries, cancellationToken) switch
        {
            WebhookDeliveriesInserted => store.SyncDeliveriesToDisk(),
            WebhookStorageFailure failure => failure,
        };
    }

    private void NoteProgress(string databaseKey, OutboxStep step, DateTimeOffset now)
    {
        _ = step switch
        {
            OutboxDone => _pendingSince.Remove(databaseKey),
            OutboxMore => _pendingSince.TryAdd(databaseKey, now),
            OutboxRetry => _pendingSince.TryAdd(databaseKey, now),
        };
    }

    private void WarnIfBehind(DateTimeOffset now)
    {
        var limit = ReplayMargin / 2;
        if (now - _behindLoggedAt < BehindLogInterval)
        {
            return;
        }

        var behind = _pendingSince.Where(pair => now - pair.Value >= limit).OrderBy(static pair => pair.Value).ToArray();
        if (behind.Length == 0)
        {
            return;
        }

        _behindLoggedAt = now;
        LogOutboxBehind(logger, behind.Length, behind[0].Key, behind[0].Value, ReplayMargin);
    }

    [LoggerMessage(EventId = 7729, Level = LogLevel.Warning, Message = "Webhook outbox has been held or behind on {Count} databases, the oldest {Database} since {Since}; if this node fails for good while an event waits longer than {Margin}, no peer queues a delivery for it")]
    private static partial void LogOutboxBehind(ILogger logger, int count, string database, DateTimeOffset since, TimeSpan margin);
}
