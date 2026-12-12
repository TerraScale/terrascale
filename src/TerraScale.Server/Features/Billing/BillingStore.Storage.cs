using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;
using TerraScale.Server.Features.Backups;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public readonly record struct StorageBreakdownBytes(long ObjectBytes, long DatabaseBytes, long BackupBytes)
{
    public long Total => ObjectBytes + DatabaseBytes + BackupBytes;
}

public sealed partial class BillingStore
{
    private const int DocPageSize = 500;

    private readonly record struct CachedOwnerStorage(string[] ProjectIds, long DatabaseBytes, long BackupBytes, long MeasuredAt);

    private readonly union OwnerStorageOutcome(CachedOwnerStorage, BillingStorageError);

    private readonly union StorageSumOutcome(StorageBreakdownBytes, BillingStorageError);

    private readonly union GroupedTotalsOutcome(Dictionary<string, long>, BillingStorageError);

    private readonly union DocListOutcome(List<StoredDocument>, BillingStorageError);

    private readonly union ColdBytesOutcome(Dictionary<string, long>, BillingStorageError);

    private readonly union PageOutcome(QueryResponse, BillingStorageError);

    private sealed class BillingStorageCache : IDisposable
    {
        private const int MaxPlans = 64;
        private const int MaxOwners = 16_384;
        private const int MaxDbOwnerEntries = 65_536;

        private const long MaxStorageQuotaHeadroomBudgetBytes = 4L * 1024 * 1024;
        private const long MinBatchEstimateBytes = 512L;

        private readonly record struct CachedQuota(QuotaCheckOutcome Outcome, DateTimeOffset ExpiresAt);

        private sealed class StorageQuotaEntry(QuotaCheckOutcome outcome, DateTimeOffset expiresAt, long remainingBudgetBytes)
        {
            private long _remainingBudget = remainingBudgetBytes;

            public QuotaCheckOutcome Outcome { get; } = outcome;

            public DateTimeOffset ExpiresAt { get; } = expiresAt;

            public bool HasBudget => Volatile.Read(ref _remainingBudget) >= 0;

            public bool TryConsume(long bytes) => Interlocked.Add(ref _remainingBudget, -bytes) > 0;
        }

