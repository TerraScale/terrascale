using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Threading.Channels;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Webhooks;

public sealed partial class WebhookEventBridge
{
    private const string OutboxConsumer = "webhooks";

    public const int OpLogPageSize = 256;

    private const string SystemNotLocal = "The system database is not on local disk.";

    public static readonly TimeSpan OutboxRetryDelay = TimeSpan.FromSeconds(5);

    public static readonly TimeSpan ReplayMargin = TimeSpan.FromHours(1);

    public static readonly TimeSpan SeekSlack = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<string, byte> _dirty = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _committed = new(StringComparer.Ordinal);
    private readonly Channel<bool> _outboxWake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true,
    });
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

    private void OnDatabaseDeleted(TerraScale.Engine.DatabaseDeletedEvent deleted) => _committed.TryRemove(deleted.DatabaseKey, out _);

    private void OnDatabaseOpened(DatabaseOpenedEvent opened)
    {
        if (opened.Hydrated
            && TryGetProjectId(opened.DatabaseKey, out var projectId)
            && Volatile.Read(ref _activeProjects) is { } active
            && active.GetAlternateLookup<ReadOnlySpan<char>>().Contains(projectId))
        {
            MarkDirty(opened.DatabaseKey);
        }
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
                if (!_dirty.IsEmpty)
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

        var read = await engine.ReadLocalConsumerAsync(databaseKey, OutboxConsumer, cancellationToken);
        var step = read switch
        {
            LocalConsumerPosition position => await ScanProjectDatabaseAsync(position, projectId, database, project, committed, cancellationToken),
            DatabaseNotLocal => await NotLocalAsync(databaseKey, committed, cancellationToken),
            TerraScale.Engine.StorageFailure failure => RetryLater(databaseKey, committed, failure.Detail),
        };
        if (step == OutboxStep.More && committed)
        {
            _committed.TryAdd(databaseKey, 0);
        }

        return step;
    }

    private async ValueTask<OutboxStep> ScanProjectDatabaseAsync(
        LocalConsumerPosition position,
        string projectId,
        string database,
        OutboxProject project,
        bool committed,
        CancellationToken cancellationToken)
    {
        var start = await ResumeAfterAsync(position, RewindSince(position.Mark, project), cancellationToken);
        var pulled = start switch
        {
            OpLogStart after => await engine.PullLocalOpLogBatchAsync(position.DatabaseKey, after.AfterSeq, OpLogPageSize, cancellationToken),
            DatabaseNotLocal notLocal => notLocal,
            TerraScale.Engine.StorageFailure failure => failure,
        };
        return pulled switch
        {
            OpLogBatch batch => await ApplyBatchAsync(position, batch, projectId, database, project, committed, cancellationToken),
            DatabaseNotLocal => await NotLocalAsync(position.DatabaseKey, committed, cancellationToken),
            TerraScale.Engine.StorageFailure failure => RetryLater(position.DatabaseKey, committed, failure.Detail),
        };
    }

    private async ValueTask<LocalOpLogStartOutcome> ResumeAfterAsync(LocalConsumerPosition position, DateTimeOffset? since, CancellationToken cancellationToken)
    {
        if (since is not { } from)
        {
            return new OpLogStart(position.DatabaseKey, position.Mark?.Seq ?? 0, position.RestoreEpoch);
        }

        var found = await engine.FindOriginOpLogStartAsync(position.DatabaseKey, engine.NodeId, SeekFrom(from), cancellationToken);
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
        bool committed,
        CancellationToken cancellationToken)
    {
        if (batch.RestoreEpoch != position.RestoreEpoch)
        {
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
            WebhookDeliveriesInserted => await AdvanceCursorAsync(position, batch.Entries, project.HookIds, batch.HasMore, committed, cancellationToken),
            WebhookStorageFailure failure => RetryLater(position.DatabaseKey, committed, failure.Message),
        };
    }

    private async ValueTask<OutboxStep> AdvanceSystemAsync(CancellationToken cancellationToken)
    {
        var read = await engine.ReadLocalConsumerAsync(SystemStore.SystemDb, OutboxConsumer, cancellationToken);
        return read switch
        {
            LocalConsumerPosition position => await ScanSystemAsync(position, cancellationToken),
            DatabaseNotLocal => RetryLater(SystemStore.SystemDb, false, SystemNotLocal),
            TerraScale.Engine.StorageFailure failure => RetryLater(SystemStore.SystemDb, false, failure.Detail),
        };
    }

    private async ValueTask<OutboxStep> ScanSystemAsync(LocalConsumerPosition position, CancellationToken cancellationToken)
    {
        var start = await ResumeAfterAsync(position, position.Mark is null ? DateTimeOffset.MinValue : null, cancellationToken);
        var read = start switch
        {
            OpLogStart after => await engine.ReadChangeFeedSinceAsync(SystemStore.SystemDb, DatabasesCollection, after.AfterSeq, OpLogPageSize, cancellationToken),
            DatabaseNotLocal => new TerraScale.Engine.StorageFailure(SystemNotLocal),
            TerraScale.Engine.StorageFailure failure => failure,
        };
        return read switch
        {
            IReadOnlyList<OpLogEntry> entries => await ApplyDatabaseEntriesAsync(position, entries, cancellationToken),
            TerraScale.Engine.StorageFailure failure => RetryLater(SystemStore.SystemDb, false, failure.Detail),
        };
    }

    private async ValueTask<OutboxStep> ApplyDatabaseEntriesAsync(LocalConsumerPosition position, IReadOnlyList<OpLogEntry> entries, CancellationToken cancellationToken)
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
            WebhookDeliveriesInserted => await AdvanceCursorAsync(position, entries, string.Empty, entries.Count >= OpLogPageSize, false, cancellationToken),
            WebhookStorageFailure failure => RetryLater(position.DatabaseKey, false, failure.Message),
        };
    }

    private async ValueTask<OutboxStep> AdvanceCursorAsync(
        LocalConsumerPosition position,
        IReadOnlyList<OpLogEntry> entries,
        string state,
        bool hasMore,
        bool committed,
        CancellationToken cancellationToken)
    {
        if (entries.Count == 0)
        {
            return OutboxStep.Done;
        }

        var last = entries[^1];
        var advanced = await engine.AdvanceLocalConsumerAsync(
            new LocalConsumerAdvance(position.DatabaseKey, OutboxConsumer, position.Mark, position.RestoreEpoch, last.Seq, last.OpId, state, _outboxStartedAt),
            cancellationToken);
        return advanced switch
        {
            LocalConsumerAdvanced => hasMore ? OutboxStep.More : OutboxStep.Done,
            LocalConsumerMoved => OutboxStep.More,
            DatabaseNotLocal => await NotLocalAsync(position.DatabaseKey, true, cancellationToken),
            TerraScale.Engine.StorageFailure failure => RetryLater(position.DatabaseKey, committed, failure.Detail),
        };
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
            DbAlreadyLocal => OutboxStep.More,
            DbHydrated => OutboxStep.More,
            DbNotInColdStore => OutboxStep.Done,
            TerraScale.Engine.StorageFailure failure => RetryLater(databaseKey, true, failure.Detail),
        };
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

    [LoggerMessage(EventId = 7615, Level = LogLevel.Information, Message = "Webhook outbox started (events since {StartedAt}); {Databases} databases to scan")]
    private static partial void LogOutboxStarted(ILogger logger, DateTimeOffset startedAt, int databases);
}
