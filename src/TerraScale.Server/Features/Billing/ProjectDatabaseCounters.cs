using System.Buffers;
using System.Collections.Concurrent;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;
using TerraScale.Server.Features.Tenancy;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public readonly record struct ProjectDatabaseCounts(
    long Total,
    long Standard,
    long Tenant,
    long People,
    long Personal,
    long Tenants);

public readonly union ProjectDatabaseCountOutcome(long, BillingStorageError);

public readonly union ProjectDatabaseCountsOutcome(ProjectDatabaseCounts, BillingStorageError);

public sealed partial class ProjectDatabaseCounters : IDisposable
{
    private const string Db = SystemStore.SystemDb;
    private const string DatabasesCol = "databases";
    private const string TenantsCol = SystemStore.TenantsCol;
    private const string ProjectsCol = "projects";
    private const string UsersCol = "users";
    private const string PersonType = TenancyRules.PersonType;
    private const int MaxCachedProjects = 32_768;
    private const int WatermarkProbeLimit = 64;
    private const int MaxSnapshotAttempts = 2;

    private static readonly SortSpec[] SortById = [new("id")];
    private static readonly SortSpec[] SortByTypeId = [new("type"), new("id")];
    private static readonly FilterNode TenantIdIsNullFilter = new(FilterOperator.IsNull, "tenant_id");
    private static readonly FilterNode PersonTypeEqFilter = Eq("type", PersonType);
    private static readonly FilterNode PersonTypeLtFilter = Lt("type", PersonType);
    private static readonly FilterNode PersonTypeGtFilter = Gt("type", PersonType);

    private readonly record struct BreakdownState(
        long Standard,
        long Tenant,
        long People,
        long NonPeople,
        long? Personal);

    private sealed record CachedEntry(
        long SnapshotSeq,
        long Total,
        BreakdownState? Breakdown);

    private struct LoadingState
    {
        public int Active;
        public long LastMutatedSeq;
        public long LastInvalidatedTick;
    }

    private struct ProjectDelta
    {
        public long MinSeq;
        public long MaxSeq;
        public long Total;
        public long Standard;
        public long Tenant;
        public long People;
        public long NonPeople;
        public long KnownPersonal;
        public long ExistingTenantDb;
    }

    private readonly record struct SnapshotClean(long SnapshotSeq);

    private readonly record struct SnapshotMutated;

    private readonly union SnapshotWatermarkOutcome(SnapshotClean, SnapshotMutated, BillingStorageError);

    private readonly DocumentEngine _engine;
    private readonly Lock _gate = new();
    private readonly KeyedGatePool _loadGates = new();
    private readonly ConcurrentDictionary<string, CachedEntry> _cached = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LoadingState> _loading = new(StringComparer.Ordinal);
    private readonly IDisposable _localCommitSub;
    private readonly IDisposable _remoteApplySub;
    private readonly IDisposable _restoredSub;
    private readonly IDisposable _deletedSub;
    private long _globalEpoch;
    private long _invalidationTick;

    public ProjectDatabaseCounters(DocumentEngine engine)
    {
        ArgumentNullException.ThrowIfNull(engine);
        _engine = engine;
        _localCommitSub = engine.AddLocalCommitListener(batch => OnCommit(batch, remote: false));
        _remoteApplySub = engine.AddRemoteApplyListener(batch => OnCommit(batch, remote: true));
        _restoredSub = engine.AddDatabaseRestoredListener(OnDatabaseRestored);
        _deletedSub = engine.AddDatabaseDeletedListener(OnDatabaseDeleted);
    }

    public void Dispose()
    {
        _localCommitSub.Dispose();
        _remoteApplySub.Dispose();
        _restoredSub.Dispose();
        _deletedSub.Dispose();
        _loadGates.Dispose();
    }

    public bool TryGetTotal(string projectId, out long total)
    {
        if (_cached.TryGetValue(projectId, out var entry))
        {
            total = entry.Total;
            return true;
        }

        total = 0;
        return false;
    }