        private readonly TimeProvider _timeProvider;
        private readonly EventInvalidatedCache<string, PlanInfo> _planBySlug = new(MaxPlans, StringComparer.Ordinal);
        private readonly EventInvalidatedCache<string, PlanInfo> _effectivePlans = new(MaxOwners, StringComparer.Ordinal);
        private readonly EventInvalidatedCache<string, CachedOwnerStorage> _ownerStorage = new(MaxOwners, StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, string> _ownerByDbKey = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<(string OwnerId, string ProjectId), CachedQuota> _requestQuota =
            new(OrdinalPairComparer.Instance);
        private readonly ConcurrentDictionary<string, StorageQuotaEntry> _storageQuota = new(StringComparer.Ordinal);
        private readonly IDisposable _localCommitSub;
        private readonly IDisposable _remoteApplySub;
        private readonly IDisposable _restoredSub;
        private readonly IDisposable _deletedSub;
        private int _requestQuotaCount;
        private int _storageQuotaCount;
        private long _requestQuotaEpoch;
        private long _storageQuotaEpoch;

        public BillingStorageCache(DocumentEngine engine, TimeProvider timeProvider)
        {
            _timeProvider = timeProvider;
            _localCommitSub = engine.AddLocalCommitListener(OnCommit);
            _remoteApplySub = engine.AddRemoteApplyListener(OnCommit);
            _restoredSub = engine.AddDatabaseRestoredListener(OnDatabaseRestored);
            _deletedSub = engine.AddDatabaseDeletedListener(OnDatabaseDeleted);
        }

        public long CapturePlanBySlugEpoch() => _planBySlug.CaptureEpoch();

        public long CaptureEffectivePlanEpoch() => _effectivePlans.CaptureEpoch();

        public long CaptureOwnerStorageEpoch() => _ownerStorage.CaptureEpoch();

        public long CaptureRequestQuotaEpoch() => Interlocked.Read(ref _requestQuotaEpoch);

        public long CaptureStorageQuotaEpoch() => Interlocked.Read(ref _storageQuotaEpoch);

        public bool TryGetPlanBySlug(string slug, [NotNullWhen(true)] out PlanInfo? plan) =>
            _planBySlug.TryGet(slug, out plan);

        public void SetPlanBySlug(string slug, PlanInfo plan, long epoch) =>
            _planBySlug.Set(slug, plan, epoch);

        public bool TryGetEffectivePlan(string userId, [NotNullWhen(true)] out PlanInfo? plan) =>
            _effectivePlans.TryGet(userId, out plan);

        public void SetEffectivePlan(string userId, PlanInfo plan, long epoch) =>
            _effectivePlans.Set(userId, plan, epoch);

        public bool TryGetOwnerStorage(string ownerId, out CachedOwnerStorage storage) =>
            _ownerStorage.TryGet(ownerId, out storage) && _timeProvider.GetElapsedTime(storage.MeasuredAt) < RequestQuotaCacheTtl;

        public void SetOwnerStorage(string ownerId, CachedOwnerStorage storage, List<string> databaseKeys, long epoch)
        {
            if (_ownerByDbKey.Count + databaseKeys.Count > MaxDbOwnerEntries)
            {
                _ownerStorage.Clear();
                _ownerByDbKey.Clear();
                ClearStorageQuotas();
            }

            for (var i = 0; i < databaseKeys.Count; i++)
            {
                _ownerByDbKey[databaseKeys[i]] = ownerId;
            }

            _ownerStorage.Set(ownerId, storage, epoch);
        }

        public bool TryGetRequestQuota((string OwnerId, string ProjectId) key, out QuotaCheckOutcome outcome)
        {
            if (_requestQuota.TryGetValue(key, out var cached) && cached.ExpiresAt > _timeProvider.GetUtcNow())
            {
                outcome = cached.Outcome;
                return true;
            }

            outcome = default;
            return false;
        }

        public void SetRequestQuota(
            (string OwnerId, string ProjectId) key,
            QuotaCheckOutcome outcome,
            DateTimeOffset expiresAt,
            long epoch)
        {
            if (Volatile.Read(ref _requestQuotaEpoch) != epoch)
            {
                return;
            }

            StoreQuota(_requestQuota, ref _requestQuotaCount, key, new CachedQuota(outcome, expiresAt));
            Thread.MemoryBarrier();
            if (Volatile.Read(ref _requestQuotaEpoch) != epoch && _requestQuota.TryRemove(key, out _))
            {
                Interlocked.Decrement(ref _requestQuotaCount);
            }
        }

        public bool TryGetStorageQuota(string ownerId, out QuotaCheckOutcome outcome)
        {
            if (_storageQuota.TryGetValue(ownerId, out var cached)
                && cached.ExpiresAt > _timeProvider.GetUtcNow()
                && (cached.Outcome is not QuotaAvailable || cached.HasBudget))
            {
                outcome = cached.Outcome;
                return true;
            }

            outcome = default;
            return false;
        }

        public void SetStorageQuota(string ownerId, QuotaCheckOutcome outcome, DateTimeOffset expiresAt, long epoch)
        {
            if (Volatile.Read(ref _storageQuotaEpoch) != epoch)
            {
                return;
            }

            var remainingBudget = outcome switch
            {
                QuotaAvailable avail => Math.Min(
                    MaxStorageQuotaHeadroomBudgetBytes,
                    (avail.Limit > avail.Used ? avail.Limit - avail.Used : 0L) / 2),
                PlanLimitExceeded => 0L,
                BillingStorageError => 0L,
            };
            StoreQuota(_storageQuota, ref _storageQuotaCount, ownerId, new StorageQuotaEntry(outcome, expiresAt, remainingBudget));
            Thread.MemoryBarrier();
            if (Volatile.Read(ref _storageQuotaEpoch) != epoch && _storageQuota.TryRemove(ownerId, out _))
            {
                Interlocked.Decrement(ref _storageQuotaCount);
            }
        }

        public void Dispose()
        {
            _localCommitSub.Dispose();
            _remoteApplySub.Dispose();
            _restoredSub.Dispose();
            _deletedSub.Dispose();
        }

        private void OnCommit(CommittedOpBatch batch)
        {
            if (!string.Equals(batch.DatabaseKey, SystemStore.SystemDb, StringComparison.Ordinal))
            {
                if (_ownerByDbKey.TryGetValue(batch.DatabaseKey, out var ownerId))
                {
                    _ownerStorage.Invalidate(ownerId);
                    if (_storageQuota.TryGetValue(ownerId, out var cached)
                        && cached.Outcome is QuotaAvailable
                        && cached.ExpiresAt > _timeProvider.GetUtcNow()
                        && cached.TryConsume(EstimateBatchBytes(batch)))
                    {
                        return;
                    }

                    InvalidateStorageQuota(ownerId);
                }

                return;
            }

            var clearPlans = false;
            var clearEffective = false;
            var clearStorage = false;
            if (batch.SeqsChangingOtherRows.Count > 0)
            {
                clearPlans = true;
                clearEffective = true;
                clearStorage = true;
            }
            else
            {
                for (var i = 0; i < batch.Entries.Count; i++)
                {
                    var entry = batch.Entries[i];
                    var collection = entry.Collection;
                    if (string.Equals(collection, PlansCol, StringComparison.Ordinal))
                    {
                        clearPlans = true;
                        clearEffective = true;
                    }
                    else if (string.Equals(collection, SubscriptionsCol, StringComparison.Ordinal)
                        || string.Equals(collection, BillingEventsCol, StringComparison.Ordinal))
                    {
                        clearEffective = true;
                    }
                    else if (string.Equals(collection, ProjectsCol, StringComparison.Ordinal)
                        || string.Equals(collection, DatabasesCol, StringComparison.Ordinal)
                        || string.Equals(collection, BackupStore.BackupsCollection, StringComparison.Ordinal)
                        || string.Equals(collection, TieredStorageStore.Collection, StringComparison.Ordinal))
                    {
                        clearStorage = true;
                    }
                    else if (string.Equals(collection, UsersCol, StringComparison.Ordinal)
                        && entry.Kind is OpLogKinds.DocumentDelete or OpLogKinds.CollectionDrop)
                    {
                        clearEffective = true;
                        clearStorage = true;
                    }
                }
            }

            if (clearPlans)
            {
                _planBySlug.Clear();
            }

            if (clearEffective)
            {
                _effectivePlans.Clear();
                ClearRequestQuotas();
                ClearStorageQuotas();
            }

            if (clearStorage)
            {
                _ownerStorage.Clear();
                _ownerByDbKey.Clear();
                ClearStorageQuotas();
            }
        }

        private void OnDatabaseRestored(DatabaseRestoredEvent restored)
        {
            if (string.Equals(restored.DatabaseKey, SystemStore.SystemDb, StringComparison.Ordinal))
            {
                ClearAll();
                return;
            }

            if (_ownerByDbKey.TryGetValue(restored.DatabaseKey, out var ownerId))
            {
                _ownerStorage.Invalidate(ownerId);
                InvalidateStorageQuota(ownerId);
                return;
            }

            _ownerStorage.Clear();
            ClearStorageQuotas();
        }

        private void OnDatabaseDeleted(TerraScale.Engine.DatabaseDeletedEvent deleted)
        {
            if (string.Equals(deleted.DatabaseKey, SystemStore.SystemDb, StringComparison.Ordinal))
            {
                ClearAll();
                return;
            }

            if (_ownerByDbKey.TryRemove(deleted.DatabaseKey, out var ownerId))
            {
                _ownerStorage.Invalidate(ownerId);
                InvalidateStorageQuota(ownerId);
                return;
            }

            _ownerStorage.Clear();
            ClearStorageQuotas();
        }

        private void ClearAll()
        {
            _planBySlug.Clear();
            _effectivePlans.Clear();
            _ownerStorage.Clear();
            _ownerByDbKey.Clear();
            ClearRequestQuotas();
            ClearStorageQuotas();
        }

        private void ClearRequestQuotas()
        {
            Interlocked.Increment(ref _requestQuotaEpoch);
            _requestQuota.Clear();
            Volatile.Write(ref _requestQuotaCount, 0);
        }

        private void ClearStorageQuotas()
        {
            Interlocked.Increment(ref _storageQuotaEpoch);
            _storageQuota.Clear();
            Volatile.Write(ref _storageQuotaCount, 0);
        }

        public void InvalidateStorageQuota(string ownerId)
        {
            Interlocked.Increment(ref _storageQuotaEpoch);
            if (_storageQuota.TryRemove(ownerId, out _))
            {
                Interlocked.Decrement(ref _storageQuotaCount);
            }
        }

        private static long EstimateBatchBytes(CommittedOpBatch batch)
        {
            var bytes = 0L;
            var entries = batch.Entries;
            for (var i = 0; i < entries.Count; i++)
            {
                var payloadLength = entries[i].Payload?.Length ?? 0;
                bytes += (payloadLength * 2L) + MinBatchEstimateBytes;
            }

            return Math.Max(bytes, MinBatchEstimateBytes);
        }

        private static void StoreQuota<TKey, TValue>(
            ConcurrentDictionary<TKey, TValue> cache,
            ref int count,
            TKey key,
            TValue entry)
            where TKey : notnull
        {
            if (cache.TryAdd(key, entry))
            {
                if (Interlocked.Increment(ref count) > MaxCachedQuotaEntries)
                {
                    cache.Clear();
                    Volatile.Write(ref count, 0);
                    if (cache.TryAdd(key, entry))
                    {
                        Interlocked.Increment(ref count);
                    }
                }

                return;
            }

            cache[key] = entry;
        }
    }

