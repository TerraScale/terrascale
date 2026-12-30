using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Storage;
using TerraScale.Server.Features.Analytics;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public readonly record struct StorageBreakdownBytes(long ObjectBytes, long DatabaseBytes, long BackupBytes)
{
    public long Total => ObjectBytes + DatabaseBytes + BackupBytes;
}

public sealed partial class BillingStore
{
    internal sealed class CachedPlans
    {
        public static readonly CachedPlans Empty = new();

        public IReadOnlyList<PlanInfo> Plans { get; }

        public FrozenDictionary<string, PlanInfo> ById { get; }

        public FrozenDictionary<string, PlanInfo> BySlug { get; }

        public FrozenDictionary<string, PlanInfo> ByStripePriceId { get; }

        public PlanInfo? FreePlan { get; }

        public CachedAnalyticsJson PublicJsonResult { get; }

        private CachedPlans()
        {
            Plans = [];
            ById = FrozenDictionary<string, PlanInfo>.Empty;
            BySlug = FrozenDictionary<string, PlanInfo>.Empty;
            ByStripePriceId = FrozenDictionary<string, PlanInfo>.Empty;
            FreePlan = null;
            PublicJsonResult = CachedAnalyticsJson.Create(new PlanListResponse([]));
        }

        public CachedPlans(IReadOnlyList<PlanInfo> plans, ServerConfig config, IReadOnlyDictionary<string, string> formerIds)
        {
            Plans = plans;
            var byId = new Dictionary<string, PlanInfo>(plans.Count, StringComparer.Ordinal);
            var bySlug = new Dictionary<string, PlanInfo>(plans.Count, StringComparer.Ordinal);
            var byPrice = new Dictionary<string, PlanInfo>(plans.Count, StringComparer.Ordinal);
            PlanInfo? free = null;
            var readCdn = config.EdgeReadAuthEnabled
                ? new FreeReadCdnPolicy(config.ReadCdnTtlSeconds, config.ReadCdnSwrSeconds, config.EdgeReadTokenTtlSeconds)
                : null;
            var usageBilling = config.AutomaticUsageBilling ? "stripe" : config.PreviewUsageBilling ? "preview" : "off";
            var publicItems = new List<PlanInfo>(plans.Count);
            for (var i = 0; i < plans.Count; i++)
            {
                var plan = plans[i];
                byId[plan.Id] = plan;
                bySlug[plan.Slug] = plan;
                if (plan.StripePriceId is { Length: > 0 } priceId)
                {
                    byPrice.TryAdd(priceId, plan);
                }

                if (plan.Slug == FreePlanSlug)
                {
                    free = plan;
                }

                if (plan.Slug != "scale")
                {
                    publicItems.Add(plan with
                    {
                        FreeReadCdn = readCdn,
                        UsageBilling = plan.Slug is "pro" or "enterprise" ? usageBilling : null,
                    });
                }
            }

            foreach (var (formerId, slug) in formerIds)
            {
                if (bySlug.TryGetValue(slug, out var present))
                {
                    byId.TryAdd(formerId, present);
                }
            }

            ById = byId.ToFrozenDictionary(StringComparer.Ordinal);
            BySlug = bySlug.ToFrozenDictionary(StringComparer.Ordinal);
            ByStripePriceId = byPrice.ToFrozenDictionary(StringComparer.Ordinal);
            FreePlan = free;
            PublicJsonResult = CachedAnalyticsJson.Create(new PlanListResponse(publicItems.ToArray()));
        }
    }

    private sealed class OwnerLoadTracker
    {
        public sealed class LoadTicket(string ownerId, long globalEpoch)
        {
            public string OwnerId { get; } = ownerId;

            public long GlobalEpoch { get; } = globalEpoch;

            public volatile bool Dirty;
        }

        private readonly Lock _gate = new();
        private readonly Dictionary<string, List<LoadTicket>> _inFlight = new(StringComparer.Ordinal);
        private long _globalEpoch;

        public long GlobalEpoch => Volatile.Read(ref _globalEpoch);