    public ValueTask<ProjectDatabaseCountOutcome> GetTotalDatabasesAsync(string projectId, CancellationToken cancellationToken)
    {
        if (TryGetTotal(projectId, out var total))
        {
            return ValueTask.FromResult<ProjectDatabaseCountOutcome>(total);
        }

        return LoadTotalAsync(projectId, cancellationToken);
    }

    public ValueTask<ProjectDatabaseCountsOutcome> GetCountsAsync(string projectId, CancellationToken cancellationToken)
    {
        if (TryGetCounts(projectId, out var counts))
        {
            return ValueTask.FromResult<ProjectDatabaseCountsOutcome>(counts);
        }

        return LoadCountsAsync(projectId, cancellationToken);
    }

    private bool TryGetCounts(string projectId, out ProjectDatabaseCounts counts)
    {
        if (_cached.TryGetValue(projectId, out var entry)
            && entry.Breakdown is { Personal: { } personal } breakdown)
        {
            counts = new ProjectDatabaseCounts(entry.Total, breakdown.Standard, breakdown.Tenant, breakdown.People, personal, breakdown.People + breakdown.NonPeople);
            return true;
        }

        counts = default;
        return false;
    }

    private async ValueTask<ProjectDatabaseCountOutcome> LoadTotalAsync(string projectId, CancellationToken cancellationToken)
    {
        using var lease = await _loadGates.AcquireAsync(projectId, cancellationToken);
        if (TryGetTotal(projectId, out var cached))
        {
            return cached;
        }

        for (var attempt = 0; attempt < MaxSnapshotAttempts; attempt++)
        {
            var (startEpoch, startTick) = BeginLoad(projectId);
            var released = false;
            try
            {
                var before = await ReadLastSeqAsync(cancellationToken);
                if (before is BillingStorageError beforeError)
                {
                    return beforeError;
                }

                var seqBefore = before switch { long s => s, BillingStorageError => 0L };
                var counted = await CountAsync(DatabasesCol, Eq("project_id", projectId), missingIsZero: false, cancellationToken);
                if (counted is BillingStorageError countError)
                {
                    return countError;
                }

                var total = counted switch { long c => c, BillingStorageError => 0L };
                var watermark = await VerifyWatermarkAsync(projectId, seqBefore, cancellationToken);
                switch (watermark)
                {
                    case SnapshotClean clean:
                        CompleteLoad(projectId, startEpoch, startTick, clean.SnapshotSeq, new CachedEntry(clean.SnapshotSeq, total, null));
                        released = true;
                        return total;
                    case SnapshotMutated:
                        AbortLoad(projectId);
                        released = true;
                        if (attempt == MaxSnapshotAttempts - 1)
                        {
                            return total;
                        }

                        break;
                    case BillingStorageError error:
                        return error;
                }
            }
            finally
            {
                if (!released)
                {
                    AbortLoad(projectId);
                }
            }
        }

        return new BillingStorageError("Project database count could not be read.");
    }

    private async ValueTask<ProjectDatabaseCountsOutcome> LoadCountsAsync(string projectId, CancellationToken cancellationToken)
    {
        using var lease = await _loadGates.AcquireAsync(projectId, cancellationToken);
        if (TryGetCounts(projectId, out var cached))
        {
            return cached;
        }

        for (var attempt = 0; attempt < MaxSnapshotAttempts; attempt++)
        {
            var (startEpoch, startTick) = BeginLoad(projectId);
            var released = false;
            try
            {
                var before = await ReadLastSeqAsync(cancellationToken);
                if (before is BillingStorageError beforeError)
                {
                    return beforeError;
                }

                var seqBefore = before switch { long s => s, BillingStorageError => 0L };
                var computed = await ComputeCountsFromEngineAsync(projectId, cancellationToken);
                if (computed is BillingStorageError computeError)
                {
                    return computeError;
                }

                var (counts, nonPeople) = computed switch
                {
                    ComputedSnapshot snap => (snap.Counts, snap.NonPeople),
                    BillingStorageError => (default(ProjectDatabaseCounts), 0L),
                };
                var watermark = await VerifyWatermarkAsync(projectId, seqBefore, cancellationToken);
                switch (watermark)
                {
                    case SnapshotClean clean:
                        var breakdown = new BreakdownState(counts.Standard, counts.Tenant, counts.People, nonPeople, counts.Personal);
                        CompleteLoad(projectId, startEpoch, startTick, clean.SnapshotSeq, new CachedEntry(clean.SnapshotSeq, counts.Total, breakdown));
                        released = true;
                        return counts;
                    case SnapshotMutated:
                        AbortLoad(projectId);
                        released = true;
                        if (attempt == MaxSnapshotAttempts - 1)
                        {
                            return counts;
                        }

                        break;
                    case BillingStorageError error:
                        return error;
                }
            }
            finally
            {
                if (!released)
                {
                    AbortLoad(projectId);
                }
            }
        }

        return new BillingStorageError("Project database counts could not be read.");
    }