    private ValueTask<OwnerStorageOutcome> GetOwnerStorageCachedAsync(string ownerId, CancellationToken cancellationToken)
    {
        if (_cache.TryGetOwnerStorage(ownerId, out var cached))
        {
            return ValueTask.FromResult<OwnerStorageOutcome>(cached);
        }

        return ComputeOwnerStorageAsync(ownerId, cancellationToken);
    }

    private async ValueTask<OwnerStorageOutcome> ComputeOwnerStorageAsync(string ownerId, CancellationToken cancellationToken)
    {
        var epoch = _cache.CaptureOwnerStorageEpoch();
        var projects = await ListAllIdsAsync(ProjectsCol, CustomerProjectsOwnedBy(ownerId), [], cancellationToken);
        return projects switch
        {
            string[] { Length: 0 } => CacheEmptyOwnerStorage(ownerId, epoch),
            string[] projectIds => await ComputeProjectsNonFileBytesAsync(ownerId, projectIds, epoch, cancellationToken),
            BillingStorageError s => s,
        };
    }

    private CachedOwnerStorage CacheEmptyOwnerStorage(string ownerId, long epoch)
    {
        var empty = new CachedOwnerStorage([], 0, 0, timeProvider.GetTimestamp());
        _cache.SetOwnerStorage(ownerId, empty, [], epoch);
        return empty;
    }