        public LoadTicket BeginLoad(string ownerId)
        {
            lock (_gate)
            {
                var ticket = new LoadTicket(ownerId, _globalEpoch);
                if (!_inFlight.TryGetValue(ownerId, out var list))
                {
                    list = [];
                    _inFlight[ownerId] = list;
                }

                list.Add(ticket);
                return ticket;
            }
        }

        public void EndLoad(LoadTicket ticket)
        {
            lock (_gate)
            {
                RemoveLocked(ticket);
            }
        }

        public bool TryCommitLoad(LoadTicket ticket, Action commitAction)
        {
            lock (_gate)
            {
                RemoveLocked(ticket);
                if (ticket.Dirty || ticket.GlobalEpoch != _globalEpoch)
                {
                    return false;
                }

                commitAction();
                return true;
            }
        }

        public void InvalidateOwner(string ownerId, Action? removeAction = null)
        {
            lock (_gate)
            {
                if (_inFlight.TryGetValue(ownerId, out var list))
                {
                    for (var i = 0; i < list.Count; i++)
                    {
                        list[i].Dirty = true;
                    }
                }

                removeAction?.Invoke();
            }
        }

        public void MarkAllInFlightDirty()
        {
            lock (_gate)
            {
                foreach (var list in _inFlight.Values)
                {
                    for (var i = 0; i < list.Count; i++)
                    {
                        list[i].Dirty = true;
                    }
                }
            }
        }

        public void InvalidateAll(Action? clearAction = null)
        {
            lock (_gate)
            {
                Interlocked.Increment(ref _globalEpoch);
                foreach (var list in _inFlight.Values)
                {
                    for (var i = 0; i < list.Count; i++)
                    {
                        list[i].Dirty = true;
                    }
                }

                clearAction?.Invoke();
            }
        }

        private void RemoveLocked(LoadTicket ticket)
        {
            if (_inFlight.TryGetValue(ticket.OwnerId, out var list))
            {
                list.Remove(ticket);
                if (list.Count == 0)
                {
                    _inFlight.Remove(ticket.OwnerId);
                }
            }
        }
    }

    private readonly record struct CachedOwnerStorage(string[] ProjectIds, long DatabaseBytes, long BackupBytes, long MeasuredAt);

    private readonly union OwnerStorageOutcome(CachedOwnerStorage, BillingStorageError);

    public void InvalidateProjectStorageQuota(string ownerId, string projectId)
    {
        _cache.InvalidateStorageQuota(ownerId);
        _cache.InvalidateProjectStorageQuota(projectId);
    }

    private readonly union StorageSumOutcome(StorageBreakdownBytes, BillingStorageError);

    private readonly union GroupedTotalsOutcome(Dictionary<string, long>, BillingStorageError);

    private sealed partial class BillingStorageCache : IDisposable
    {
        private const int MaxOwners = 16_384;
        private const int MaxProjectOwnerEntries = 65_536;

        private const long MaxStorageQuotaHeadroomBudgetBytes = 16L * 1024 * 1024;
        private const long MinBatchEstimateBytes = 512L;

        private readonly TimeProvider _timeProvider;
        private readonly bool _useTickCount64;
        private readonly Lock _plansGate = new();
        private CachedPlans? _plans;
        private long _plansEpoch;

        private readonly Lock _projectPlansGate = new();
        private FrozenDictionary<string, ProjectPlanOverrideRecord>? _projectPlanOverrides;
        private long _projectPlanOverridesEpoch;

        private readonly OwnerLoadTracker _ownerStorageTracker = new();
        private readonly ConcurrentDictionary<string, CachedOwnerStorage> _ownerStorage = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, string> _ownerByProjectId = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, string> _underscoreProjectOwners = new(StringComparer.Ordinal);
        private int _ownerStorageCount;

        private readonly OwnerLoadTracker _storageLimitTracker = new();
        private readonly ConcurrentDictionary<string, long> _storageLimits = new(StringComparer.Ordinal);
        private int _storageLimitCount;

        private readonly IDisposable _localCommitSub;
        private readonly IDisposable _remoteApplySub;
        private readonly IDisposable _restoredSub;
        private readonly IDisposable _deletedSub;

