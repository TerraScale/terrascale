using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Webhooks;

public sealed partial class WebhookStore
{
    public const int MaxDeliveriesListed = 100;

    private static readonly JsonElement TerminalStatusesElement = JsonSerializer.SerializeToElement(
        new[] { WebhookDeliveryStatus.Delivered, WebhookDeliveryStatus.Failed },
        ServerJson.Options);

    private static readonly SortSpec[] IdDescSort = [new SortSpec("id", SortDirection.Desc)];

    private static readonly string[] IdOnlySelect = ["id"];
    private const int PruneDeleteChunkSize = 250;

    private readonly Dictionary<string, HashSet<string>> _projectWebhookIds = new(StringComparer.Ordinal);
    private readonly Lock _syncGate = new();
    private long _syncSequence;
    private long _syncedSequence;
    private WebhookStorageFailure? _lastSyncFailure;
    private TaskCompletionSource<WebhookStorageFailure?>? _runningBatch;
    private TaskCompletionSource<WebhookStorageFailure?>? _nextBatch;

    public void Invalidate(string projectId)
    {
        lock (_cacheGate)
        {
            _cacheVersion++;
            if (_cache.TryGet(projectId, out var cached))
            {
                for (var i = 0; i < cached.Length; i++)
                {
                    RemoveCachedWebhookLocked(cached[i]);
                }
            }

            _cache.Remove(projectId);
            if (_projectWebhookIds.Remove(projectId, out var ids))
            {
                foreach (var id in ids)
                {
                    if (_byIdCache.TryGet(id, out var record))
                    {
                        RemoveCachedWebhookLocked(record);
                    }
                    else
                    {
                        _byIdCache.Remove(id);
                    }
                }
            }
        }
    }

    public void InvalidateAll()
    {
        lock (_cacheGate)
        {
            _cacheVersion++;
            _cache.Clear();
            _byIdCache.Clear();
            _projectWebhookIds.Clear();
            _revealedSecrets.Clear();
        }
    }

    private WebhookRecordsOutcome CacheProject(string projectId, long version, IReadOnlyList<WebhookRecord> records)
    {
        WebhookRecord[] snapshot = [.. records];
        lock (_cacheGate)
        {
            if (version == _cacheVersion)
            {
                _cache.Set(projectId, snapshot);
                for (var i = 0; i < snapshot.Length; i++)
                {
                    TrackByIdLocked(snapshot[i]);
                }
            }
        }

        return snapshot;
    }

    private void CacheById(long version, WebhookRecord record)
    {
        lock (_cacheGate)
        {
            if (version == _cacheVersion)
            {
                TrackByIdLocked(record);
            }
        }
    }

    private void CacheAll(long version, IReadOnlyList<WebhookRecord> records)
    {
        var grouped = new Dictionary<string, List<WebhookRecord>>(StringComparer.Ordinal);
        for (var i = 0; i < records.Count; i++)
        {
            var record = records[i];
            if (!grouped.TryGetValue(record.ProjectId, out var list))
            {
                list = [];
                grouped[record.ProjectId] = list;
            }

            list.Add(record);
        }

        lock (_cacheGate)
        {
            if (version != _cacheVersion)
            {
                return;
            }

            foreach (var (projectId, list) in grouped)
            {
                _cache.Set(projectId, [.. list]);
            }

            for (var i = 0; i < records.Count; i++)
            {
                TrackByIdLocked(records[i]);
            }
        }
    }

    private void TrackByIdLocked(WebhookRecord record)
    {
        if (_projectWebhookIds.Count > CacheCapacity && !_projectWebhookIds.ContainsKey(record.ProjectId))
        {
            _byIdCache.Clear();
            _projectWebhookIds.Clear();
        }

        _byIdCache.Set(record.Id, record);
        if (!_projectWebhookIds.TryGetValue(record.ProjectId, out var ids))
        {
            ids = new HashSet<string>(StringComparer.Ordinal);
            _projectWebhookIds[record.ProjectId] = ids;
        }

        ids.Add(record.Id);
    }

    private void RemoveCachedWebhookLocked(WebhookRecord record)
    {
        _byIdCache.Remove(record.Id);
        _revealedSecrets.TryRemove(record.SecretEnc, out _);
        if (record.PreviousSecretEnc is { Length: > 0 } previous)
        {
            _revealedSecrets.TryRemove(previous, out _);
        }
    }