    private async ValueTask<OwnerStorageOutcome> ComputeProjectsNonFileBytesAsync(
        string ownerId,
        string[] projectIds,
        long epoch,
        CancellationToken cancellationToken)
    {
        long databaseBytes = 0;
        long backupBytes = 0;
        var databaseKeys = new List<string>();
        foreach (var chunk in projectIds.Chunk(QueryLimits.MaxInValues))
        {
            var inProjects = new FilterNode(FilterOperator.In, "project_id", StringArray(chunk));
            var databases = await SumDatabaseBytesAsync(inProjects, databaseKeys, cancellationToken);
            if (databases is BillingStorageError databaseFailure)
            {
                return databaseFailure;
            }

            var backups = await SumFieldAsync(
                BackupStore.BackupsCollection,
                new FilterNode(FilterOperator.And, Children: [inProjects, Eq("status", BackupStatus.Completed)]),
                "compressed_bytes",
                cancellationToken);
            if (backups is BillingStorageError backupFailure)
            {
                return backupFailure;
            }

            databaseBytes += databases is long d ? d : 0;
            backupBytes += backups is long b ? b : 0;
        }

        var computed = new CachedOwnerStorage(projectIds, databaseBytes, backupBytes, timeProvider.GetTimestamp());
        _cache.SetOwnerStorage(ownerId, computed, databaseKeys, epoch);
        return computed;
    }