        private readonly KeyedGatePool _borrow = new();
        private readonly AnalyticsStore _analytics;
        private readonly PeerDiscovery _discovery;
        private readonly PeerHttpClient _peers;
        private readonly string _node;

        public BillingStorageCache(
            DocumentEngine engine,
            TimeProvider timeProvider,
            AnalyticsStore analytics,
            PeerDiscovery discovery,
            PeerHttpClient peers)
        {
            _timeProvider = timeProvider;
            _useTickCount64 = ReferenceEquals(timeProvider, TimeProvider.System);
            _node = engine.NodeId;
            _analytics = analytics;
            _discovery = discovery;
            _peers = peers;
            _localCommitSub = engine.AddLocalCommitListener(OnCommit);
            _remoteApplySub = engine.AddRemoteApplyListener(OnCommit);
            _restoredSub = engine.AddDatabaseRestoredListener(OnDatabaseRestored);
            _deletedSub = engine.AddDatabaseDeletedListener(OnDatabaseDeleted);
        }

        public CachedPlans? FindCachedPlans(out long epoch)
        {
            epoch = Volatile.Read(ref _plansEpoch);
            return Volatile.Read(ref _plans);
        }

        public CachedPlans RememberPlans(CachedPlans plans, long epoch)
        {
            lock (_plansGate)
            {
                if (epoch == Volatile.Read(ref _plansEpoch))
                {
                    Volatile.Write(ref _plans, plans);
                }
            }

            return plans;
        }

        private void ClearPlans()
        {
            lock (_plansGate)
            {
                Interlocked.Increment(ref _plansEpoch);
                Volatile.Write(ref _plans, null);
            }
        }

        public FrozenDictionary<string, ProjectPlanOverrideRecord>? FindProjectPlanOverrides(out long epoch)
        {
            epoch = Volatile.Read(ref _projectPlanOverridesEpoch);
            return Volatile.Read(ref _projectPlanOverrides);
        }

        public bool TryGetCachedProjectPlanOverride(string projectId, out ProjectPlanOverrideRecord? grant)
        {
            if (Volatile.Read(ref _projectPlanOverrides) is { } loaded)
            {
                loaded.TryGetValue(projectId, out grant);
                return true;
            }

            grant = null;
            return false;
        }

        public FrozenDictionary<string, ProjectPlanOverrideRecord> RememberProjectPlanOverrides(
            FrozenDictionary<string, ProjectPlanOverrideRecord> overrides,
            long epoch)
        {
            lock (_projectPlansGate)
            {
                if (epoch == Volatile.Read(ref _projectPlanOverridesEpoch))
                {
                    Volatile.Write(ref _projectPlanOverrides, overrides);
                }
            }

            return overrides;
        }

        private void ClearProjectPlanOverridesOnly()
        {
            lock (_projectPlansGate)
            {
                Interlocked.Increment(ref _projectPlanOverridesEpoch);
                Volatile.Write(ref _projectPlanOverrides, null);
            }
        }

        public void InvalidateProjectPlanOverrides()
        {
            ClearProjectPlanOverridesOnly();
            ClearRequestQuotas();
            ClearOwnerStorage();
            ClearStorageQuotas();
        }

        public OwnerLoadTracker.LoadTicket BeginOwnerStorageLoad(string ownerId) =>
            _ownerStorageTracker.BeginLoad(ownerId);

        public void EndOwnerStorageLoad(OwnerLoadTracker.LoadTicket ticket) =>
            _ownerStorageTracker.EndLoad(ticket);

        public bool TryGetOwnerStorage(string ownerId, out CachedOwnerStorage storage) =>
            _ownerStorage.TryGetValue(ownerId, out storage)
            && _timeProvider.GetElapsedTime(storage.MeasuredAt) < RequestQuotaCacheTtl;