    private readonly record struct ComputedSnapshot(ProjectDatabaseCounts Counts, long NonPeople);

    private readonly union ComputedSnapshotOutcome(ComputedSnapshot, BillingStorageError);

    private async ValueTask<ComputedSnapshotOutcome> ComputeCountsFromEngineAsync(string projectId, CancellationToken cancellationToken)
    {
        var projectFilter = Eq("project_id", projectId);
        var totalOutcome = await CountAsync(DatabasesCol, projectFilter, missingIsZero: false, cancellationToken);
        if (totalOutcome is BillingStorageError totalError)
        {
            return totalError;
        }

        var total = totalOutcome switch { long v => v, BillingStorageError => 0L };

        var standardFilter = new FilterNode(FilterOperator.And, Children: [projectFilter, TenantIdIsNullFilter]);
        var standardOutcome = await CountAsync(DatabasesCol, standardFilter, missingIsZero: false, cancellationToken);
        if (standardOutcome is BillingStorageError standardError)
        {
            return standardError;
        }

        var standard = standardOutcome switch { long v => v, BillingStorageError => 0L };
        var tenant = Math.Max(0L, total - standard);

        var peopleFilter = new FilterNode(FilterOperator.And, Children: [projectFilter, PersonTypeEqFilter]);
        var peopleOutcome = await CountAsync(TenantsCol, peopleFilter, missingIsZero: true, cancellationToken);
        if (peopleOutcome is BillingStorageError peopleError)
        {
            return peopleError;
        }

        var people = peopleOutcome switch { long v => v, BillingStorageError => 0L };

        var totalTenantsOutcome = await CountAsync(TenantsCol, projectFilter, missingIsZero: true, cancellationToken);
        if (totalTenantsOutcome is BillingStorageError totalTenantsError)
        {
            return totalTenantsError;
        }

        var totalTenants = totalTenantsOutcome switch { long v => v, BillingStorageError => 0L };
        var nonPeople = Math.Max(0L, totalTenants - people);

        long personal;
        if (tenant == 0 || people == 0)
        {
            personal = 0L;
        }
        else if (nonPeople == 0)
        {
            personal = tenant;
        }
        else if (people <= nonPeople)
        {
            var personalOutcome = await CountDatabasesForTenantsAsync(projectId, peopleFilter, SortById, cancellationToken);
            if (personalOutcome is BillingStorageError personalError)
            {
                return personalError;
            }

            personal = personalOutcome switch { long v => v, BillingStorageError => 0L };
        }
        else
        {
            var ltFilter = new FilterNode(FilterOperator.And, Children: [projectFilter, PersonTypeLtFilter]);
            var ltOutcome = await CountDatabasesForTenantsAsync(projectId, ltFilter, SortByTypeId, cancellationToken);
            if (ltOutcome is BillingStorageError ltError)
            {
                return ltError;
            }

            var gtFilter = new FilterNode(FilterOperator.And, Children: [projectFilter, PersonTypeGtFilter]);
            var gtOutcome = await CountDatabasesForTenantsAsync(projectId, gtFilter, SortByTypeId, cancellationToken);
            if (gtOutcome is BillingStorageError gtError)
            {
                return gtError;
            }

            var nonPersonal = (ltOutcome switch { long v => v, BillingStorageError => 0L })
                + (gtOutcome switch { long v => v, BillingStorageError => 0L });
            personal = Math.Max(0L, tenant - nonPersonal);
        }

        personal = Math.Clamp(personal, 0L, tenant);
        return new ComputedSnapshot(new ProjectDatabaseCounts(total, standard, tenant, people, personal, people + nonPeople), nonPeople);
    }