    private async ValueTask<StorageSumOutcome> SumOwnerStorageBreakdownAsync(string ownerId, CancellationToken cancellationToken)
    {
        var ownerStorage = await GetOwnerStorageCachedAsync(ownerId, cancellationToken);
        return ownerStorage switch
        {
            CachedOwnerStorage storage => await CompleteBreakdownAsync(storage, cancellationToken),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<StorageSumOutcome> CompleteBreakdownAsync(CachedOwnerStorage storage, CancellationToken cancellationToken)
    {
        if (storage.ProjectIds.Length == 0)
        {
            return new StorageBreakdownBytes(0, storage.DatabaseBytes, storage.BackupBytes);
        }

        if (fileCatalog.TryGetCachedProjectsBytes(storage.ProjectIds, out var cachedObjectBytes))
        {
            return new StorageBreakdownBytes(cachedObjectBytes, storage.DatabaseBytes, storage.BackupBytes);
        }

        var statsOutcome = await fileCatalog.GetProjectsStatsAsync(storage.ProjectIds, cancellationToken);
        return statsOutcome switch
        {
            IReadOnlyList<ProjectFileStats> stats => new StorageBreakdownBytes(
                stats.Sum(static item => item.TotalBytes),
                storage.DatabaseBytes,
                storage.BackupBytes),
            FileCatalogStorageError error => new BillingStorageError(error.Message),
        };
    }

    private async ValueTask<CountOutcome> SumDatabaseBytesAsync(
        FilterNode inProjects,
        List<string> collectedKeys,
        CancellationToken cancellationToken)
    {
        var databases = await ListAllDocsAsync(DatabasesCol, inProjects, ["project_id", "name"], cancellationToken);
        if (databases is not List<StoredDocument> databaseDocs)
        {
            return databases is BillingStorageError failure ? failure : 0L;
        }

        var cold = await ColdDatabaseBytesAsync(inProjects, cancellationToken);
        if (cold is not Dictionary<string, long> coldBytes)
        {
            return cold is BillingStorageError coldFailure ? coldFailure : 0L;
        }

        long total = 0;
        for (var i = 0; i < databaseDocs.Count; i++)
        {
            var key = SystemStore.ResolveEngineKey(
                RequiredString(databaseDocs[i].Data, "project_id"),
                RequiredString(databaseDocs[i].Data, "name"));
            collectedKeys.Add(key);
            var local = StorageMeter.DatabaseFileBytes(engine.ResolveDatabasePath(key));
            total += local > 0 ? local : coldBytes.GetValueOrDefault(key);
        }

        return total;
    }

    private async ValueTask<ColdBytesOutcome> ColdDatabaseBytesAsync(FilterNode inProjects, CancellationToken cancellationToken)
    {
        var states = await ListAllDocsAsync(
            TieredStorageStore.Collection,
            new FilterNode(FilterOperator.And, Children: [inProjects, Eq("tier", StorageTier.Cold)]),
            null,
            cancellationToken,
            missingIsEmpty: true);
        return states switch
        {
            List<StoredDocument> docs => DeduplicateColdBytes(docs),
            BillingStorageError s => s,
        };
    }

    private static Dictionary<string, long> DeduplicateColdBytes(List<StoredDocument> docs)
    {
        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        for (var i = 0; i < docs.Count; i++)
        {
            var key = RequiredString(docs[i].Data, "database_key");
            var bytes = OptionalLong(docs[i].Data, "raw_bytes") ?? OptionalLong(docs[i].Data, "compressed_bytes") ?? 0L;
            if (!result.TryGetValue(key, out var existing) || bytes > existing)
            {
                result[key] = bytes;
            }
        }

        return result;
    }

    private async ValueTask<DocListOutcome> ListAllDocsAsync(
        string collection,
        FilterNode filter,
        string[]? select,
        CancellationToken cancellationToken,
        bool missingIsEmpty = false)
    {
        var collected = new List<StoredDocument>();
        while (true)
        {
            var res = await engine.QueryAsync(
                Db,
                collection,
                new QueryRequest(
                    Where: filter,
                    Sort: [new SortSpec("id")],
                    Select: select,
                    Limit: DocPageSize,
                    Offset: collected.Count,
                    IncludeTotal: false),
                cancellationToken);
            PageOutcome outcome = res switch
            {
                QueryResponse r => r,
                CollectionNotFound when missingIsEmpty => new QueryResponse([], 0, DocPageSize, 0),
                CollectionNotFound nf => Failed(nf),
                EngineValidationFailure v => Failed(v),
                StorageFailure s => Failed(s),
            };
            if (outcome is BillingStorageError failure)
            {
                return failure;
            }

            var page = outcome is QueryResponse response ? response : new QueryResponse([], 0, DocPageSize, 0);
            collected.AddRange(page.Items);
            if (page.Items.Count < DocPageSize)
            {
                return collected;
            }
        }
    }

    private async ValueTask<GroupedTotalsOutcome> SumByProjectAsync(
        string collection,
        string[] projectIds,
        Func<FilterNode, FilterNode> filterFor,
        AggregateMetric metric,
        CancellationToken cancellationToken)
    {
        var totals = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var chunk in projectIds.Chunk(QueryLimits.MaxInValues))
        {
            var request = new AggregateRequest(
                Where: filterFor(new FilterNode(FilterOperator.In, "project_id", StringArray(chunk))),
                GroupBy: ["project_id"],
                Metrics: [metric]);
            var res = await engine.AggregateAsync(Db, collection, request, cancellationToken);
            var failure = res switch
            {
                AggregateResponse r => Collect(totals, r, metric.As),
                CollectionNotFound => null,
                EngineValidationFailure v => Failed(v),
                StorageFailure s => Failed(s),
            };
            if (failure is { } failed)
            {
                return failed;
            }
        }

        return totals;
    }

    private static BillingStorageError? Collect(Dictionary<string, long> totals, AggregateResponse response, string metric)
    {
        foreach (var row in response.Rows)
        {
            if (row.TryGetValue("project_id", out var project) && project.ValueKind == JsonValueKind.String && project.GetString() is { } projectId
                && OptionalLong(row, metric) is { } total)
            {
                totals[projectId] = total;
            }
        }

        return null;
    }

    private async ValueTask<CountOutcome> SumFieldAsync(string collection, FilterNode filter, string field, CancellationToken cancellationToken)
    {
        var request = new AggregateRequest(Where: filter, Metrics: [new AggregateMetric("total", AggregateFunction.Sum, field)]);
        var res = await engine.AggregateAsync(Db, collection, request, cancellationToken);
        return res switch
        {
            AggregateResponse r => AggregateLong(r, "total"),
            CollectionNotFound => 0L,
            EngineValidationFailure v => Failed(v),
            StorageFailure s => Failed(s),
        };
    }

    private static long? OptionalLong(IReadOnlyDictionary<string, JsonElement> data, string field) =>
        data.TryGetValue(field, out var element) && element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out var value)
            ? value
            : null;
}
