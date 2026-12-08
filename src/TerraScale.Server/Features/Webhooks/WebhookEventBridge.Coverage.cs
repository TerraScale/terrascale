using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Webhooks;

public sealed partial class WebhookEventBridge
{
    public static readonly TimeSpan UpgradeOverlap = TimeSpan.FromHours(1);

    public static readonly TimeSpan CoverInterval = TimeSpan.FromMinutes(1);

    public static readonly TimeSpan RecordedSkew = TimeSpan.FromMinutes(1);

    public const int MaxCoverPagesPerPass = 16;

    private readonly Dictionary<(string Database, string Origin), OpLogStart> _covered = [];
    private DateTimeOffset _nextCoverAt = DateTimeOffset.MinValue;
    private DateTimeOffset _olderLoggedAt = DateTimeOffset.MinValue;
    private long _olderRecorded;

    private async ValueTask CoverSilentOriginsSafelyAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        if (now < _nextCoverAt)
        {
            return;
        }

        _nextCoverAt = now + CoverInterval;
        try
        {
            await CoverSilentOriginsAsync(now, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogProcessFailed(logger, ex);
        }
    }

    private async ValueTask CoverSilentOriginsAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        HashSet<string> silent = [.. takeover.KnownOrigins().Where(origin => takeover.MayCoverOps(origin, now))];
        foreach (var key in _covered.Keys.Where(key => !silent.Contains(key.Origin)).ToArray())
        {
            _covered.Remove(key);
        }