    private async ValueTask<ProjectDatabaseCountOutcome> CountDatabasesForTenantsAsync(
        string projectId,
        FilterNode tenantFilter,
        IReadOnlyList<SortSpec> sort,
        CancellationToken cancellationToken)
    {
        var total = 0L;
        string? cursor = null;
        var baseRequest = new QueryRequest(
            Where: tenantFilter,
            Sort: sort,
            Select: ["id"],
            Limit: QueryLimits.MaxInValues,
            IncludeTotal: false);
        do
        {
            var page = await _engine.QueryAsync(Db, TenantsCol, baseRequest with { Cursor = cursor }, cancellationToken);
            IReadOnlyList<StoredDocument>? items = null;
            cursor = null;
            BillingStorageError? pageError = page switch
            {
                QueryResponse response => CapturePage(response, out items, out cursor),
                CollectionNotFound => null,
                EngineValidationFailure v => new BillingStorageError(v.Message),
                StorageFailure s => new BillingStorageError(s.Detail),
            };
            if (pageError is { } failed)
            {
                return failed;
            }

            if (items is not { Count: > 0 })
            {
                break;
            }

            var tenantIds = new string[items.Count];
            for (var i = 0; i < items.Count; i++)
            {
                tenantIds[i] = items[i].Id;
            }

            var dbFilter = new FilterNode(
                FilterOperator.And,
                Children: [Eq("project_id", projectId), InStrings("tenant_id", tenantIds)]);
            var counted = await CountAsync(DatabasesCol, dbFilter, missingIsZero: false, cancellationToken);
            if (counted is BillingStorageError countError)
            {
                return countError;
            }

            total += counted switch { long v => v, BillingStorageError => 0L };
        }
        while (cursor is not null);

        return total;
    }

    private static BillingStorageError? CapturePage(QueryResponse response, out IReadOnlyList<StoredDocument>? items, out string? cursor)
    {
        items = response.Items;
        cursor = response.Items.Count < QueryLimits.MaxInValues ? null : response.NextCursor;
        return null;
    }

    private async ValueTask<ProjectDatabaseCountOutcome> ReadLastSeqAsync(CancellationToken cancellationToken)
    {
        var feed = await _engine.ReadChangeFeedSinceAsync(Db, null, long.MaxValue, 1, cancellationToken);
        return feed switch
        {
            ChangeFeedPage page => page.LastSeq,
            StorageFailure failure => new BillingStorageError(failure.Detail),
        };
    }

    private async ValueTask<SnapshotWatermarkOutcome> VerifyWatermarkAsync(string projectId, long seqBefore, CancellationToken cancellationToken)
    {
        var feed = await _engine.ReadChangeFeedSinceAsync(Db, null, seqBefore, WatermarkProbeLimit, cancellationToken);
        return feed switch
        {
            ChangeFeedPage page when page.LastSeq == seqBefore => new SnapshotClean(seqBefore),
            ChangeFeedPage page when page.LastSeq > seqBefore
                && page.Entries.Count > 0
                && page.Entries.Count < WatermarkProbeLimit
                && page.Entries[^1].Seq == page.LastSeq
                && !TouchesProjectSources(page.Entries, projectId) => new SnapshotClean(page.LastSeq),
            ChangeFeedPage => new SnapshotMutated(),
            StorageFailure failure => new BillingStorageError(failure.Detail),
        };
    }