        public void SetOwnerStorage(OwnerLoadTracker.LoadTicket ticket, CachedOwnerStorage storage)
        {
            var ownerId = ticket.OwnerId;
            if (_ownerByProjectId.Count + storage.ProjectIds.Length > MaxProjectOwnerEntries)
            {
                ClearOwnerStorage();
                ClearStorageQuotas();
                _ownerStorageTracker.EndLoad(ticket);
                return;
            }

            _ownerStorageTracker.TryCommitLoad(ticket, () =>
            {
                for (var i = 0; i < storage.ProjectIds.Length; i++)
                {
                    var projectId = storage.ProjectIds[i];
                    _ownerByProjectId[projectId] = ownerId;
                    if (projectId.Contains('_'))
                    {
                        _underscoreProjectOwners[projectId] = ownerId;
                    }
                }

                if (!_ownerStorage.ContainsKey(ownerId) && _ownerStorageCount >= MaxOwners)
                {
                    _ownerStorage.Clear();
                    _ownerStorageCount = 0;
                    ClearProjectOwners();
                }

                if (_ownerStorage.TryAdd(ownerId, storage))
                {
                    _ownerStorageCount++;
                }
                else
                {
                    _ownerStorage[ownerId] = storage;
                }
            });
        }

        private void InvalidateOwnerStorage(string ownerId)
        {
            _ownerStorageTracker.InvalidateOwner(ownerId, () =>
            {
                if (_ownerStorage.TryRemove(ownerId, out _))
                {
                    _ownerStorageCount = Math.Max(0, _ownerStorageCount - 1);
                }
            });
        }

        private void ClearOwnerStorage()
        {
            _ownerStorageTracker.InvalidateAll(() =>
            {
                _ownerStorage.Clear();
                _ownerStorageCount = 0;
                ClearProjectOwners();
            });
        }

        private void ClearProjectOwners()
        {
            _ownerByProjectId.Clear();
            _underscoreProjectOwners.Clear();
        }

        public OwnerLoadTracker.LoadTicket BeginStorageLimitLoad(string ownerId) =>
            _storageLimitTracker.BeginLoad(ownerId);

        public void EndStorageLimitLoad(OwnerLoadTracker.LoadTicket ticket) =>
            _storageLimitTracker.EndLoad(ticket);

        public bool TryGetStorageLimit(string ownerId, out long limit) =>
            _storageLimits.TryGetValue(ownerId, out limit);

        public long RememberStorageLimit(OwnerLoadTracker.LoadTicket ticket, long limit)
        {
            var ownerId = ticket.OwnerId;
            _storageLimitTracker.TryCommitLoad(ticket, () =>
            {
                if (!_storageLimits.ContainsKey(ownerId) && _storageLimitCount >= MaxOwners)
                {
                    _storageLimits.Clear();
                    _storageLimitCount = 0;
                }

                if (_storageLimits.TryAdd(ownerId, limit))
                {
                    _storageLimitCount++;
                }
                else
                {
                    _storageLimits[ownerId] = limit;
                }
            });
            return limit;
        }

        public void InvalidateStorageLimit(string ownerId)
        {
            _storageLimitTracker.InvalidateOwner(ownerId, () =>
            {
                if (_storageLimits.TryRemove(ownerId, out _))
                {
                    _storageLimitCount = Math.Max(0, _storageLimitCount - 1);
                }
            });
        }

        private void ClearStorageLimits()
        {
            _storageLimitTracker.InvalidateAll(() =>
            {
                _storageLimits.Clear();
                _storageLimitCount = 0;
            });
        }

