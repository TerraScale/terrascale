using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Threading.Channels;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Webhooks;

public sealed partial class WebhookEventBridge
{
    public const int OpLogPageSize = 256;

    public static readonly TimeSpan OutboxRetryDelay = TimeSpan.FromSeconds(5);

    public static readonly TimeSpan ReplayMargin = TimeSpan.FromHours(1);

    public static readonly TimeSpan SeekSlack = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<string, byte> _dirty = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _committed = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _forgotten = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _reseek = new(StringComparer.Ordinal);
    private readonly Channel<bool> _outboxWake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true,
    });
    private readonly Dictionary<string, WebhookCursor> _cursors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _retryAt = new(StringComparer.Ordinal);
    private FrozenSet<string>? _activeProjects;
    private int _hooksChanged;
    private DateTimeOffset _hooksRetryAt = DateTimeOffset.MinValue;
    private DateTimeOffset _outboxStartedAt = DateTimeOffset.MaxValue;

    private enum OutboxStep
    {
        Done,
        More,
        Retry,
    }

    private void MarkCommitted(string databaseKey)
    {
        if (!TryGetProjectId(databaseKey, out var projectId)
            || (Volatile.Read(ref _activeProjects) is { } active && !active.GetAlternateLookup<ReadOnlySpan<char>>().Contains(projectId)))
        {
            return;
        }

        _committed.TryAdd(databaseKey, 0);
        MarkDirty(databaseKey);
    }

    private void MarkDirty(string databaseKey)
    {
        _dirty.TryAdd(databaseKey, 0);
        _outboxWake.Writer.TryWrite(true);
    }

    private void MarkHooksChanged()
    {
        Volatile.Write(ref _hooksChanged, 1);
        _outboxWake.Writer.TryWrite(true);
    }

    private void OnDatabaseDeleted(TerraScale.Engine.DatabaseDeletedEvent deleted)
    {
        _forgotten.TryAdd(deleted.DatabaseKey, 0);
        _outboxWake.Writer.TryWrite(true);
    }

    private void OnDatabaseRestored(DatabaseRestoredEvent restored) => Reseek(restored.DatabaseKey);

    private void OnDatabaseOpened(DatabaseOpenedEvent opened)
    {
        if (opened.Hydrated)
        {
            Reseek(opened.DatabaseKey);
        }
    }

    private void Reseek(string databaseKey)
    {
        if (TryParseDatabaseKey(databaseKey, out var projectId, out _)
            && Volatile.Read(ref _activeProjects) is { } active
            && !active.Contains(projectId))
        {
            return;
        }

        _reseek.TryAdd(databaseKey, 0);
        _outboxWake.Writer.TryWrite(true);
    }

    private async Task RunOutboxAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!await StartOutboxSafelyAsync(stoppingToken))
            {
                await Task.Delay(OutboxRetryDelay, time, stoppingToken);
            }

            Task<bool>? wake = null;
            while (!stoppingToken.IsCancellationRequested)
            {
                await AdvanceDirtyAsync(stoppingToken);
                if (!_dirty.IsEmpty || !_forgotten.IsEmpty || !_reseek.IsEmpty)
                {
                    continue;
                }

                wake ??= _outboxWake.Reader.WaitToReadAsync(stoppingToken).AsTask();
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

                if (wake.IsCompleted)
                {
                    wake = null;
                    _outboxWake.Reader.TryRead(out _);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            if (_outboxStartedAt != DateTimeOffset.MaxValue)
            {
                await SaveOutboxAsync(true, CancellationToken.None);
            }
        }
    }

    private DateTimeOffset? NextOutboxTimer()
    {
        DateTimeOffset? next = Volatile.Read(ref _hooksChanged) == 1 ? _hooksRetryAt : null;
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
        var now = time.GetUtcNow();
        if (Volatile.Read(ref _hooksChanged) == 1 && now >= _hooksRetryAt)
        {
            await ReloadHooksSafelyAsync(cancellationToken);
        }

        foreach (var key in Drain(_forgotten))
        {
            DropCursor(key);
            _retryAt.Remove(key);
        }

        foreach (var key in Drain(_reseek))
        {
            DropCursor(key);
            _dirty.TryAdd(key, 0);
        }

        foreach (var (key, due) in _retryAt)
        {
            if (due <= now)
            {
                _dirty.TryAdd(key, 0);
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

            switch (await AdvanceSafelyAsync(key, cancellationToken))
            {
                case OutboxStep.More:
                    _dirty.TryAdd(key, 0);
                    break;
                case OutboxStep.Retry:
                    _retryAt[key] = time.GetUtcNow() + OutboxRetryDelay;
                    break;
                case OutboxStep.Done:
                    break;
            }
        }

        await SaveOutboxAsync(false, cancellationToken);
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
            return OutboxStep.Retry;
        }
    }

    private async ValueTask<OutboxStep> AdvanceProjectDatabaseAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var committed = _committed.TryRemove(databaseKey, out _);
        if (!TryParseDatabaseKey(databaseKey, out var projectId, out var database)
            || !_projects.TryGetValue(projectId, out var project)
            || project.OpLogHooks.Length == 0)
        {
            return OutboxStep.Done;
        }

        if (!_cursors.TryGetValue(databaseKey, out var cursor))
        {
            var found = await engine.FindOriginOpLogStartAsync(databaseKey, engine.NodeId, SeekFrom(project.Since), cancellationToken);
            return found switch
            {
                OpLogStart start => Begin(databaseKey, start),
                DatabaseNotLocal => await NotLocalAsync(databaseKey, committed, cancellationToken),
                TerraScale.Engine.StorageFailure failure => RetryLater(databaseKey, committed, failure.Detail),
            };
        }

        var pulled = await engine.PullLocalOpLogBatchAsync(databaseKey, cursor.Seq, OpLogPageSize, cancellationToken);
        return pulled switch
        {
            OpLogBatch batch => await ApplyBatchAsync(databaseKey, projectId, database, project, cursor, batch, cancellationToken),
            DatabaseNotLocal => await NotLocalAsync(databaseKey, committed, cancellationToken),
            TerraScale.Engine.StorageFailure failure => RetryLater(databaseKey, committed, failure.Detail),
        };
    }

    private async ValueTask<OutboxStep> ApplyBatchAsync(
        string databaseKey,
        string projectId,
        string database,
        OutboxProject project,
        WebhookCursor cursor,
        OpLogBatch batch,
        CancellationToken cancellationToken)
    {
        if (batch.RestoreEpoch != cursor.RestoreEpoch || batch.LastSeq < cursor.Seq)
        {
            LogCursorReset(logger, databaseKey, cursor.Seq, cursor.RestoreEpoch, batch.LastSeq, batch.RestoreEpoch);
            DropCursor(databaseKey);
            return OutboxStep.More;
        }

        var floor = ReplayFloor(time.GetUtcNow());
        var deliveries = new List<NewWebhookDelivery>();
        foreach (var entry in batch.Entries)
        {
            if (Admit(entry, floor) is { } occurredAt && MapProjectEntry(database, entry) is { } mapped)
            {
                AddOpLogDeliveries(deliveries, project.OpLogHooks, projectId, entry, mapped, occurredAt);
            }
        }

        return await EnqueueDeliveriesAsync(deliveries, cancellationToken) switch
        {
            WebhookDeliveriesInserted => Advanced(databaseKey, cursor, batch.Entries, batch.HasMore),
            WebhookStorageFailure failure => RetryLater(databaseKey, false, failure.Message),
        };
    }

    private async ValueTask<OutboxStep> AdvanceSystemAsync(CancellationToken cancellationToken)
    {
        var key = SystemStore.SystemDb;
        if (!_cursors.TryGetValue(key, out var cursor))
        {
            var found = await engine.FindOriginOpLogStartAsync(key, engine.NodeId, SeekFrom(DateTimeOffset.MinValue), cancellationToken);
            return found switch
            {
                OpLogStart start => Begin(key, start),
                DatabaseNotLocal => RetryLater(key, false, "The system database is not on local disk."),
                TerraScale.Engine.StorageFailure failure => RetryLater(key, false, failure.Detail),
            };
        }

        var read = await engine.ReadChangeFeedSinceAsync(key, DatabasesCollection, cursor.Seq, OpLogPageSize, cancellationToken);
        return read switch
        {
            IReadOnlyList<OpLogEntry> entries => await ApplyDatabaseEntriesAsync(key, cursor, entries, cancellationToken),
            TerraScale.Engine.StorageFailure failure => RetryLater(key, false, failure.Detail),
        };
    }

    private async ValueTask<OutboxStep> ApplyDatabaseEntriesAsync(string key, WebhookCursor cursor, IReadOnlyList<OpLogEntry> entries, CancellationToken cancellationToken)
    {
        var floor = ReplayFloor(time.GetUtcNow());
        var deliveries = new List<NewWebhookDelivery>();
        foreach (var entry in entries)
        {
            if (string.Equals(entry.Kind, OpLogKinds.DocumentInsert, StringComparison.Ordinal)
                && Admit(entry, floor) is { } occurredAt
                && MapDatabaseCreated(entry) is { } created
                && _projects.TryGetValue(created.ProjectId, out var project))
            {
                AddOpLogDeliveries(deliveries, project.DatabaseCreatedHooks, created.ProjectId, entry, created.Event, occurredAt);
            }
        }

        return await EnqueueDeliveriesAsync(deliveries, cancellationToken) switch
        {
            WebhookDeliveriesInserted => Advanced(key, cursor, entries, entries.Count >= OpLogPageSize),
            WebhookStorageFailure failure => RetryLater(key, false, failure.Message),
        };
    }

    private OutboxStep Advanced(string databaseKey, WebhookCursor cursor, IReadOnlyList<OpLogEntry> entries, bool hasMore)
    {
        if (entries.Count > 0 && entries[^1].Seq != cursor.Seq)
        {
            SetCursor(databaseKey, cursor with { Seq = entries[^1].Seq });
        }

        return hasMore ? OutboxStep.More : OutboxStep.Done;
    }

    private OutboxStep Begin(string databaseKey, OpLogStart start)
    {
        SetCursor(databaseKey, new WebhookCursor(start.AfterSeq, start.RestoreEpoch));
        return OutboxStep.More;
    }

    private async ValueTask<OutboxStep> NotLocalAsync(string databaseKey, bool committed, CancellationToken cancellationToken)
    {
        if (!committed)
        {
            return OutboxStep.Done;
        }

        var ensured = await engine.EnsureLocalAsync(databaseKey, cancellationToken);
        return ensured switch
        {
            DbAlreadyLocal => Recommitted(databaseKey),
            DbHydrated => Rescanned(databaseKey),
            DbNotInColdStore => OutboxStep.Done,
            TerraScale.Engine.StorageFailure failure => RetryLater(databaseKey, true, failure.Detail),
        };
    }

    private OutboxStep Recommitted(string databaseKey)
    {
        _committed.TryAdd(databaseKey, 0);
        return OutboxStep.More;
    }

    private OutboxStep Rescanned(string databaseKey)
    {
        DropCursor(databaseKey);
        return OutboxStep.More;
    }

    private OutboxStep RetryLater(string databaseKey, bool committed, string detail)
    {
        LogStorageFailed(logger, detail);
        if (committed)
        {
            _committed.TryAdd(databaseKey, 0);
        }

        return OutboxStep.Retry;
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
        WebhookRecord[] eligible = [.. hooks.Where(hook => hook.Subscribes(mapped.EventType) && hook.CreatedAt <= occurredAt)];
        if (eligible.Length > 0)
        {
            var payload = mapped.Serialize(eventId, projectId, occurredAt);
            AddDeliveries(deliveries, eligible, projectId, eventId, mapped.EventType, payload, occurredAt);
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

    private DateTimeOffset? Admit(OpLogEntry entry, DateTimeOffset floor)
    {
        if (!string.Equals(entry.OriginNode, engine.NodeId, StringComparison.Ordinal))
        {
            return null;
        }

        var occurredAt = ParseCommittedAt(entry.CreatedAt) ?? time.GetUtcNow();
        return occurredAt >= floor ? occurredAt : null;
    }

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

    [LoggerMessage(EventId = 7615, Level = LogLevel.Information, Message = "Webhook outbox started (events since {StartedAt}); {Cursors} database cursors, {Databases} databases to scan, cursors discarded after power loss: {Discarded}")]
    private static partial void LogOutboxStarted(ILogger logger, DateTimeOffset startedAt, int cursors, int databases, int discarded);

    [LoggerMessage(EventId = 7617, Level = LogLevel.Warning, Message = "Webhook outbox cursor for {DatabaseKey} at {Seq} (epoch {Epoch}) does not match the op log at {LastSeq} (epoch {LastEpoch}); rescanning from the replay floor")]
    private static partial void LogCursorReset(ILogger logger, string databaseKey, long seq, long epoch, long lastSeq, long lastEpoch);
}
