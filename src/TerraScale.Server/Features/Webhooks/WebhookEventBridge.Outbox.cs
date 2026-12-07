using System.Collections.Concurrent;
using System.Threading.Channels;
using TerraScale.Engine.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Webhooks;

public sealed partial class WebhookEventBridge
{
    public const int OpLogPageSize = 256;

    public static readonly TimeSpan OutboxRetryDelay = TimeSpan.FromSeconds(5);

    private const long EndOfLog = long.MaxValue - 1;

    private readonly ConcurrentDictionary<string, byte> _dirty = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _forgotten = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, WebhookCursor> _restored = new(StringComparer.Ordinal);
    private readonly Channel<bool> _outboxWake = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true,
    });
    private readonly Dictionary<string, WebhookCursor> _cursors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, WebhookCursor?> _unsavedCursors = new(StringComparer.Ordinal);
    private DateTimeOffset _outboxStartedAt = DateTimeOffset.MaxValue;

    private enum OutboxStep
    {
        Done,
        More,
        Retry,
    }

    private void MarkDirty(string databaseKey)
    {
        _dirty.TryAdd(databaseKey, 0);
        _outboxWake.Writer.TryWrite(true);
    }

    private void OnDatabaseDeleted(TerraScale.Engine.DatabaseDeletedEvent deleted)
    {
        _forgotten.TryAdd(deleted.DatabaseKey, 0);
        _outboxWake.Writer.TryWrite(true);
    }

    private void OnDatabaseRestored(TerraScale.Engine.DatabaseRestoredEvent restored)
    {
        _restored[restored.DatabaseKey] = new WebhookCursor(restored.LastSeq, restored.RestoreEpoch);
        MarkDirty(restored.DatabaseKey);
    }

    private async Task RunOutboxAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!await StartOutboxSafelyAsync(stoppingToken))
            {
                await Task.Delay(OutboxRetryDelay, time, stoppingToken);
            }

            var deferred = new List<string>();
            var retryAt = DateTimeOffset.MaxValue;
            Task<bool>? wake = null;
            while (!stoppingToken.IsCancellationRequested)
            {
                if (deferred.Count > 0 && time.GetUtcNow() >= retryAt)
                {
                    foreach (var key in deferred)
                    {
                        _dirty.TryAdd(key, 0);
                    }

                    deferred.Clear();
                }

                var deferredBefore = deferred.Count;
                await AdvanceDirtyAsync(deferred, stoppingToken);
                if (deferredBefore == 0 && deferred.Count > 0)
                {
                    retryAt = time.GetUtcNow() + OutboxRetryDelay;
                }

                if (!_dirty.IsEmpty || !_forgotten.IsEmpty || !_restored.IsEmpty)
                {
                    continue;
                }

                wake ??= _outboxWake.Reader.WaitToReadAsync(stoppingToken).AsTask();
                if (deferred.Count == 0)
                {
                    await wake;
                }
                else
                {
                    using var delayCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                    var remaining = retryAt - time.GetUtcNow();
                    await Task.WhenAny(wake, Task.Delay(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero, time, delayCancellation.Token));
                    await delayCancellation.CancelAsync();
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

    private async ValueTask AdvanceDirtyAsync(List<string> deferred, CancellationToken cancellationToken)
    {
        foreach (var key in Drain(_forgotten))
        {
            _cursors.Remove(key);
            _unsavedCursors[key] = null;
        }

        foreach (var key in _restored.Keys)
        {
            if (_restored.TryRemove(key, out var restoredCursor))
            {
                SetCursor(key, restoredCursor);
            }
        }

        foreach (var key in Drain(_dirty))
        {
            switch (await AdvanceSafelyAsync(key, cancellationToken))
            {
                case OutboxStep.More:
                    _dirty.TryAdd(key, 0);
                    break;
                case OutboxStep.Retry:
                    deferred.Add(key);
                    break;
                case OutboxStep.Done:
                    break;
            }
        }

        await SaveCursorsAsync(cancellationToken);
    }

    private async ValueTask<bool> StartOutboxSafelyAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await StartOutboxAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogProcessFailed(logger, ex);
            return false;
        }
    }

    private async ValueTask<bool> StartOutboxAsync(CancellationToken cancellationToken)
    {
        var loaded = await _outboxCursors.LoadAsync(cancellationToken);
        if (loaded is not WebhookOutboxState state)
        {
            LogStorageFailed(logger, loaded is WebhookStorageFailure loadFailure ? loadFailure.Message : string.Empty);
            return false;
        }

        var listed = await store.ListAllWebhookRecordsAsync(cancellationToken);
        if (listed is not IReadOnlyList<WebhookRecord> hooks)
        {
            LogStorageFailed(logger, listed is WebhookStorageFailure listFailure ? listFailure.Message : string.Empty);
            return false;
        }

        var projects = hooks.Where(static hook => SubscribesToAny(hook, ProjectOpLogEvents)).Select(static hook => hook.ProjectId).ToHashSet(StringComparer.Ordinal);
        List<string> keys = [SystemStore.SystemDb, .. engine.ListDatabaseKeys().Where(key => TryParseDatabaseKey(key, out var projectId, out _) && projects.Contains(projectId))];
        if (state.StartedAt is not { } startedAt)
        {
            startedAt = time.GetUtcNow();
            var seeded = new Dictionary<string, WebhookCursor>(StringComparer.Ordinal);
            foreach (var key in keys)
            {
                if (await PullAsync(key, EndOfLog, 1, cancellationToken) is OpLogBatch batch)
                {
                    seeded[key] = new WebhookCursor(batch.LastSeq, batch.RestoreEpoch);
                }
            }

            if (await _outboxCursors.StartAsync(startedAt, seeded, cancellationToken) is WebhookStorageFailure failure)
            {
                LogStorageFailed(logger, failure.Message);
                return false;
            }

            state = new WebhookOutboxState(startedAt, seeded);
        }

        _outboxStartedAt = startedAt;
        foreach (var (key, cursor) in state.Cursors)
        {
            _cursors[key] = cursor;
        }

        foreach (var key in keys)
        {
            _dirty.TryAdd(key, 0);
        }

        LogOutboxStarted(logger, _outboxStartedAt, _cursors.Count, keys.Count);
        return true;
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
        if (!TryParseDatabaseKey(databaseKey, out var projectId, out var database) || !engine.DatabaseExists(databaseKey))
        {
            return OutboxStep.Done;
        }

        if (await LoadOpLogHooksAsync(projectId, ProjectOpLogEvents, cancellationToken) is not { } hooks)
        {
            return OutboxStep.Retry;
        }

        var known = _cursors.TryGetValue(databaseKey, out var cursor);
        if (await PullAsync(databaseKey, hooks.Length == 0 ? EndOfLog : cursor.Seq, hooks.Length == 0 ? 1 : OpLogPageSize, cancellationToken) is not { } batch)
        {
            return OutboxStep.Retry;
        }

        if (known && batch.RestoreEpoch != cursor.RestoreEpoch)
        {
            SetCursor(databaseKey, new WebhookCursor(batch.LastSeq, batch.RestoreEpoch));
            return OutboxStep.Done;
        }

        if (known && batch.LastSeq < cursor.Seq)
        {
            SetCursor(databaseKey, new WebhookCursor(0, batch.RestoreEpoch));
            return OutboxStep.More;
        }

        if (hooks.Length == 0)
        {
            if (!known || cursor.Seq != batch.LastSeq)
            {
                SetCursor(databaseKey, new WebhookCursor(batch.LastSeq, batch.RestoreEpoch));
            }

            return OutboxStep.Done;
        }

        var deliveries = new List<NewWebhookDelivery>();
        foreach (var entry in batch.Entries)
        {
            if (Admit(entry) is { } occurredAt && MapProjectEntry(database, entry) is { } mapped)
            {
                AddOpLogDeliveries(deliveries, hooks, projectId, entry, mapped, occurredAt);
            }
        }

        if (await EnqueueDeliveriesAsync(deliveries, cancellationToken) is WebhookStorageFailure failure)
        {
            LogStorageFailed(logger, failure.Message);
            return OutboxStep.Retry;
        }

        var last = batch.Entries.Count > 0 ? batch.Entries[^1].Seq : cursor.Seq;
        if (!known || last != cursor.Seq)
        {
            SetCursor(databaseKey, new WebhookCursor(last, batch.RestoreEpoch));
        }

        return batch.HasMore ? OutboxStep.More : OutboxStep.Done;
    }

    private async ValueTask<OutboxStep> AdvanceSystemAsync(CancellationToken cancellationToken)
    {
        var key = SystemStore.SystemDb;
        var cursor = _cursors.GetValueOrDefault(key);
        var read = await engine.ReadChangeFeedSinceAsync(key, DatabasesCollection, cursor.Seq, OpLogPageSize, cancellationToken);
        var entries = read switch
        {
            IReadOnlyList<OpLogEntry> found => found,
            TerraScale.Engine.StorageFailure readFailure => SkipEntries(readFailure),
        };
        if (entries is null)
        {
            return OutboxStep.Retry;
        }

        var deliveries = new List<NewWebhookDelivery>();
        foreach (var entry in entries)
        {
            if (!string.Equals(entry.Kind, OpLogKinds.DocumentInsert, StringComparison.Ordinal)
                || Admit(entry) is not { } occurredAt
                || MapDatabaseCreated(entry) is not { } created)
            {
                continue;
            }

            if (await LoadOpLogHooksAsync(created.ProjectId, [WebhookEventTypes.DatabaseCreated], cancellationToken) is not { } hooks)
            {
                return OutboxStep.Retry;
            }

            AddOpLogDeliveries(deliveries, hooks, created.ProjectId, entry, created.Event, occurredAt);
        }

        if (await EnqueueDeliveriesAsync(deliveries, cancellationToken) is WebhookStorageFailure failure)
        {
            LogStorageFailed(logger, failure.Message);
            return OutboxStep.Retry;
        }

        if (entries.Count > 0)
        {
            SetCursor(key, new WebhookCursor(entries[^1].Seq, 0));
        }

        return entries.Count >= OpLogPageSize ? OutboxStep.More : OutboxStep.Done;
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

    private DateTimeOffset? Admit(OpLogEntry entry)
    {
        if (!string.Equals(entry.OriginNode, engine.NodeId, StringComparison.Ordinal))
        {
            return null;
        }

        var occurredAt = ParseCommittedAt(entry.CreatedAt) ?? time.GetUtcNow();
        return occurredAt >= _outboxStartedAt ? occurredAt : null;
    }

    private async ValueTask<WebhookRecord[]?> LoadOpLogHooksAsync(string projectId, IReadOnlyList<string> eventTypes, CancellationToken cancellationToken)
    {
        var loaded = await store.GetProjectWebhooksAsync(projectId, cancellationToken);
        switch (loaded)
        {
            case IReadOnlyList<WebhookRecord> hooks:
                return [.. hooks.Where(hook => SubscribesToAny(hook, eventTypes))];
            case WebhookStorageFailure failure:
                LogStorageFailed(logger, failure.Message);
                return null;
        }

        return null;
    }

    private async ValueTask<OpLogBatch?> PullAsync(string databaseKey, long afterSeq, int limit, CancellationToken cancellationToken)
    {
        var pulled = await engine.PullOpLogBatchAsync(databaseKey, afterSeq, limit, cancellationToken);
        switch (pulled)
        {
            case OpLogBatch batch:
                return batch;
            case TerraScale.Engine.StorageFailure failure:
                LogStorageFailed(logger, failure.Detail);
                return null;
        }

        return null;
    }

    private void SetCursor(string databaseKey, WebhookCursor cursor)
    {
        _cursors[databaseKey] = cursor;
        _unsavedCursors[databaseKey] = cursor;
    }

    private async ValueTask SaveCursorsAsync(CancellationToken cancellationToken)
    {
        if (_unsavedCursors.Count == 0)
        {
            return;
        }

        var saved = await _outboxCursors.SaveAsync(_unsavedCursors, cancellationToken);
        switch (saved)
        {
            case WebhookCursorsSaved:
                _unsavedCursors.Clear();
                break;
            case WebhookStorageFailure failure:
                LogStorageFailed(logger, failure.Message);
                break;
        }
    }

    private IReadOnlyList<OpLogEntry>? SkipEntries(TerraScale.Engine.StorageFailure failure)
    {
        LogStorageFailed(logger, failure.Detail);
        return null;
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

    [LoggerMessage(EventId = 7615, Level = LogLevel.Information, Message = "Webhook outbox started (events since {StartedAt}); {Cursors} database cursors, {Databases} databases to scan")]
    private static partial void LogOutboxStarted(ILogger logger, DateTimeOffset startedAt, int cursors, int databases);
}
