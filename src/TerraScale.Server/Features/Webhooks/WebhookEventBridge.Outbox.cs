using System.Collections.Concurrent;
using System.Collections.Frozen;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Webhooks;

public sealed partial class WebhookEventBridge
{
    private const string OutboxConsumer = "webhooks";

    public const int OpLogPageSize = 256;

    public const int MaxDeliveriesPerPage = 256;

    private const string SystemNotLocal = "The system database is not on local disk.";

    public static readonly TimeSpan OutboxRetryDelay = TimeSpan.FromSeconds(5);

    public static readonly TimeSpan ReplayMargin = TimeSpan.FromHours(1);

    public static readonly TimeSpan SeekSlack = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<string, byte> _dirty = new(StringComparer.Ordinal);
    private readonly CoalescingSignal _outboxWake = new(singleReader: true);
    private readonly Dictionary<string, DateTimeOffset> _retryAt = new(StringComparer.Ordinal);
    private FrozenSet<string>? _activeProjects;
    private int _hooksChanged;
    private DateTimeOffset _hooksRetryAt = DateTimeOffset.MinValue;
    private DateTimeOffset _outboxStartedAt = DateTimeOffset.MaxValue;

    private readonly LiveDatabasePin _pins = HoldEvictionsUntilStarted(pins);

    private readonly record struct OutboxDone;

    private readonly record struct OutboxMore;

    private readonly record struct OutboxRetry;

    private readonly union OutboxStep(OutboxDone, OutboxMore, OutboxRetry);

    private static LiveDatabasePin HoldEvictionsUntilStarted(LiveDatabasePin pins)
    {
        pins.HoldAll(true);
        return pins;
    }

    private void MarkCommitted(string databaseKey)
    {
        if (!TryGetProjectId(databaseKey, out var projectId)
            || (Volatile.Read(ref _activeProjects) is { } active && !active.GetAlternateLookup<ReadOnlySpan<char>>().Contains(projectId)))
        {
            return;
        }

        MarkDirty(databaseKey);
    }

    private void MarkDirty(string databaseKey)
    {
        Enqueue(databaseKey);
        _outboxWake.Set();
    }

    private bool Enqueue(string databaseKey)
    {
        if (!_dirty.TryAdd(databaseKey, 0))
        {
            return false;
        }

        _pins.Hold(databaseKey);
        return true;
    }

    private bool IsHeldNeeded(string databaseKey) => _dirty.ContainsKey(databaseKey) || HasPendingAdvance(databaseKey);

    private bool Settle(string databaseKey)
    {
        _pins.Release(databaseKey, IsHeldNeeded);
        return true;
    }

    private bool ScheduleRetry(string databaseKey)
    {
        _retryAt[databaseKey] = time.GetUtcNow() + OutboxRetryDelay;
        return true;
    }

    private void MarkHooksChanged()
    {
        Volatile.Write(ref _hooksChanged, 1);
        _outboxWake.Set();
    }

    private void OnDatabaseOpened(DatabaseOpenedEvent opened)
    {
        if (!PlatformStorage.IsPlatformEngineKey(opened.DatabaseKey))
        {
            _knownDatabases.TryAdd(opened.DatabaseKey, 0);
        }

        if (TryGetProjectId(opened.DatabaseKey, out var projectId)
            && Volatile.Read(ref _activeProjects) is { } active
            && (opened.Hydrated || !active.GetAlternateLookup<ReadOnlySpan<char>>().Contains(projectId)))
        {
            MarkDirty(opened.DatabaseKey);
        }
    }

    private void OnEngineDatabaseDeleted(TerraScale.Engine.DatabaseDeletedEvent deleted)
    {
        _knownDatabases.TryRemove(deleted.DatabaseKey, out _);
        ClearLastCommittedMark(deleted.DatabaseKey);
    }