    private static bool TouchesProjectSources(IReadOnlyList<OpLogEntry> entries, string projectId)
    {
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var col = entry.Collection;
            if (string.Equals(col, DatabasesCol, StringComparison.Ordinal)
                || string.Equals(col, TenantsCol, StringComparison.Ordinal))
            {
                if (!OpLogProjectParser.TryReadEntryProjectId(entry, ProjectsCol, out var pid)
                    || string.Equals(pid, projectId, StringComparison.Ordinal))
                {
                    return true;
                }
            }
            else if (string.Equals(col, ProjectsCol, StringComparison.Ordinal))
            {
                if (entry.Kind is OpLogKinds.DocumentDelete or OpLogKinds.CollectionDrop or CommittedOpBatch.CollectionInvalidated
                    && (entry.DocId is null || string.Equals(entry.DocId, projectId, StringComparison.Ordinal)))
                {
                    return true;
                }
            }
            else if (string.Equals(col, UsersCol, StringComparison.Ordinal)
                && entry.Kind is OpLogKinds.DocumentDelete or OpLogKinds.CollectionDrop or CommittedOpBatch.CollectionInvalidated)
            {
                return true;
            }
        }

        return false;
    }

    private (long GlobalEpoch, long InvalidationTick) BeginLoad(string projectId)
    {
        lock (_gate)
        {
            _loading.TryGetValue(projectId, out var state);
            state.Active++;
            _loading[projectId] = state;
            return (_globalEpoch, _invalidationTick);
        }
    }

    private void CompleteLoad(string projectId, long startEpoch, long startTick, long snapshotSeq, CachedEntry entry)
    {
        lock (_gate)
        {
            var canStore = false;
            if (_loading.TryGetValue(projectId, out var state))
            {
                canStore = _globalEpoch == startEpoch
                    && state.LastInvalidatedTick <= startTick
                    && state.LastMutatedSeq <= snapshotSeq;
                state.Active--;
                if (state.Active <= 0)
                {
                    _loading.Remove(projectId);
                }
                else
                {
                    _loading[projectId] = state;
                }
            }

            if (!canStore)
            {
                return;
            }

            if (entry.Breakdown is null
                && _cached.TryGetValue(projectId, out var existing)
                && existing.Breakdown is not null)
            {
                return;
            }

            if (_cached.Count >= MaxCachedProjects && !_cached.ContainsKey(projectId))
            {
                _cached.Clear();
                _globalEpoch++;
            }

            _cached[projectId] = entry;
        }
    }

    private void AbortLoad(string projectId)
    {
        lock (_gate)
        {
            if (!_loading.TryGetValue(projectId, out var state))
            {
                return;
            }

            state.Active--;
            if (state.Active <= 0)
            {
                _loading.Remove(projectId);
            }
            else
            {
                _loading[projectId] = state;
            }
        }
    }

    private async ValueTask<ProjectDatabaseCountOutcome> CountAsync(
        string collection,
        FilterNode filter,
        bool missingIsZero,
        CancellationToken cancellationToken)
    {
        var res = await _engine.CountDocumentsAsync(Db, collection, filter, cancellationToken);
        return res switch
        {
            long count => count,
            CollectionNotFound when missingIsZero => 0L,
            CollectionNotFound nf => new BillingStorageError($"Collection '{nf.Name}' not found."),
            EngineValidationFailure v => new BillingStorageError(v.Message),
            StorageFailure s => new BillingStorageError(s.Detail),
        };
    }

    private static FilterNode Eq(string field, string value) =>
        new(FilterOperator.Eq, field, Element(writer => writer.WriteStringValue(value)));

    private static FilterNode Lt(string field, string value) =>
        new(FilterOperator.Lt, field, Element(writer => writer.WriteStringValue(value)));

    private static FilterNode Gt(string field, string value) =>
        new(FilterOperator.Gt, field, Element(writer => writer.WriteStringValue(value)));

    private static FilterNode InStrings(string field, string[] values) =>
        new(FilterOperator.In, field, Element(writer =>
        {
            writer.WriteStartArray();
            for (var i = 0; i < values.Length; i++)
            {
                writer.WriteStringValue(values[i]);
            }

            writer.WriteEndArray();
        }));

    private static JsonElement Element(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            write(writer);
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }
}