        foreach (var origin in silent.Order(StringComparer.Ordinal))
        {
            var more = await CoverSystemAsync(origin, cancellationToken);
            foreach (var key in engine.ListDatabaseKeys())
            {
                if (TryParseDatabaseKey(key, out var projectId, out var database)
                    && _projects.TryGetValue(projectId, out var project)
                    && project.OpLogHooks.Length > 0)
                {
                    more |= await CoverProjectDatabaseAsync(key, projectId, database, project, origin, cancellationToken);
                }
            }

            if (more)
            {
                _nextCoverAt = now;
            }
        }
    }

    private async ValueTask<bool> CoverProjectDatabaseAsync(
        string databaseKey,
        string projectId,
        string database,
        OutboxProject project,
        string origin,
        CancellationToken cancellationToken)
    {
        for (var page = 0; page < MaxCoverPagesPerPass; page++)
        {
            if (await CoverStartAsync(databaseKey, origin, cancellationToken) is not { } start)
            {
                return false;
            }

            var pulled = await engine.PullLocalOpLogBatchAsync(databaseKey, start.AfterSeq, OpLogPageSize, ReplicationCompression.PullPagePayloadBytes(engine.MaxDocumentBytes), cancellationToken);
            var batch = pulled switch
            {
                OpLogBatch found => found,
                DatabaseNotLocal => null,
                TerraScale.Engine.StorageFailure failure => FailedBatch(failure.Detail),
            };
            if (batch is null)
            {
                return false;
            }

            if (batch.RestoreEpoch != start.RestoreEpoch)
            {
                _covered.Remove((databaseKey, origin));
                return true;
            }

            var now = time.GetUtcNow();
            var entries = Settled(batch.Entries, origin, now);
            var floor = ReplayFloor(now);
            var deliveries = new List<NewWebhookDelivery>();
            foreach (var entry in entries)
            {
                if (AdmitFrom(entry, origin, floor) is { } occurredAt && MapProjectEntry(database, entry) is { } mapped)
                {
                    AddOpLogDeliveries(deliveries, project.OpLogHooks, projectId, entry, mapped, occurredAt);
                }
            }

            if (!await QueueCoveredAsync(deliveries, origin, cancellationToken))
            {
                return false;
            }

            if (entries.Count > 0)
            {
                _covered[(databaseKey, origin)] = start with { AfterSeq = entries[^1].Seq };
            }

            if (!batch.HasMore || entries.Count < batch.Entries.Count)
            {
                return false;
            }
        }

        return true;
    }

    private async ValueTask<bool> CoverSystemAsync(string origin, CancellationToken cancellationToken)
    {
        for (var page = 0; page < MaxCoverPagesPerPass; page++)
        {
            if (await CoverStartAsync(SystemStore.SystemDb, origin, cancellationToken) is not { } start)
            {
                return false;
            }

            var read = await engine.ReadChangeFeedSinceAsync(SystemStore.SystemDb, DatabasesCollection, start.AfterSeq, OpLogPageSize, cancellationToken);
            var entries = read switch
            {
                IReadOnlyList<OpLogEntry> found => found,
                TerraScale.Engine.StorageFailure failure => FailedEntries(failure.Detail),
            };
            if (entries is null)
            {
                return false;
            }

            var now = time.GetUtcNow();
            var settled = Settled(entries, origin, now);
            var floor = ReplayFloor(now);
            var deliveries = new List<NewWebhookDelivery>();
            foreach (var entry in settled)
            {
                if (string.Equals(entry.Kind, OpLogKinds.DocumentInsert, StringComparison.Ordinal)
                    && AdmitFrom(entry, origin, floor) is { } occurredAt
                    && MapDatabaseCreated(entry) is { } created
                    && _projects.TryGetValue(created.ProjectId, out var project))
                {
                    AddOpLogDeliveries(deliveries, project.DatabaseCreatedHooks, created.ProjectId, entry, created.Event, occurredAt);
                }
            }

            if (!await QueueCoveredAsync(deliveries, origin, cancellationToken))
            {
                return false;
            }

            if (settled.Count > 0)
            {
                _covered[(SystemStore.SystemDb, origin)] = start with { AfterSeq = settled[^1].Seq };
            }

            if (entries.Count < OpLogPageSize || settled.Count < entries.Count)
            {
                return false;
            }
        }

        return true;
    }

    private async ValueTask<OpLogStart?> CoverStartAsync(string databaseKey, string origin, CancellationToken cancellationToken)
    {
        if (_covered.TryGetValue((databaseKey, origin), out var known))
        {
            return known;
        }

        var found = await engine.FindOriginOpLogStartAsync(databaseKey, origin, SeekFrom(takeover.LastHeard(origin) - ReplayMargin), cancellationToken);
        var start = found switch
        {
            OpLogStart located => located,
            DatabaseNotLocal => null,
            TerraScale.Engine.StorageFailure failure => FailedStart(failure.Detail),
        };
        if (start is { } resolved)
        {
            _covered[(databaseKey, origin)] = resolved;
        }

        return start;
    }

    private async ValueTask<bool> QueueCoveredAsync(List<NewWebhookDelivery> deliveries, string origin, CancellationToken cancellationToken)
    {
        if (deliveries.Count == 0)
        {
            return true;
        }

        if (await DropRecordedAsync(deliveries, time.GetUtcNow() + ReplayMargin, cancellationToken) is { } dropFailure)
        {
            return Failed(dropFailure.Message);
        }

        var queued = await EnqueueDeliveriesAsync(deliveries, cancellationToken);
        return queued switch
        {
            WebhookDeliveriesInserted inserted => CoveredQueued(inserted, origin),
            WebhookStorageFailure failure => Failed(failure.Message),
        };
    }

    private bool CoveredQueued(WebhookDeliveriesInserted inserted, string origin)
    {
        if (inserted.Inserted > 0)
        {
            var silentSince = takeover.LastHeard(origin);
            LogCovered(logger, inserted.Inserted, origin, silentSince);
        }

        return true;
    }

    private async ValueTask<WebhookStorageFailure?> DropRecordedAsync(List<NewWebhookDelivery> deliveries, DateTimeOffset recordedBy, CancellationToken cancellationToken)
    {
        var groups = deliveries
            .Select(static delivery => (Delivery: delivery, OccurredAt: Ulid.Parse(delivery.Id).Time))
            .Where(pair => pair.OccurredAt < recordedBy)
            .GroupBy(static pair => pair.Delivery.WebhookId, StringComparer.Ordinal)
            .ToArray();
        foreach (var group in groups)
        {
            HashSet<string> eventIds = [.. group.Select(static pair => pair.Delivery.EventId)];
            var from = group.Min(static pair => pair.OccurredAt) - RecordedSkew;
            var listed = await store.ListEventRowsAsync(group.Key, eventIds, from, recordedBy + RecordedSkew, cancellationToken);
            var rows = listed switch
            {
                IReadOnlyList<WebhookEventRow> found => found,
                WebhookStorageFailure => null,
            };
            if (rows is null)
            {
                return listed is WebhookStorageFailure storageFailure ? storageFailure : null;
            }

            HashSet<string> recorded = [.. rows.Select(static row => row.EventId)];
            _olderRecorded += rows.Count(row => !WebhookPayloads.IsDeterministic(row.Id, group.Key, row.EventId));
            deliveries.RemoveAll(delivery => string.Equals(delivery.WebhookId, group.Key, StringComparison.Ordinal) && recorded.Contains(delivery.EventId));
        }

        var now = time.GetUtcNow();
        if (_olderRecorded > 0 && now - _olderLoggedAt >= CoverInterval)
        {
            _olderLoggedAt = now;
            LogOlderBuildRows(logger, _olderRecorded);
        }

        return null;
    }

    private static IReadOnlyList<OpLogEntry> Settled(IReadOnlyList<OpLogEntry> entries, string origin, DateTimeOffset now)
    {
        var cutoff = now - WebhookTakeover.Grace;
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (string.Equals(entry.OriginNode, origin, StringComparison.Ordinal)
                && (ParseCommittedAt(entry.CreatedAt) ?? now) > cutoff)
            {
                return [.. entries.Take(i)];
            }
        }

        return entries;
    }

    private bool WaitsForSettle(List<NewWebhookDelivery> deliveries)
    {
        var cutoff = time.GetUtcNow() - WebhookTakeover.Grace;
        return deliveries.Exists(delivery => Ulid.Parse(delivery.Id).Time <= cutoff) && !takeover.IsSettled();
    }

    private DateTimeOffset? AdmitFrom(OpLogEntry entry, string origin, DateTimeOffset floor)
    {
        if (!string.Equals(entry.OriginNode, origin, StringComparison.Ordinal))
        {
            return null;
        }

        var occurredAt = ParseCommittedAt(entry.CreatedAt) ?? time.GetUtcNow();
        return occurredAt >= floor ? occurredAt : null;
    }

    private OpLogBatch? FailedBatch(string detail)
    {
        LogStorageFailed(logger, detail);
        return null;
    }

    private IReadOnlyList<OpLogEntry>? FailedEntries(string detail)
    {
        LogStorageFailed(logger, detail);
        return null;
    }

    private OpLogStart? FailedStart(string detail)
    {
        LogStorageFailed(logger, detail);
        return null;
    }

    [LoggerMessage(EventId = 7722, Level = LogLevel.Warning, Message = "Queued {Count} webhook deliveries for events committed on node {Origin}, which has recorded no delivery since {SilentSince}")]
    private static partial void LogCovered(ILogger logger, int count, string origin, DateTimeOffset silentSince);

    [LoggerMessage(EventId = 7723, Level = LogLevel.Warning, Message = "Skipped {Count} webhook events so far that an older build already queued (upgrade from it or a rollback to it ran here); their deliveries stay as that build created them")]
    private static partial void LogOlderBuildRows(ILogger logger, long count);
}