        private bool TryResolveOwnerByDbKey(string databaseKey, out string ownerId)
        {
            if (databaseKey.Length > 3 && databaseKey[0] == 'p' && databaseKey[1] == '_')
            {
                var rest = databaseKey.AsSpan(2);
                var sep = rest.IndexOf('_');
                if (sep > 0 && _ownerByProjectId.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(rest[..sep], out ownerId!))
                {
                    return true;
                }

                if (!_underscoreProjectOwners.IsEmpty)
                {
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

        private bool TryExtractProjectIdFromDbKey(string databaseKey, out string projectId)
        {
            if (databaseKey.Length > 3 && databaseKey[0] == 'p' && databaseKey[1] == '_')
            {
                var rest = databaseKey.AsSpan(2);
                if (!_projectStorageQuota.IsEmpty)
                {
                    var sep = rest.IndexOf('_');
                    if (sep > 0)
                    {
                        var prefix = rest[..sep];
                        if (_projectStorageQuota.GetAlternateLookup<ReadOnlySpan<char>>().ContainsKey(prefix))
                        {
                            projectId = prefix.ToString();
                            return true;
                        }
                    }

                    foreach (var key in _projectStorageQuota.Keys)
                    {
                        if (rest.Length > key.Length + 1
                            && rest.StartsWith(key, StringComparison.Ordinal)
                            && rest[key.Length] == '_')
                        {
                            projectId = key;
                            return true;
                        }
                    }
                }
            }

            projectId = string.Empty;
            return false;
        }

        public void Dispose()
        {
            _borrow.Dispose();
            _localCommitSub.Dispose();
            _remoteApplySub.Dispose();
            _restoredSub.Dispose();
            _deletedSub.Dispose();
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
        var ticket = _cache.BeginOwnerStorageLoad(ownerId);
        try
        {
            var projects = await ListUnoverriddenCustomerProjectIdsAsync(ownerId, cancellationToken);
            return projects switch
            {
                string[] { Length: 0 } => CacheEmptyOwnerStorage(ticket),
                string[] projectIds => await ComputeProjectsNonFileBytesAsync(ticket, projectIds, cancellationToken),
                BillingStorageError s => s,
            };
        }
        finally
        {
            _cache.EndOwnerStorageLoad(ticket);
        }
    }

    private CachedOwnerStorage CacheEmptyOwnerStorage(OwnerLoadTracker.LoadTicket ticket)
    {
        var empty = new CachedOwnerStorage([], 0, 0, timeProvider.GetTimestamp());
        _cache.SetOwnerStorage(ticket, empty);
        return empty;
    }

    private async ValueTask<OwnerStorageOutcome> ComputeProjectsNonFileBytesAsync(
        OwnerLoadTracker.LoadTicket ticket,
        string[] projectIds,
        CancellationToken cancellationToken)
    {
        var measured = await storageMeter.MeasureDatabasesAsync(projectIds, null, cancellationToken);
        return measured switch
        {
            IReadOnlyDictionary<string, DatabaseStorage> projects => CacheOwnerStorage(ticket, projectIds, projects),
            BillingStorageError failure => failure,
        };
    }

    private CachedOwnerStorage CacheOwnerStorage(
        OwnerLoadTracker.LoadTicket ticket,
        string[] projectIds,
        IReadOnlyDictionary<string, DatabaseStorage> projects)
    {
        var databaseBytes = 0L;
        var backupBytes = 0L;
        foreach (var storage in projects.Values)
        {
            databaseBytes += storage.DatabaseBytes;
            backupBytes += storage.BackupBytes;
        }

        var computed = new CachedOwnerStorage(projectIds, databaseBytes, backupBytes, timeProvider.GetTimestamp());
        _cache.SetOwnerStorage(ticket, computed);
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
                SumFileBytes(stats),
                storage.DatabaseBytes,
                storage.BackupBytes),
            FileCatalogStorageError error => new BillingStorageError(error.Message),
        };
    }

    private static long SumFileBytes(IReadOnlyList<ProjectFileStats> stats)
    {
        var total = 0L;
        for (var i = 0; i < stats.Count; i++)
        {
            total += stats[i].TotalBytes;
        }

        return total;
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
        if (projectIds.Length == 0)
        {
            return totals;
        }

        foreach (var chunk in projectIds.Chunk(QueryLimits.MaxInValues))
        {
            var request = new AggregateRequest(
                Where: filterFor(new FilterNode(FilterOperator.In, "project_id", StringArray(chunk))),
                GroupBy: [groupBy],
                Metrics: [metric]);
            var res = await engine.AggregateAsync(Db, collection, request, cancellationToken);
            if (res is CollectionNotFound && string.Equals(collection, LegacyUsageCol, StringComparison.Ordinal))
            {
                _cache.MarkLegacyUsageAbsent();
                return totals;
            }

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

    private static long? OptionalLong(IReadOnlyDictionary<string, JsonElement> data, string field) =>
        data.TryGetValue(field, out var element) && element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out var value)
            ? value
            : null;
}