    public async ValueTask<WebhookDeliveryOutcome> InsertDeliveryAsync(NewWebhookDelivery delivery, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        var inserted = await engine.InsertDocumentAsync(
            SystemStore.SystemDb,
            DeliveriesCollection,
            DeliveryJson(delivery),
            delivery.Id,
            cancellationToken);
        return inserted switch
        {
            StoredDocument document => ToDelivery(document),
            CollectionNotFound nf => new WebhookStorageFailure($"Collection '{nf.Name}' is missing; call InitializeAsync first."),
            DocumentNotFound dnf => new WebhookStorageFailure($"Delivery '{dnf.Id}' vanished during insert."),
            EngineValidationFailure v => new WebhookStorageFailure(v.Message),
            UniqueConstraintFailure u => new WebhookStorageFailure(u.Detail),
            ForeignKeyFailure => new WebhookNotFound($"Webhook '{delivery.WebhookId}' not found."),
            StorageFailure s => new WebhookStorageFailure(s.Detail),
        };
    }

    public async ValueTask<WebhookDeliveryOutcome> GetDeliveryAsync(string deliveryId, CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDocumentId(deliveryId))
        {
            return new WebhookNotFound($"Delivery '{deliveryId}' not found.");
        }

        var found = await engine.GetDocumentAsync(SystemStore.SystemDb, DeliveriesCollection, deliveryId, cancellationToken: cancellationToken);
        return found switch
        {
            StoredDocument document => ToDelivery(document),
            DocumentNotFound => new WebhookNotFound($"Delivery '{deliveryId}' not found."),
            CollectionNotFound => new WebhookNotFound($"Delivery '{deliveryId}' not found."),
            EngineValidationFailure => new WebhookNotFound($"Delivery '{deliveryId}' not found."),
            StorageFailure s => new WebhookStorageFailure(s.Detail),
        };
    }

    public async ValueTask<WebhookDeliveriesOutcome> ListWebhookDeliveriesAsync(string webhookId, int limit, string? before, CancellationToken cancellationToken)
    {
        var where = before is { Length: > 0 } cursor
            ? new FilterNode(FilterOperator.And, Children: [Eq("webhook_id", webhookId), new FilterNode(FilterOperator.Lt, "id", SystemDocuments.ToElement(cursor))])
            : Eq("webhook_id", webhookId);
        var listed = await engine.QueryAsync(
            SystemStore.SystemDb,
            DeliveriesCollection,
            new QueryRequest(
                Where: where,
                Sort: IdDescSort,
                Limit: Math.Clamp(limit, 1, MaxDeliveriesListed),
                IncludeTotal: false),
            cancellationToken);
        return listed switch
        {
            QueryResponse response => response.Items.Select(ToDelivery).ToArray(),
            CollectionNotFound => Array.Empty<WebhookDeliveryRecord>(),
            EngineValidationFailure v => new WebhookStorageFailure(v.Message),
            StorageFailure s => new WebhookStorageFailure(s.Detail),
        };
    }

    public async ValueTask<WebhookPruneOutcome> PruneDeliveriesAsync(
        string originNode,
        DateTimeOffset cutoff,
        DateTimeOffset abandonedCutoff,
        int limit,
        CancellationToken cancellationToken,
        DateTimeOffset? staleNonTerminalCutoff = null)
    {
        var terminalFilter = new FilterNode(
            FilterOperator.And,
            Children:
            [
                new FilterNode(FilterOperator.In, "status", TerminalStatusesElement),
                new FilterNode(FilterOperator.Lt, "updatedAt", SystemDocuments.ToElement(FormatTimestamp(cutoff))),
                new FilterNode(FilterOperator.Or, Children:
                [
                    Eq("origin_node", originNode),
                    new FilterNode(FilterOperator.Lt, "updatedAt", SystemDocuments.ToElement(FormatTimestamp(abandonedCutoff))),
                ]),
            ]);
        var filter = staleNonTerminalCutoff is { } staleCutoff
            ? new FilterNode(
                FilterOperator.Or,
                Children:
                [
                    terminalFilter,
                    new FilterNode(FilterOperator.Lt, "updatedAt", SystemDocuments.ToElement(FormatTimestamp(staleCutoff))),
                ])
            : terminalFilter;
        var listed = await engine.QueryAsync(
            SystemStore.SystemDb,
            DeliveriesCollection,
            new QueryRequest(Where: filter, Select: IdOnlySelect, Limit: Math.Max(1, limit), IncludeTotal: false),
            cancellationToken);
        return listed switch
        {
            QueryResponse response => await DeleteDeliveriesAsync(response.Items, cancellationToken),
            CollectionNotFound => 0,
            EngineValidationFailure v => new WebhookStorageFailure(v.Message),
            StorageFailure s => new WebhookStorageFailure(s.Detail),
        };
    }

    public async ValueTask<WebhookDeliveryOutcome> RecordAttemptAsync(
        string deliveryId,
        DateTimeOffset expectedUpdatedAt,
        string owner,
        WebhookAttemptUpdate update,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(update);
        var values = new Dictionary<string, object?>
        {
            ["status"] = update.Status,
            ["attempt_count"] = update.AttemptCount,
            ["last_status_code"] = update.LastStatusCode,
            ["last_error"] = update.LastError,
            ["last_duration_ms"] = update.DurationMs,
            ["next_attempt_at"] = update.NextAttemptAt is { } next ? FormatTimestamp(next) : null,
            ["delivered_at"] = update.DeliveredAt is { } delivered ? FormatTimestamp(delivered) : null,
            ["lease_owner"] = owner,
            ["lease_until"] = FormatTimestamp(OwnerLeaseUntil),
        };
        return await UpdateDeliveryAsync(deliveryId, expectedUpdatedAt, values, cancellationToken);
    }

    private async ValueTask<WebhookDeliveryOutcome> UpdateDeliveryAsync(
        string deliveryId,
        DateTimeOffset expectedUpdatedAt,
        Dictionary<string, object?> values,
        CancellationToken cancellationToken)
    {
        var updated = await engine.UpdateDocumentConditionalAsync(
            SystemStore.SystemDb,
            DeliveriesCollection,
            deliveryId,
            SystemDocuments.BuildJson(values),
            partial: true,
            FormatTimestamp(expectedUpdatedAt),
            cancellationToken: cancellationToken);
        return updated switch
        {
            StoredDocument document => ToDelivery(document),
            PreconditionFailed => new WebhookLeaseLost(deliveryId),
            DocumentNotFound => new WebhookNotFound($"Delivery '{deliveryId}' not found."),
            CollectionNotFound => new WebhookNotFound($"Delivery '{deliveryId}' not found."),
            EngineValidationFailure v => new WebhookStorageFailure(v.Message),
            UniqueConstraintFailure u => new WebhookStorageFailure(u.Detail),
            ForeignKeyFailure fk => new WebhookStorageFailure(fk.Detail),
            StorageFailure s => new WebhookStorageFailure(s.Detail),
        };
    }

    private async ValueTask<WebhookPruneOutcome> DeleteDeliveriesAsync(IReadOnlyList<StoredDocument> documents, CancellationToken cancellationToken)
    {
        if (documents.Count == 0)
        {
            return 0;
        }

        var deleted = 0;
        foreach (var chunk in documents.Chunk(PruneDeleteChunkSize))
        {
            var ids = new string[chunk.Length];
            for (var i = 0; i < chunk.Length; i++)
            {
                ids[i] = chunk[i].Id;
            }

            var removed = await engine.DeleteManyAsync(
                SystemStore.SystemDb,
                DeliveriesCollection,
                new BulkDeleteRequest(new FilterNode(FilterOperator.In, "id", JsonSerializer.SerializeToElement(ids, ServerJson.Options))),
                cancellationToken);
            switch (removed)
            {
                case BulkWriteResponse response:
                    deleted += response.Affected;
                    break;
                case CollectionNotFound:
                    return deleted;
                case BulkWriteLimitExceeded:
                    return new WebhookStorageFailure("Webhook delivery prune batch exceeded bulk delete limit.");
                case EngineValidationFailure v:
                    return new WebhookStorageFailure(v.Message);
                case UniqueConstraintFailure u:
                    return new WebhookStorageFailure(u.Detail);
                case ForeignKeyFailure fk:
                    return new WebhookStorageFailure(fk.Detail);
                case StorageFailure s:
                    return new WebhookStorageFailure(s.Detail);
            }
        }

        return deleted;
    }

    public WebhookStorageFailure? SyncDeliveriesToDisk() =>
        SyncDeliveriesToDiskAsync(CancellationToken.None).GetAwaiter().GetResult();

    public Task<WebhookStorageFailure?> SyncDeliveriesToDiskAsync(CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<WebhookStorageFailure?>(cancellationToken);
        }

        var target = Interlocked.Increment(ref _syncSequence);
        Task<WebhookStorageFailure?> pending;
        lock (_syncGate)
        {
            if (_syncedSequence >= target && _lastSyncFailure is null)
            {
                return Task.FromResult<WebhookStorageFailure?>(null);
            }

            if (_runningBatch is null)
            {
                _runningBatch = new TaskCompletionSource<WebhookStorageFailure?>(TaskCreationOptions.RunContinuationsAsynchronously);
                pending = _runningBatch.Task;
                _ = Task.Run(DrainWalSyncLoop, CancellationToken.None);
            }
            else
            {
                _nextBatch ??= new TaskCompletionSource<WebhookStorageFailure?>(TaskCreationOptions.RunContinuationsAsynchronously);
                pending = _nextBatch.Task;
            }
        }

        return cancellationToken.CanBeCanceled ? pending.WaitAsync(cancellationToken) : pending;
    }

    private void DrainWalSyncLoop()
    {
        while (true)
        {
            TaskCompletionSource<WebhookStorageFailure?> current;
            long target;
            lock (_syncGate)
            {
                if (_runningBatch is null)
                {
                    return;
                }

                current = _runningBatch;
                target = Volatile.Read(ref _syncSequence);
            }

            WebhookStorageFailure? failure = null;
            Exception? unexpected = null;
            try
            {
                failure = FlushWalToDisk();
            }
            catch (Exception ex)
            {
                unexpected = ex;
            }

            bool hasMore;
            lock (_syncGate)
            {
                _lastSyncFailure = failure;
                if (unexpected is null && failure is null)
                {
                    _syncedSequence = target;
                }

                _runningBatch = _nextBatch;
                _nextBatch = null;
                hasMore = _runningBatch is not null;
            }

            if (unexpected is not null)
            {
                current.TrySetException(unexpected);
            }
            else
            {
                current.TrySetResult(failure);
            }

            if (!hasMore)
            {
                return;
            }
        }
    }

    private WebhookStorageFailure? FlushWalToDisk()
    {
        var wal = $"{engine.ResolveDatabasePath(SystemStore.SystemDb)}-wal";
        try
        {
            using var handle = File.OpenHandle(wal, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            RandomAccess.FlushToDisk(handle);
            return null;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (IOException ex)
        {
            return new WebhookStorageFailure($"Syncing webhook deliveries to disk failed: {ex.Message}");
        }
        catch (UnauthorizedAccessException ex)
        {
            return new WebhookStorageFailure($"Syncing webhook deliveries to disk failed: {ex.Message}");
        }
    }

    public static readonly DateTimeOffset OwnerLeaseUntil = new(9999, 12, 31, 0, 0, 0, TimeSpan.Zero);

    private static JsonElement DeliveryJson(NewWebhookDelivery delivery) =>
        SystemDocuments.BuildJson(new Dictionary<string, object?>
        {
            ["webhook_id"] = delivery.WebhookId,
            ["project_id"] = delivery.ProjectId,
            ["origin_node"] = delivery.OriginNode,
            ["event_id"] = delivery.EventId,
            ["event_type"] = delivery.EventType,
            ["payload"] = delivery.Payload,
            ["status"] = WebhookDeliveryStatus.Pending,
            ["attempt_count"] = 0,
            ["max_attempts"] = delivery.MaxAttempts,
            ["next_attempt_at"] = FormatTimestamp(delivery.NextAttemptAt),
            ["lease_owner"] = delivery.OriginNode,
            ["lease_until"] = FormatTimestamp(OwnerLeaseUntil),
        });

    private static WebhookDeliveryRecord ToDelivery(StoredDocument document) => new(
        document.Id,
        SystemDocuments.ReadRequiredString(document, "webhook_id"),
        SystemDocuments.ReadRequiredString(document, "project_id"),
        SystemDocuments.ReadRequiredString(document, "origin_node"),
        SystemDocuments.ReadRequiredString(document, "event_id"),
        SystemDocuments.ReadRequiredString(document, "event_type"),
        SystemDocuments.ReadRequiredString(document, "payload"),
        SystemDocuments.ReadRequiredString(document, "status"),
        (int)SystemDocuments.ReadLong(document, "attempt_count"),
        (int)SystemDocuments.ReadLong(document, "max_attempts"),
        ReadNullableLong(document, "last_status_code") is { } code ? (int)code : null,
        SystemDocuments.ReadString(document, "last_error"),
        ReadNullableLong(document, "last_duration_ms"),
        SystemDocuments.ReadTimestamp(document, "next_attempt_at"),
        SystemDocuments.ReadTimestamp(document, "delivered_at"),
        document.CreatedAt)
    {
        LeaseOwner = SystemDocuments.ReadString(document, "lease_owner"),
        LeaseUntil = SystemDocuments.ReadTimestamp(document, "lease_until"),
        UpdatedAt = document.UpdatedAt,
    };
}
