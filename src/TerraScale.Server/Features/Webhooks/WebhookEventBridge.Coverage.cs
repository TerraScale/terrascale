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
    private readonly HashSet<(string Database, string Origin)> _compactedWarned = [];
    private DateTimeOffset _nextCoverAt = DateTimeOffset.MinValue;
    private DateTimeOffset _olderLoggedAt = DateTimeOffset.MinValue;
    private long _olderRecorded;
    private long _olderLogged;
    private int _coverSoon;

    private async ValueTask CoverSilentOriginsSafelyAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        if (Interlocked.Exchange(ref _coverSoon, 0) == 1)
        {
            _nextCoverAt = now;
        }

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

        foreach (var key in _compactedWarned.Where(key => !silent.Contains(key.Origin)).ToArray())
        {
            _compactedWarned.Remove(key);
        }

        DateTimeOffset? earliest = null;
        var more = false;
        foreach (var origin in silent.Order(StringComparer.Ordinal))
        {
            if (await CoverWindowAsync(origin, cancellationToken) is not { } window)
            {
                continue;
            }

            earliest = earliest is { } known && known < window ? known : window;
            more |= await CoverSystemAsync(origin, window, cancellationToken);
            foreach (var key in KnownDatabaseKeys())
            {
                if (TryParseDatabaseKey(key, out var projectId, out var database)
                    && _projects.TryGetValue(projectId, out var project)
                    && project.OpLogHooks.Length > 0)
                {
                    more |= await CoverProjectDatabaseAsync(key, projectId, database, project, origin, window, cancellationToken);
                }
            }
        }

        if (earliest is { } from)
        {
            await RequestColdAsync(from, silent, cancellationToken);
        }

        if (more)
        {
            _nextCoverAt = now;
        }
    }

    private async ValueTask<DateTimeOffset?> CoverWindowAsync(string origin, CancellationToken cancellationToken)
    {
        var read = await engine.GetOriginMaxHlcAsync(SystemStore.SystemDb, origin, cancellationToken);
        DateTimeOffset? newest = read switch
        {
            long hlc => hlc > 0 ? WebhookListening.ToTime(hlc) : DateTimeOffset.MinValue,
            TerraScale.Engine.StorageFailure failure => FailedWindow(failure.Detail),
        };
        if (newest is not { } recorded)
        {
            return null;
        }

        var anchor = takeover.HeardThisRun(origin) is { } heard && heard > recorded ? heard : recorded;
        return anchor - DateTimeOffset.MinValue > ReplayMargin ? anchor - ReplayMargin : DateTimeOffset.MinValue;
    }

    private async ValueTask<bool> CoverProjectDatabaseAsync(
        string databaseKey,
        string projectId,
        string database,
        OutboxProject project,
        string origin,
        DateTimeOffset window,
        CancellationToken cancellationToken)
    {
        long copiedThrough = 0;
        if (database.StartsWith("fork_", StringComparison.Ordinal))
        {
            var found = await systemStore.GetDatabaseByNameAsync(projectId, database, cancellationToken);
            if (found is not DatabaseInfo db || !DatabaseReadiness.IsReady(db))
            {
                return false;
            }

            if (db.ForkNode == origin)
            {
                copiedThrough = db.ForkHlc;
            }
        }

        for (var page = 0; page < MaxCoverPagesPerPass; page++)
        {
            if (await CoverStartAsync(databaseKey, origin, window, cancellationToken) is not { } start)
            {
                return false;
            }

            var pulled = await engine.PullLocalOpLogBatchAsync(databaseKey, start.AfterSeq, OpLogPageSize, ReplicationCompression.PullPagePayloadBytes(engine.MaxDocumentBytes), cancellationToken);
            var batch = pulled switch
            {
                OpLogBatch found => found,
                DatabaseNotLocal => null,
                TerraScale.Engine.StorageFailure failure => FailedBatch(databaseKey, failure.Detail),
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

            if (batch.CompactedThrough > start.AfterSeq)
            {
                WarnCompacted(databaseKey, origin, start.AfterSeq, batch.CompactedThrough);
            }

            var now = time.GetUtcNow();
            var entries = Settled(batch.Entries, origin, now);
            var floor = ReplayFloor(now);
            var deliveries = new List<NewWebhookDelivery>();
            foreach (var entry in entries)
            {
                if (entry.Hlc > copiedThrough && AdmitFrom(entry, origin, floor) is { } occurredAt && MapProjectEntry(database, entry) is { } mapped)
                {
                    AddOpLogDeliveries(deliveries, project.OpLogHooks, projectId, entry, mapped, occurredAt);
                }
            }

            if (!await QueueCoveredAsync(deliveries, origin, cancellationToken))
            {
                return false;
            }

            if (entries.Count == batch.Entries.Count)
            {
                _covered[(databaseKey, origin)] = start with { AfterSeq = batch.HasMore ? entries[^1].Seq : batch.LastSeq };
            }

            if (!batch.HasMore || entries.Count < batch.Entries.Count)
            {
                return false;
            }
        }

        return true;
    }

    private async ValueTask<bool> CoverSystemAsync(string origin, DateTimeOffset window, CancellationToken cancellationToken)
    {
        for (var page = 0; page < MaxCoverPagesPerPass; page++)
        {
            if (await CoverStartAsync(SystemStore.SystemDb, origin, window, cancellationToken) is not { } start)
            {
                return false;
            }

            var read = await engine.ReadChangeFeedSinceAsync(SystemStore.SystemDb, DatabasesCollection, start.AfterSeq, OpLogPageSize, cancellationToken);
            if (read is ChangeFeedPage compacted && compacted.CompactedThrough > start.AfterSeq)
            {
                WarnCompacted(SystemStore.SystemDb, origin, start.AfterSeq, compacted.CompactedThrough);
            }

            var entries = read switch
            {
                ChangeFeedPage found => found.Entries,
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

    private void WarnCompacted(string databaseKey, string origin, long afterSeq, long compactedThrough)
    {
        if (_compactedWarned.Add((databaseKey, origin)))
        {
            LogRewindCompacted(logger, databaseKey, afterSeq, compactedThrough);
        }
    }

    private async ValueTask<OpLogStart?> CoverStartAsync(string databaseKey, string origin, DateTimeOffset window, CancellationToken cancellationToken)
    {
        if (_covered.TryGetValue((databaseKey, origin), out var known))
        {
            return known;
        }

        var found = await engine.FindOriginOpLogStartAsync(databaseKey, origin, SeekFrom(window), cancellationToken);
        var start = found switch
        {
            OpLogStart located => located,
            DatabaseNotLocal => null,
            TerraScale.Engine.StorageFailure failure => FailedStart(databaseKey, failure.Detail),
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
            return Failed("drop_recorded", origin, dropFailure.Message);
        }

        var queued = await PersistDeliveriesAsync(deliveries, cancellationToken);
        return queued switch
        {
            WebhookDeliveriesInserted inserted => CoveredQueued(inserted, origin),
            WebhookStorageFailure failure => Failed("queue_covered", origin, failure.Message),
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
            var failure = listed switch
            {
                IReadOnlyList<WebhookEventRow> rows => DropListed(deliveries, group.Key, rows),
                WebhookStorageFailure storageFailure => storageFailure,
            };
            if (failure is { } failed)
            {
                return failed;
            }
        }

        var now = time.GetUtcNow();
        if (_olderRecorded != _olderLogged && now - _olderLoggedAt >= CoverInterval)
        {
            _olderLoggedAt = now;
            _olderLogged = _olderRecorded;
            LogOlderBuildRows(logger, _olderRecorded);
        }

        return null;
    }

    private WebhookStorageFailure? DropListed(List<NewWebhookDelivery> deliveries, string webhookId, IReadOnlyList<WebhookEventRow> rows)
    {
        HashSet<string> recorded = [.. rows.Select(static row => row.EventId)];
        _olderRecorded += rows.Count(row => !WebhookPayloads.IsDeterministic(row.Id, webhookId, row.EventId));
        deliveries.RemoveAll(delivery => string.Equals(delivery.WebhookId, webhookId, StringComparison.Ordinal) && recorded.Contains(delivery.EventId));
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

    private DateTimeOffset? AdmitFrom(OpLogEntry entry, string origin, DateTimeOffset floor)
    {
        if (!string.Equals(entry.OriginNode, origin, StringComparison.Ordinal))
        {
            return null;
        }

        var occurredAt = ParseCommittedAt(entry.CreatedAt) ?? time.GetUtcNow();
        return occurredAt >= floor ? occurredAt : null;
    }

    private OpLogBatch? FailedBatch(string databaseKey, string detail)
    {
        Unreadable(databaseKey, detail);
        return null;
    }

    private IReadOnlyList<OpLogEntry>? FailedEntries(string detail)
    {
        Unreadable(SystemStore.SystemDb, detail);
        return null;
    }

    private OpLogStart? FailedStart(string databaseKey, string detail)
    {
        Unreadable(databaseKey, detail);
        return null;
    }

    private DateTimeOffset? FailedWindow(string detail)
    {
        Unreadable(SystemStore.SystemDb, detail);
        return null;
    }

    [LoggerMessage(EventId = 7722, Level = LogLevel.Warning, Message = "Queued {Count} webhook deliveries for events committed on node {Origin}, which has recorded no delivery since {SilentSince}")]
    private static partial void LogCovered(ILogger logger, int count, string origin, DateTimeOffset silentSince);

    [LoggerMessage(EventId = 7723, Level = LogLevel.Warning, Message = "Skipped {Count} webhook events so far that an older build already queued (upgrade from it or a rollback to it ran here); their deliveries stay as that build created them")]
    private static partial void LogOlderBuildRows(ILogger logger, long count);
}