    private async Task RunOutboxAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!await StartOutboxSafelyAsync(stoppingToken))
            {
                LogOutboxStartFailed(logger, OutboxRetryDelay);
                await Task.Delay(OutboxRetryDelay, time, stoppingToken);
            }

            Task<bool>? wake = null;
            while (!stoppingToken.IsCancellationRequested)
            {
                await AdvanceDirtyAsync(stoppingToken);
                if (!_dirty.IsEmpty || (Volatile.Read(ref _hooksChanged) == 1 && time.GetUtcNow() >= _hooksRetryAt))
                {
                    continue;
                }

                wake ??= _outboxWake.WaitForSignalAsync(stoppingToken).AsTask();
                if (!wake.IsCompleted)
                {
                    if (NextOutboxTimer() is { } due)
                    {
                        var remaining = due - time.GetUtcNow();
                        if (remaining > TimeSpan.Zero)
                        {
                            using var delayCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                            await Task.WhenAny(wake, Task.Delay(remaining, time, delayCancellation.Token));
                            await delayCancellation.CancelAsync();
                        }
                    }
                    else
                    {
                        await wake;
                    }
                }

                if (wake.IsCompleted)
                {
                    wake = null;
                    _outboxWake.TryConsume();
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private DateTimeOffset? NextOutboxTimer()
    {
        DateTimeOffset? next = Volatile.Read(ref _hooksChanged) == 1 && _hooksRetryAt < _nextCoverAt ? _hooksRetryAt : _nextCoverAt;
        foreach (var due in _retryAt.Values)
        {
            if (next is not { } current || due < current)
            {
                next = due;
            }
        }

        return next;
    }

    private async ValueTask AdvanceDirtyAsync(CancellationToken cancellationToken)
    {
        await CoverSilentOriginsSafelyAsync(cancellationToken);
        var now = time.GetUtcNow();
        if (Volatile.Read(ref _hooksChanged) == 1 && now >= _hooksRetryAt)
        {
            await ReloadHooksSafelyAsync(cancellationToken);
        }

        foreach (var (key, due) in _retryAt)
        {
            if (due <= now)
            {
                Enqueue(key);
            }
        }

        foreach (var key in Drain(_dirty))
        {
            if (_retryAt.TryGetValue(key, out var due))
            {
                if (due > now)
                {
                    continue;
                }

                _retryAt.Remove(key);
            }

            var step = await AdvanceSafelyAsync(key, cancellationToken);
            if (step is OutboxDone or OutboxMore)
            {
                ClearContention(key);
            }

            NoteProgress(key, step, time.GetUtcNow());
            _ = step switch
            {
                OutboxMore => Enqueue(key),
                OutboxRetry => ScheduleRetry(key),
                OutboxDone => Settle(key),
            };
        }

        WarnIfBehind(time.GetUtcNow());
    }

    private async ValueTask<OutboxStep> AdvanceSafelyAsync(string databaseKey, CancellationToken cancellationToken)
    {
        try
        {
            return string.Equals(databaseKey, SystemStore.SystemDb, StringComparison.Ordinal)
                ? await AdvanceSystemAsync(cancellationToken)
                : await AdvanceProjectDatabaseAsync(databaseKey, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogProcessFailed(logger, ex);
            return new OutboxRetry();
        }
    }

    private async ValueTask<OutboxStep> AdvanceProjectDatabaseAsync(string databaseKey, CancellationToken cancellationToken)
    {
        if (!TryParseDatabaseKey(databaseKey, out var projectId, out var database))
        {
            return new OutboxDone();
        }

        if (!_projects.TryGetValue(projectId, out var project) || project.OpLogHooks.Length == 0)
        {
            await FlushPendingAdvanceAsync(databaseKey, cancellationToken);
            return await RetireCursorAsync(databaseKey, cancellationToken);
        }

        var usedAhead = false;
        var needsFlush = false;
        var pulled = await engine.ReadLocalConsumerAndPullOpLogAsync(
            databaseKey,
            OutboxConsumer,
            position =>
            {
                var effective = EffectiveMark(position, out var epochMismatch);
                if (epochMismatch)
                {
                    needsFlush = true;
                    return null;
                }

                var rewind = RewindSince(effective, project.OpLogHooks, project.State, ProjectOpLogEvents);
                if (rewind is not null)
                {
                    needsFlush = HasPendingAdvance(position.DatabaseKey);
                    return null;
                }

                var ahead = AheadOf(position, rewinding: false);
                if (ahead is { } aheadSeq)
                {
                    usedAhead = true;
                    return aheadSeq;
                }

                if (TryGetPendingSeq(position.DatabaseKey, position.RestoreEpoch, project.State, out var pendingSeq, out var mismatch))
                {
                    return Math.Max(pendingSeq, position.Mark?.Seq ?? 0);
                }

                if (mismatch)
                {
                    needsFlush = true;
                    return null;
                }

                return position.Mark?.Seq ?? 0;
            },
            OpLogPageSize,
            ReplicationCompression.PullPagePayloadBytes(engine.MaxDocumentBytes),
            cancellationToken);
        if (needsFlush)
        {
            await FlushPendingAdvanceAsync(databaseKey, cancellationToken);
            return new OutboxMore();
        }

        return pulled switch
        {
            LocalConsumerBatch { Batch: { } batch } combined => await ApplyBatchAsync(combined.Position, batch, projectId, database, project, usedAhead, rewinding: false, cancellationToken),
            LocalConsumerBatch combined => await ScanProjectDatabaseAsync(combined.Position, projectId, database, project, cancellationToken),
            DatabaseNotLocal => new OutboxDone(),
            TerraScale.Engine.StorageFailure failure => RetryLater("read_oplog", databaseKey, failure.Detail, failure.Kind is StorageContended),
        };
    }

    private async ValueTask<OutboxStep> ScanProjectDatabaseAsync(
        LocalConsumerPosition position,
        string projectId,
        string database,
        OutboxProject project,
        CancellationToken cancellationToken)
    {
        var rewind = RewindSince(position.Mark, project.OpLogHooks, project.State, ProjectOpLogEvents);
        var ahead = AheadOf(position, rewind is not null);
        LocalOpLogStartOutcome start = ahead is { } aheadSeq
            ? new OpLogStart(position.DatabaseKey, aheadSeq, position.RestoreEpoch)
            : await ResumeAfterAsync(position, rewind, cancellationToken);
        var pulled = start switch
        {
            OpLogStart after => await engine.PullLocalOpLogBatchAsync(position.DatabaseKey, after.AfterSeq, OpLogPageSize, ReplicationCompression.PullPagePayloadBytes(engine.MaxDocumentBytes), cancellationToken),
            DatabaseNotLocal notLocal => notLocal,
            TerraScale.Engine.StorageFailure failure => failure,
        };
        if (rewind is not null && start is OpLogStart from && pulled is OpLogBatch compacted && compacted.CompactedThrough > from.AfterSeq)
        {
            LogRewindCompacted(logger, position.DatabaseKey, from.AfterSeq, compacted.CompactedThrough);
        }

        return pulled switch
        {
            OpLogBatch batch => await ApplyBatchAsync(position, batch, projectId, database, project, ahead is not null, rewind is not null, cancellationToken),
            DatabaseNotLocal => new OutboxDone(),
            TerraScale.Engine.StorageFailure failure => RetryLater("scan_oplog", position.DatabaseKey, failure.Detail, failure.Kind is StorageContended),
        };
    }

    private async ValueTask<LocalOpLogStartOutcome> ResumeAfterAsync(LocalConsumerPosition position, long? since, CancellationToken cancellationToken)
    {
        if (since is not { } from)
        {
            return new OpLogStart(position.DatabaseKey, position.Mark?.Seq ?? 0, position.RestoreEpoch);
        }

        var found = await engine.FindOriginOpLogStartAsync(position.DatabaseKey, engine.NodeId, SeekFrom(WebhookListening.ToTime(from)), cancellationToken);
        return found switch
        {
            OpLogStart start => position.Mark is { } mark && mark.Seq < start.AfterSeq ? start with { AfterSeq = mark.Seq } : start,
            DatabaseNotLocal notLocal => notLocal,
            TerraScale.Engine.StorageFailure failure => failure,
        };
    }

    private async ValueTask<OutboxStep> ApplyBatchAsync(
        LocalConsumerPosition position,
        OpLogBatch batch,
        string projectId,
        string database,
        OutboxProject project,
        bool ahead,
        bool rewinding,
        CancellationToken cancellationToken)
    {
        if (batch.RestoreEpoch != position.RestoreEpoch)
        {
            _ahead.Remove(position.DatabaseKey);
            return new OutboxMore();
        }

        long copiedThrough = 0;
        if (database.StartsWith("fork_", StringComparison.Ordinal))
        {
            var found = await systemStore.GetDatabaseByNameAsync(projectId, database, cancellationToken);
            if (found is not DatabaseInfo db || !DatabaseReadiness.IsReady(db))
            {
                LogForkPreparing(logger, position.DatabaseKey);
                return new OutboxRetry();
            }
            if (db.ForkNode == engine.NodeId)
            {
                copiedThrough = db.ForkHlc;
            }
        }
        var now = time.GetUtcNow();
        var floor = ReplayFloor(now);
        var deliveries = new List<NewWebhookDelivery>();
        var entryOf = new Dictionary<string, int>(StringComparer.Ordinal);
        var scanned = 0;
        while (scanned < batch.Entries.Count && deliveries.Count < MaxDeliveriesPerPage)
        {
            var entry = batch.Entries[scanned++];
            if (entry.Hlc > copiedThrough && Admit(entry, floor) is { } occurredAt && MapProjectEntry(database, entry) is { } mapped)
            {
                var from = deliveries.Count;
                AddOpLogDeliveries(deliveries, project.OpLogHooks, projectId, entry, mapped, occurredAt);
                Own(deliveries, entryOf, from, scanned - 1);
            }
        }

        IReadOnlyList<OpLogEntry> entries = scanned == batch.Entries.Count ? batch.Entries : [.. batch.Entries.Take(scanned)];
        return await QueueScannedAsync(position, entries, deliveries, entryOf, project.State, batch.HasMore || scanned < batch.Entries.Count, ahead, rewinding, cancellationToken, batch.LastSeq);
    }

    private async ValueTask<OutboxStep> AdvanceSystemAsync(CancellationToken cancellationToken)
    {
        var read = await engine.ReadLocalConsumerAsync(SystemStore.SystemDb, OutboxConsumer, cancellationToken);
        return read switch
        {
            LocalConsumerPosition position => await ScanSystemAsync(position, cancellationToken),
            DatabaseNotLocal => RetryLater("read_system_cursor", SystemStore.SystemDb, SystemNotLocal),
            TerraScale.Engine.StorageFailure failure => RetryLater("read_system_cursor", SystemStore.SystemDb, failure.Detail, failure.Kind is StorageContended),
        };
    }

    private async ValueTask<OutboxStep> ScanSystemAsync(LocalConsumerPosition position, CancellationToken cancellationToken)
    {
        var state = _systemState ?? string.Empty;
        var effective = EffectiveMark(position, out var epochMismatch);
        if (epochMismatch)
        {
            await FlushPendingAdvanceAsync(position.DatabaseKey, cancellationToken);
            return new OutboxMore();
        }

        var rewind = RewindSince(effective, _databaseCreatedHooks, state, DatabaseCreatedEvents);
        if (rewind is not null && HasPendingAdvance(position.DatabaseKey))
        {
            await FlushPendingAdvanceAsync(position.DatabaseKey, cancellationToken);
            return new OutboxMore();
        }

        var ahead = AheadOf(position, rewind is not null);
        long? pendingStart = null;
        if (rewind is null && ahead is null)
        {
            if (TryGetPendingSeq(position.DatabaseKey, position.RestoreEpoch, state, out var pendingSeq, out var mismatch))
            {
                pendingStart = Math.Max(pendingSeq, position.Mark?.Seq ?? 0);
            }
            else if (mismatch)
            {
                await FlushPendingAdvanceAsync(position.DatabaseKey, cancellationToken);
                return new OutboxMore();
            }
        }

        LocalOpLogStartOutcome start = ahead is { } aheadSeq
            ? new OpLogStart(position.DatabaseKey, aheadSeq, position.RestoreEpoch)
            : pendingStart is { } pending
                ? new OpLogStart(position.DatabaseKey, pending, position.RestoreEpoch)
                : await ResumeAfterAsync(position, rewind, cancellationToken);
        var read = start switch
        {
            OpLogStart after => await engine.ReadChangeFeedSinceAsync(SystemStore.SystemDb, DatabasesCollection, after.AfterSeq, OpLogPageSize, cancellationToken),
            DatabaseNotLocal => new TerraScale.Engine.StorageFailure(SystemNotLocal),
            TerraScale.Engine.StorageFailure failure => failure,
        };
        if (rewind is not null && start is OpLogStart from && read is ChangeFeedPage compacted && compacted.CompactedThrough > from.AfterSeq)
        {
            LogRewindCompacted(logger, SystemStore.SystemDb, from.AfterSeq, compacted.CompactedThrough);
        }

        return read switch
        {
            ChangeFeedPage page => await ApplyDatabaseEntriesAsync(position, page, ahead is not null, rewind is not null, cancellationToken),
            TerraScale.Engine.StorageFailure failure => RetryLater("scan_system", position.DatabaseKey, failure.Detail, failure.Kind is StorageContended),
        };
    }

    private async ValueTask<OutboxStep> ApplyDatabaseEntriesAsync(
        LocalConsumerPosition position,
        ChangeFeedPage page,
        bool ahead,
        bool rewinding,
        CancellationToken cancellationToken)
    {
        var entries = page.Entries;
        var now = time.GetUtcNow();
        var replayed = ReplayFloor(now);
        var floor = replayed > _databaseCreatedFloor ? replayed : _databaseCreatedFloor;
        var deliveries = new List<NewWebhookDelivery>();
        var entryOf = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (string.Equals(entry.Kind, OpLogKinds.DocumentInsert, StringComparison.Ordinal)
                && Admit(entry, floor) is { } occurredAt
                && MapDatabaseCreated(entry) is { } created
                && _projects.TryGetValue(created.ProjectId, out var project))
            {
                var from = deliveries.Count;
                AddOpLogDeliveries(deliveries, project.DatabaseCreatedHooks, created.ProjectId, entry, created.Event, occurredAt);
                Own(deliveries, entryOf, from, i);
            }
        }

        return await QueueScannedAsync(position, entries, deliveries, entryOf, _systemState ?? string.Empty, entries.Count >= OpLogPageSize, ahead, rewinding, cancellationToken, page.LastSeq);
    }

    private async ValueTask<OutboxStep> AdvanceCursorAsync(
        LocalConsumerPosition position,
        IReadOnlyList<OpLogEntry> entries,
        string state,
        bool hasMore,
        CancellationToken cancellationToken)
    {
        if (entries.Count == 0)
        {
            return new OutboxDone();
        }

        var last = entries[^1];
        return await AdvanceToAsync(position, last.Seq, last.OpId, state, hasMore, cancellationToken);
    }

    private async ValueTask<OutboxStep> AdvanceToAsync(
        LocalConsumerPosition position,
        long seq,
        string? opId,
        string state,
        bool hasMore,
        CancellationToken cancellationToken)
    {
        var advanced = await engine.AdvanceLocalConsumerAsync(
            new LocalConsumerAdvance(position.DatabaseKey, OutboxConsumer, position.Mark, position.RestoreEpoch, seq, opId, state, _outboxStartedAt),
            cancellationToken);
        ClearLastCommittedMark(position.DatabaseKey);
        return advanced switch
        {
            LocalConsumerAdvanced => hasMore ? new OutboxMore() : new OutboxDone(),
            LocalConsumerMoved => new OutboxMore(),
            DatabaseNotLocal => new OutboxDone(),
            TerraScale.Engine.StorageFailure failure => RetryLater("advance_cursor", position.DatabaseKey, failure.Detail, failure.Kind is StorageContended),
        };
    }

    private async ValueTask<OutboxStep> RetireCursorAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var read = await engine.ReadLocalConsumerAsync(databaseKey, OutboxConsumer, cancellationToken);
        return read switch
        {
            LocalConsumerPosition { Mark: null } => new OutboxDone(),
            LocalConsumerPosition => await DeleteCursorAsync(databaseKey, cancellationToken),
            DatabaseNotLocal => new OutboxDone(),
            TerraScale.Engine.StorageFailure failure => RetryLater("read_cursor", databaseKey, failure.Detail, failure.Kind is StorageContended),
        };
    }

    private async ValueTask<OutboxStep> DeleteCursorAsync(string databaseKey, CancellationToken cancellationToken)
    {
        ClearLastCommittedMark(databaseKey);
        var retired = await engine.RetireLocalConsumerAsync(databaseKey, OutboxConsumer, cancellationToken);
        return retired switch
        {
            LocalConsumerRetired => new OutboxDone(),
            DatabaseNotLocal => new OutboxDone(),
            TerraScale.Engine.StorageFailure failure => RetryLater("retire_cursor", databaseKey, failure.Detail, failure.Kind is StorageContended),
        };
    }

    private OutboxStep RetryLater(string operation, string databaseKey, string detail, bool contended = false)
    {
        ReportStorageFailure(operation, databaseKey, detail, contended);
        return new OutboxRetry();
    }

    private void AddOpLogDeliveries(
        List<NewWebhookDelivery> deliveries,
        IReadOnlyList<WebhookRecord> hooks,
        string projectId,
        OpLogEntry entry,
        OpLogWebhookEvent mapped,
        DateTimeOffset occurredAt)
    {
        var eventId = $"evt_{entry.OpId}";
        var database = mapped.Database;
        WebhookRecord[] eligible = [.. hooks.Where(hook => hook.Receives(mapped.EventType, database) && hook.ListeningSince(mapped.EventType) <= entry.Hlc)];
        if (eligible.Length > 0)
        {
            var payload = mapped.Serialize(eventId, projectId, occurredAt);
            AddDeliveries(deliveries, eligible, projectId, database, eventId, mapped.EventType, payload, occurredAt);
        }
    }

    private DateTimeOffset ReplayFloor(DateTimeOffset now)
    {
        var retained = now - (config.DeliveryRetention - ReplayMargin);
        return retained > _outboxStartedAt ? retained : _outboxStartedAt;
    }

    private DateTimeOffset SeekFrom(DateTimeOffset since)
    {
        var floor = ReplayFloor(time.GetUtcNow());
        return (since > floor ? since : floor) - SeekSlack;
    }

    private DateTimeOffset? Admit(OpLogEntry entry, DateTimeOffset floor) => AdmitFrom(entry, engine.NodeId, floor);

    private static List<string> Drain(ConcurrentDictionary<string, byte> pending)
    {
        var keys = new List<string>(pending.Count);
        foreach (var key in pending.Keys)
        {
            if (pending.TryRemove(key, out _))
            {
                keys.Add(key);
            }
        }

        return keys;
    }

    [LoggerMessage(EventId = 7632, Level = LogLevel.Warning, Message = "Webhook replay for a new or changed hook on database {DatabaseKey} starts after op-log seq {AfterSeq}, but compaction already removed superseded ops through seq {CompactedThrough}; intermediate versions of documents written in that range are not replayed, only their latest state")]
    private static partial void LogRewindCompacted(ILogger logger, string databaseKey, long afterSeq, long compactedThrough);

    [LoggerMessage(EventId = 7618, Level = LogLevel.Error, Message = "Webhook outbox could not start; tiered eviction stays paused on every database and webhook events wait until it starts; retrying in {Delay}")]
    private static partial void LogOutboxStartFailed(ILogger logger, TimeSpan delay);

    [LoggerMessage(EventId = 7615, Level = LogLevel.Information, Message = "Webhook outbox started (events since {StartedAt}); {Databases} databases to scan")]
    private static partial void LogOutboxStarted(ILogger logger, DateTimeOffset startedAt, int databases);
}
