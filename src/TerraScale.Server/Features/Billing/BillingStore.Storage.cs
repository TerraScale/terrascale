using System.Collections.Concurrent;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;
using TerraScale.Hosting;
using TerraScale.Server.Features.Analytics;
using TerraScale.Server.Features.Backups;
using TerraScale.Server.Features.Replication;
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
    private readonly record struct CachedOwnerStorage(string[] ProjectIds, long DatabaseBytes, long BackupBytes, long MeasuredAt);

    private readonly union OwnerStorageOutcome(CachedOwnerStorage, BillingStorageError);

    private readonly union StorageSumOutcome(StorageBreakdownBytes, BillingStorageError);

    private readonly union GroupedTotalsOutcome(Dictionary<string, long>, BillingStorageError);

    private sealed class BillingStorageCache : IDisposable
    {
        private const int MaxOwners = 16_384;
        private const int MaxProjectOwnerEntries = 65_536;

        private const long MaxStorageQuotaHeadroomBudgetBytes = 4L * 1024 * 1024;
        private const long MinBatchEstimateBytes = 512L;

        private sealed record CachedQuota(QuotaAvailable Quota, DateTimeOffset ExpiresAt, DateTimeOffset PeriodEnd, long Epoch)
        {
            public QuotaCheckOutcome Current => Quota.Operations is { Exhausted: true }
                ? new PlanLimitExceeded(Quota.Resource, Quota.PlanSlug, Quota.Limit, Math.Max(Quota.Used, Quota.Limit))
                : Quota;
        }

        private sealed class StorageQuotaEntry(QuotaCheckOutcome outcome, DateTimeOffset expiresAt, long remainingBudgetBytes)
        {
            private long _remainingBudget = remainingBudgetBytes;

            public QuotaCheckOutcome Outcome { get; } = outcome;

            public DateTimeOffset ExpiresAt { get; } = expiresAt;

            public bool HasBudget => Volatile.Read(ref _remainingBudget) >= 0;

            public bool TryConsume(long bytes) => Interlocked.Add(ref _remainingBudget, -bytes) > 0;
        }

        private readonly TimeProvider _timeProvider;
        private readonly Lock _billingGate = new();
        private readonly Dictionary<string, AccountBilling> _accounts = new(StringComparer.Ordinal);
        private IReadOnlyList<PlanInfo>? _plans;
        private long _billingEpoch;
        private readonly EventInvalidatedCache<string, CachedOwnerStorage> _ownerStorage = new(MaxOwners, StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, string> _ownerByProjectId = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, string> _underscoreProjectOwners = new(StringComparer.Ordinal);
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

        private readonly KeyedGatePool _borrow = new();
        private readonly AnalyticsStore _analytics;
        private readonly PeerDiscovery _discovery;
        private readonly PeerHttpClient _peers;
        private readonly string _node;
        private readonly Dictionary<string, long> _members = new(StringComparer.Ordinal);
        private DateTimeOffset _membershipEnd;
        private IReadOnlyList<PeerDescriptor>? _knownPeers;
        private int _rank;

        public BillingStorageCache(DocumentEngine engine, TimeProvider timeProvider, AnalyticsStore analytics, PeerDiscovery discovery, PeerHttpClient peers)
        {
            _timeProvider = timeProvider;
            _node = engine.NodeId;
            _analytics = analytics;
            _discovery = discovery;
            _peers = peers;
            _localCommitSub = engine.AddLocalCommitListener(OnCommit);
            _remoteApplySub = engine.AddRemoteApplyListener(OnCommit);
            _restoredSub = engine.AddDatabaseRestoredListener(OnDatabaseRestored);
            _deletedSub = engine.AddDatabaseDeletedListener(OnDatabaseDeleted);
        }

        public long CaptureOwnerStorageEpoch() => _ownerStorage.CaptureEpoch();

        public long CaptureRequestQuotaEpoch() => Interlocked.Read(ref _requestQuotaEpoch);

        public long CaptureStorageQuotaEpoch() => Interlocked.Read(ref _storageQuotaEpoch);

        public IReadOnlyList<PlanInfo>? FindPlans(out long epoch)
        {
            lock (_billingGate)
            {
                epoch = _billingEpoch;
                return _plans;
            }
        }

        public IReadOnlyList<PlanInfo> RememberPlans(IReadOnlyList<PlanInfo> plans, long epoch)
        {
            lock (_billingGate)
            {
                if (epoch == _billingEpoch)
                {
                    _plans = plans;
                }
            }

            return plans;
        }

        public AccountBilling? FindAccount(string userId, out long epoch)
        {
            lock (_billingGate)
            {
                epoch = _billingEpoch;
                return _accounts.GetValueOrDefault(userId);
            }
        }

        public AccountBilling RememberAccount(AccountBilling account, long epoch)
        {
            lock (_billingGate)
            {
                if (epoch == _billingEpoch && account.LiveSubscriptions.Count <= 1)
                {
                    if (_accounts.Count >= MaxOwners)
                    {
                        _accounts.Clear();
                    }

                    _accounts[account.Subscription.UserId] = account;
                }
            }

            return account;
        }

        private void ClearBilling(bool clearPlans)
        {
            lock (_billingGate)
            {
                _billingEpoch++;
                _accounts.Clear();
                if (clearPlans)
                {
                    _plans = null;
                }
            }
        }

        public bool TryGetOwnerStorage(string ownerId, out CachedOwnerStorage storage) =>
            _ownerStorage.TryGet(ownerId, out storage) && _timeProvider.GetElapsedTime(storage.MeasuredAt) < RequestQuotaCacheTtl;

        public void SetOwnerStorage(string ownerId, CachedOwnerStorage storage, long epoch)
        {
            if (_ownerByProjectId.Count + storage.ProjectIds.Length > MaxProjectOwnerEntries)
            {
                _ownerStorage.Clear();
                ClearProjectOwners();
                ClearStorageQuotas();
            }

            for (var i = 0; i < storage.ProjectIds.Length; i++)
            {
                var projectId = storage.ProjectIds[i];
                _ownerByProjectId[projectId] = ownerId;
                if (projectId.Contains('_'))
                {
                    _underscoreProjectOwners[projectId] = ownerId;
                }
            }

            _ownerStorage.Set(ownerId, storage, epoch);
        }

        private void ClearProjectOwners()
        {
            _ownerByProjectId.Clear();
            _underscoreProjectOwners.Clear();
        }

        private bool TryResolveOwnerByDbKey(string databaseKey, out string ownerId)
        {
            if (databaseKey.Length > 3 && databaseKey[0] == 'p' && databaseKey[1] == '_')
            {
                var sep = databaseKey.IndexOf('_', 2);
                if (sep > 2 && _ownerByProjectId.TryGetValue(databaseKey[2..sep], out ownerId!))
                {
                    return true;
                }

                if (!_underscoreProjectOwners.IsEmpty)
                {
                    var rest = databaseKey.AsSpan(2);
                    foreach (var pair in _underscoreProjectOwners)
                    {
                        var projectId = pair.Key;
                        if (rest.Length > projectId.Length + 1
                            && rest.StartsWith(projectId, StringComparison.Ordinal)
                            && rest[projectId.Length] == '_')
                        {
                            ownerId = pair.Value;
                            return true;
                        }
                    }
                }
            }

            ownerId = string.Empty;
            return false;
        }

        public bool TryGetRequestQuota((string OwnerId, string ProjectId) key, out QuotaCheckOutcome outcome)
        {
            if (_requestQuota.TryGetValue(key, out var cached)
                && cached.Epoch == CaptureRequestQuotaEpoch()
                && cached.ExpiresAt > _timeProvider.GetUtcNow())
            {
                outcome = cached.Current;
                return true;
            }

            outcome = default;
            return false;
        }

        private bool UpdateMembership(DateTimeOffset end)
        {
            var peers = _discovery.GetPeers();
            if (_membershipEnd == end && ReferenceEquals(peers, _knownPeers))
            {
                return true;
            }

            var scope = PeriodFor(end);
            if (_membershipEnd != end)
            {
                _members.Clear();
                if (!_analytics.TryTransfers(scope, _members)) { return false; }
                _membershipEnd = end;
                _knownPeers = null;
            }

            foreach (var member in peers.Select(static peer => peer.Node).Append(_node))
            {
                if (!_members.ContainsKey(member) && !_analytics.TryTransfers(scope, _members, member, 0))
                {
                    return false;
                }
            }

            _rank = _members.Keys.Count(name => string.CompareOrdinal(name, _node) < 0);
            _knownPeers = peers;
            return true;
        }

        public QuotaCheckOutcome? SetRequestQuota(
            (string OwnerId, string ProjectId) key,
            QuotaAvailable quota,
            long localPersisted,
            DateTimeOffset periodEnd,
            long epoch)
        {
            lock (_billingGate)
            {
                var now = _timeProvider.GetUtcNow();
                if (epoch != _requestQuotaEpoch || now >= periodEnd)
                {
                    return null;
                }

                _requestQuota.TryGetValue(key, out var previous);
                if (quota.Limit < long.MaxValue)
                {
                    if (!UpdateMembership(periodEnd))
                    {
                        return new BillingStorageError("The regional operation allowance could not be loaded.");
                    }

                    var allowance = previous?.PeriodEnd == periodEnd ? previous.Quota.Operations : null;
                    allowance ??= new OperationAllowance(key.OwnerId, key.ProjectId, periodEnd, _analytics, _discovery, _peers, _borrow);
                    allowance.Refresh(quota.Limit, quota.Used, localPersisted, _members.Count, _rank);
                    quota = quota with { Operations = allowance };
                }

                if (previous is null && ++_requestQuotaCount > MaxCachedQuotaEntries)
                {
                    foreach (var entry in _requestQuota.OrderBy(static pair => pair.Value.ExpiresAt).Take(MaxCachedQuotaEntries / 8))
                    {
                        if (_requestQuota.TryRemove(entry.Key, out _))
                        {
                            _requestQuotaCount--;
                        }
                    }
                }

                var expires = now + RequestQuotaCacheTtl;
                var cached = new CachedQuota(quota, expires < periodEnd ? expires : periodEnd, periodEnd, epoch);
                _requestQuota[key] = cached;
                return cached.Current;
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
            _borrow.Dispose();
            _localCommitSub.Dispose();
            _remoteApplySub.Dispose();
            _restoredSub.Dispose();
            _deletedSub.Dispose();
        }

        private void OnCommit(CommittedOpBatch batch)
        {
            if (!PlatformStorage.IsIdentityStore(batch.DatabaseKey))
            {
                if (TryResolveOwnerByDbKey(batch.DatabaseKey, out var ownerId))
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
                    else if (string.Equals(collection, RequestBudgets, StringComparison.Ordinal))
                    {
                        ClearRequestQuotas();
                    }
                    else if (string.Equals(collection, SubscriptionsCol, StringComparison.Ordinal)
                        || string.Equals(collection, BillingEventsCol, StringComparison.Ordinal))
                    {
                        clearEffective = true;
                    }
                    else if (string.Equals(collection, ProjectsCol, StringComparison.Ordinal)
                        || string.Equals(collection, DatabasesCol, StringComparison.Ordinal)
                        || string.Equals(collection, BackupStore.BackupsCollection, StringComparison.Ordinal)
                        || string.Equals(collection, TieredStorageStore.Collection, StringComparison.Ordinal)
                        || string.Equals(collection, HostingSchema.Releases, StringComparison.Ordinal)
                        || string.Equals(collection, HostingSchema.Payments, StringComparison.Ordinal)
                        || string.Equals(collection, HostingSchema.State, StringComparison.Ordinal))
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

            if (clearEffective)
            {
                ClearBilling(clearPlans);
                ClearRequestQuotas();
                ClearStorageQuotas();
            }

            if (clearStorage)
            {
                _ownerStorage.Clear();
                ClearProjectOwners();
                ClearStorageQuotas();
            }
        }

        private void OnDatabaseRestored(DatabaseRestoredEvent restored)
        {
            if (PlatformStorage.IsIdentityStore(restored.DatabaseKey))
            {
                ClearAll();
                return;
            }

            if (TryResolveOwnerByDbKey(restored.DatabaseKey, out var ownerId))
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
            if (PlatformStorage.IsIdentityStore(deleted.DatabaseKey))
            {
                ClearAll();
                return;
            }

            if (TryResolveOwnerByDbKey(deleted.DatabaseKey, out var ownerId))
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
            ClearBilling(clearPlans: true);
            _ownerStorage.Clear();
            ClearProjectOwners();
            lock (_billingGate)
            {
                ClearRequestQuotas();
                _requestQuota.Clear();
                _requestQuotaCount = 0;
            }
            ClearStorageQuotas();
        }

        private void ClearRequestQuotas() => Interlocked.Increment(ref _requestQuotaEpoch);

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
        var projects = await ListCustomerProjectIdsAsync(ownerId, cancellationToken);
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
        _cache.SetOwnerStorage(ownerId, empty, epoch);
        return empty;
    }

    private async ValueTask<OwnerStorageOutcome> ComputeProjectsNonFileBytesAsync(
        string ownerId,
        string[] projectIds,
        long epoch,
        CancellationToken cancellationToken)
    {
        var measured = await storageMeter.MeasureDatabasesAsync(projectIds, null, cancellationToken);
        return measured switch
        {
            IReadOnlyDictionary<string, DatabaseStorage> projects => CacheOwnerStorage(ownerId, projectIds, projects, epoch),
            BillingStorageError failure => failure,
        };
    }

    private CachedOwnerStorage CacheOwnerStorage(
        string ownerId,
        string[] projectIds,
        IReadOnlyDictionary<string, DatabaseStorage> projects,
        long epoch)
    {
        var computed = new CachedOwnerStorage(
            projectIds,
            projects.Values.Sum(static storage => storage.DatabaseBytes),
            projects.Values.Sum(static storage => storage.BackupBytes),
            timeProvider.GetTimestamp());
        _cache.SetOwnerStorage(ownerId, computed, epoch);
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

    private async ValueTask<GroupedTotalsOutcome> SumAcrossProjectsAsync(
        string collection,
        string[] projectIds,
        Func<FilterNode, FilterNode> filterFor,
        AggregateMetric metric,
        CancellationToken cancellationToken,
        string groupBy = "project_id")
    {
        var totals = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var chunk in projectIds.Chunk(QueryLimits.MaxInValues))
        {
            var request = new AggregateRequest(
                Where: filterFor(new FilterNode(FilterOperator.In, "project_id", StringArray(chunk))),
                GroupBy: [groupBy],
                Metrics: [metric]);
            var res = await engine.AggregateAsync(Db, collection, request, cancellationToken);
            var failure = res switch
            {
                AggregateResponse r => Collect(totals, r, groupBy, metric.As),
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

    private static BillingStorageError? Collect(Dictionary<string, long> totals, AggregateResponse response, string groupBy, string metric)
    {
        foreach (var row in response.Rows)
        {
            if (row.TryGetValue(groupBy, out var key) && key.ValueKind == JsonValueKind.String && key.GetString() is { } id
                && OptionalLong(row, metric) is { } total)
            {
                totals[id] = totals.GetValueOrDefault(id) + total;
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
