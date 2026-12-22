using System.Security.Cryptography;
using System.Text;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Tiering;

public readonly record struct TierColdLocal(string DatabaseKey, long RestoreEpoch, long LastSeq, long MaxHlc);

public readonly record struct TierNotColdLocal(string DatabaseKey);

public readonly union TierColdLookupOutcome(TierColdLocal, TierNotColdLocal, TierStorageFailure);

public sealed class TieredStorageStore : IDisposable
{
    public const string Collection = "db_storage_residency";

    public const string LegacyCollection = "db_storage_state";

    public const int CacheCapacity = BoundedLruCache<CachedTierState>.DefaultCapacity;

    private const int PageSize = 1000;

    private readonly DocumentEngine _engine;
    private readonly BoundedLruCache<CachedTierState> _cache = new(CacheCapacity);
    private readonly IDisposable _localCommitSub;
    private readonly IDisposable _remoteApplySub;
    private readonly IDisposable _restoredSub;
    private long _cacheEpoch;

    public TieredStorageStore(DocumentEngine engine)
    {
        _engine = engine;
        _localCommitSub = engine.AddLocalCommitListener(OnCommit);
        _remoteApplySub = engine.AddRemoteApplyListener(OnCommit);
        _restoredSub = engine.AddDatabaseRestoredListener(OnDatabaseRestored);
    }

    public string NodeId => _engine.NodeId;

    public int CachedCount => _cache.Count;

    public static string StateKey(string nodeId, string databaseKey) => $"{nodeId}:{databaseKey}";

    public static string DocumentId(string nodeId, string databaseKey) =>
        $"r_{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(StateKey(nodeId, databaseKey))))[..40]}";

    public string LocalDocumentId(string databaseKey) => DocumentId(_engine.NodeId, databaseKey);

    public void Dispose()
    {
        _localCommitSub.Dispose();
        _remoteApplySub.Dispose();
        _restoredSub.Dispose();
    }

    public async ValueTask<TierColdLookupOutcome> GetLocalColdAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var state = await GetAsync(databaseKey, cancellationToken);
        return state switch
        {
            DatabaseStorageState found when found.Tier == StorageTier.Cold => new TierColdLocal(databaseKey, found.RestoreEpoch, found.LastSeq, found.MaxHlc),
            DatabaseStorageState => new TierNotColdLocal(databaseKey),
            TierStateMissing => new TierNotColdLocal(databaseKey),
            TierStorageFailure failure => failure,
        };
    }

    public void Invalidate(string documentId)
    {
        Interlocked.Increment(ref _cacheEpoch);
        _cache.Remove(documentId);
        _cache.Remove($"legacy:{documentId}");
    }

    public async ValueTask<TierStateWriteOutcome> InitializeAsync(CancellationToken cancellationToken)
    {
        var created = await _engine.CreateCollectionAsync(SystemStore.SystemDb, Definition(), cancellationToken);
        var failure = created switch
        {
            CollectionDefinition => (TierStorageFailure?)null,
            CollectionAlreadyExists => null,
            EngineValidationFailure v => new TierStorageFailure($"Invalid {Collection} schema: {v.Message}"),
            StorageFailure s => new TierStorageFailure(s.Detail),
        };
        if (failure is { } initFailure)
        {
            return initFailure;
        }

        ClearCache();
        return new TierStateSaved(Collection);
    }

    public async ValueTask<TierStateLookupOutcome> GetAsync(string databaseKey, CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDocumentId(databaseKey))
        {
            return new TierStateMissing(databaseKey);
        }

        var documentId = LocalDocumentId(databaseKey);
        if (_cache.TryGet(documentId, out var cached))
        {
            return cached.State is { } hit ? hit : await GetLegacyAsync(databaseKey, cancellationToken);
        }

        var epoch = Volatile.Read(ref _cacheEpoch);
        var found = await _engine.GetDocumentAsync(SystemStore.SystemDb, Collection, documentId, cancellationToken: cancellationToken);
        return found switch
        {
            StoredDocument document => RememberIfCurrent(documentId, ToState(document), epoch),
            DocumentNotFound => await MissingAsync(documentId, databaseKey, epoch, cancellationToken),
            CollectionNotFound => await MissingAsync(documentId, databaseKey, epoch, cancellationToken),
            EngineValidationFailure => new TierStateMissing(databaseKey),
            StorageFailure s => new TierStorageFailure(s.Detail),
        };
    }

    public async ValueTask<TierStateWriteOutcome> SaveAsync(DatabaseStorageState state, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (!Identifiers.IsValidDocumentId(state.DatabaseKey))
        {
            return new TierStorageFailure($"Database key '{state.DatabaseKey}' cannot be stored as a storage-state id.");
        }

        var documentId = LocalDocumentId(state.DatabaseKey);
        var values = new Dictionary<string, object?>
        {
            ["state_key"] = StateKey(_engine.NodeId, state.DatabaseKey),
            ["node_id"] = _engine.NodeId,
            ["database_key"] = state.DatabaseKey,
            ["project_id"] = state.ProjectId,
            ["database_name"] = state.DatabaseName,
            ["tier"] = state.Tier,
            ["last_seq"] = state.LastSeq,
            ["max_hlc"] = state.MaxHlc,
            ["raw_bytes"] = state.RawBytes,
            ["compressed_bytes"] = state.CompressedBytes,
            ["restore_epoch"] = state.RestoreEpoch,
        };
        AddIfPresent(values, "raw_sha256", state.RawSha256);
        AddIfPresent(values, "s3_key", state.S3Key);
        AddIfPresent(values, "manifest_key", state.ManifestKey);
        AddIfPresent(values, "last_evicted_node", state.LastEvictedNode);
        if (state.LastEvictedAt is { } evictedAt)
        {
            values["last_evicted_at"] = SystemDocuments.Timestamp(evictedAt);
        }

        var written = await _engine.UpsertDocumentAsync(
            SystemStore.SystemDb,
            Collection,
            documentId,
            SystemDocuments.BuildJson(values),
            cancellationToken);
        return written switch
        {
            StoredDocument document => Saved(documentId, ToState(document)),
            CollectionNotFound nf => new TierStorageFailure($"Collection '{nf.Name}' is missing; call InitializeAsync first."),
            DocumentNotFound dnf => new TierStorageFailure($"Storage state '{dnf.Id}' vanished during write."),
            EngineValidationFailure v => new TierStorageFailure(v.Message),
            UniqueConstraintFailure u => new TierStorageFailure(u.Detail),
            ForeignKeyFailure fk => new TierStorageFailure($"Project '{state.ProjectId}' does not exist: {fk.Detail}"),
            StorageFailure s => new TierStorageFailure(s.Detail),
        };
    }

    public async ValueTask<TierStateWriteOutcome> MarkHotAsync(string databaseKey, CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDocumentId(databaseKey))
        {
            return new TierStateSaved(databaseKey);
        }

        var documentId = LocalDocumentId(databaseKey);
        if (_cache.TryGet(documentId, out var cached))
        {
            if (cached.State is { Tier: StorageTier.Hot, Legacy: false })
            {
                return new TierStateSaved(databaseKey);
            }

            if (cached.State is null && _cache.TryGet($"legacy:{databaseKey}", out var cachedLegacy) && cachedLegacy.State is null)
            {
                return new TierStateSaved(databaseKey);
            }
        }

        var current = await GetAsync(databaseKey, cancellationToken);
        return current switch
        {
            DatabaseStorageState state when state.Tier == StorageTier.Hot && !state.Legacy => new TierStateSaved(databaseKey),
            DatabaseStorageState state => await SaveAsync(state with { Tier = StorageTier.Hot, Legacy = false }, cancellationToken),
            TierStateMissing => new TierStateSaved(databaseKey),
            TierStorageFailure failure => failure,
        };
    }

    public async ValueTask<TierStateWriteOutcome> DeleteAsync(string databaseKey, CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDocumentId(databaseKey))
        {
            return new TierStateSaved(databaseKey);
        }

        var documentId = LocalDocumentId(databaseKey);
        Invalidate(documentId);
        var deleted = await _engine.DeleteDocumentAsync(SystemStore.SystemDb, Collection, documentId, cancellationToken);
        Invalidate(documentId);
        InvalidateLegacy(databaseKey);
        var legacy = await _engine.DeleteDocumentAsync(SystemStore.SystemDb, LegacyCollection, databaseKey, cancellationToken);
        var legacyFailure = legacy switch
        {
            DocumentDeleted => (TierStorageFailure?)null,
            DocumentNotFound => null,
            CollectionNotFound => null,
            ForeignKeyFailure fk => new TierStorageFailure(fk.Detail),
            StorageFailure s => new TierStorageFailure(s.Detail),
        };
        if (legacyFailure is { } failedLegacy)
        {
            return failedLegacy;
        }

        return deleted switch
        {
            DocumentDeleted => new TierStateSaved(databaseKey),
            DocumentNotFound => new TierStateSaved(databaseKey),
            CollectionNotFound => new TierStateSaved(databaseKey),
            ForeignKeyFailure fk => new TierStorageFailure(fk.Detail),
            StorageFailure s => new TierStorageFailure(s.Detail),
        };
    }

    public void ForgetAll() => ClearCache();

    public int ForgetPrefix(string databaseKeyPrefix)
    {
        ClearCache();
        return 0;
    }

    public ValueTask<TierStateListOutcome> ListPageByProjectAsync(string projectId, int limit, CancellationToken cancellationToken) =>
        QueryAsync(
            new FilterNode(
                FilterOperator.And,
                null,
                null,
                [
                    new FilterNode(FilterOperator.Eq, "project_id", SystemDocuments.ToElement(projectId)),
                    new FilterNode(FilterOperator.Eq, "node_id", SystemDocuments.ToElement(_engine.NodeId)),
                ]),
            limit,
            cancellationToken);

    public ValueTask<TierStateListOutcome> ListLocalColdPageAsync(string? afterDatabaseKey, int limit, CancellationToken cancellationToken)
    {
        List<FilterNode> clauses =
        [
            new FilterNode(FilterOperator.Eq, "node_id", SystemDocuments.ToElement(_engine.NodeId)),
            new FilterNode(FilterOperator.Eq, "tier", SystemDocuments.ToElement(StorageTier.Cold)),
        ];
        if (afterDatabaseKey is not null)
        {
            clauses.Add(new FilterNode(FilterOperator.Gt, "state_key", SystemDocuments.ToElement(StateKey(_engine.NodeId, afterDatabaseKey))));
        }

        return QueryAsync(new FilterNode(FilterOperator.And, null, null, clauses), limit, cancellationToken, [new SortSpec("state_key")]);
    }

    public ValueTask<TierStateListOutcome> ListPageByNodeAsync(string nodeId, int limit, CancellationToken cancellationToken) =>
        QueryAsync(new FilterNode(FilterOperator.Eq, "node_id", SystemDocuments.ToElement(nodeId)), limit, cancellationToken);

    public ValueTask<TierStateListOutcome> ListAllNodesPageByProjectAsync(string projectId, int limit, CancellationToken cancellationToken) =>
        QueryAsync(new FilterNode(FilterOperator.Eq, "project_id", SystemDocuments.ToElement(projectId)), limit, cancellationToken);

    public async ValueTask<TierStateWriteOutcome> DeleteRowAsync(DatabaseStorageState state, CancellationToken cancellationToken)
    {
        var documentId = DocumentId(state.NodeId, state.DatabaseKey);
        Invalidate(documentId);
        var deleted = await _engine.DeleteDocumentAsync(SystemStore.SystemDb, Collection, documentId, cancellationToken);
        return deleted switch
        {
            DocumentDeleted => new TierStateSaved(state.DatabaseKey),
            DocumentNotFound => new TierStateSaved(state.DatabaseKey),
            CollectionNotFound => new TierStateSaved(state.DatabaseKey),
            ForeignKeyFailure fk => new TierStorageFailure(fk.Detail),
            StorageFailure s => new TierStorageFailure(s.Detail),
        };
    }

    private async ValueTask<TierStateListOutcome> QueryAsync(FilterNode filter, int limit, CancellationToken cancellationToken, IReadOnlyList<SortSpec>? sort = null)
    {
        var page = await _engine.QueryAsync(
            SystemStore.SystemDb,
            Collection,
            new QueryRequest(Where: filter, Sort: sort, Limit: Math.Clamp(limit, 1, PageSize), IncludeTotal: false),
            cancellationToken);
        return page switch
        {
            QueryResponse response => ToStates(response),
            CollectionNotFound => Array.Empty<DatabaseStorageState>(),
            EngineValidationFailure v => new TierStorageFailure(v.Message),
            StorageFailure s => new TierStorageFailure(s.Detail),
        };
    }

    private async ValueTask<TierStateLookupOutcome> MissingAsync(string documentId, string databaseKey, long epoch, CancellationToken cancellationToken)
    {
        SetIfCurrent(documentId, new CachedTierState(null), epoch);
        return await GetLegacyAsync(databaseKey, cancellationToken);
    }

    private async ValueTask<TierStateLookupOutcome> GetLegacyAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var cacheKey = $"legacy:{databaseKey}";
        if (_cache.TryGet(cacheKey, out var cached))
        {
            return cached.State is { } hit ? hit : new TierStateMissing(databaseKey);
        }

        var epoch = Volatile.Read(ref _cacheEpoch);
        var found = await _engine.GetDocumentAsync(SystemStore.SystemDb, LegacyCollection, databaseKey, cancellationToken: cancellationToken);
        var state = found switch
        {
            StoredDocument document => ToState(document) with { Legacy = true },
            DocumentNotFound => null,
            CollectionNotFound => null,
            EngineValidationFailure => null,
            StorageFailure => null,
        };
        var failure = found switch
        {
            StorageFailure s => new TierStorageFailure(s.Detail),
            StoredDocument => (TierStorageFailure?)null,
            DocumentNotFound => null,
            CollectionNotFound => null,
            EngineValidationFailure => null,
        };
        if (failure is { } failed)
        {
            return failed;
        }

        var owned = state is not null && string.Equals(state.LastEvictedNode, _engine.NodeId, StringComparison.Ordinal) ? state : null;
        SetIfCurrent(cacheKey, new CachedTierState(owned), epoch);
        return owned is { } legacy ? legacy : new TierStateMissing(databaseKey);
    }

    private static CreateCollectionRequest Definition() => new(
        Collection,
        CollectionMode.Schema,
        [
            new FieldDefinition("state_key", FieldType.Text, Required: true, Unique: true),
            new FieldDefinition("node_id", FieldType.Text, Required: true),
            new FieldDefinition("database_key", FieldType.Text, Required: true),
            new FieldDefinition("project_id", FieldType.Ref, Required: true, RefCollection: "projects", OnDelete: OnDeleteAction.Cascade),
            new FieldDefinition("database_name", FieldType.Text, Required: true),
            new FieldDefinition("tier", FieldType.Text, Required: true, AllowedValues: [StorageTier.Hot, StorageTier.Cold]),
            new FieldDefinition("last_seq", FieldType.Whole),
            new FieldDefinition("max_hlc", FieldType.Whole),
            new FieldDefinition("raw_bytes", FieldType.Whole),
            new FieldDefinition("compressed_bytes", FieldType.Whole),
            new FieldDefinition("raw_sha256", FieldType.Text),
            new FieldDefinition("s3_key", FieldType.Text),
            new FieldDefinition("manifest_key", FieldType.Text),
            new FieldDefinition("last_evicted_at", FieldType.DateTime),
            new FieldDefinition("last_evicted_node", FieldType.Text),
            new FieldDefinition("restore_epoch", FieldType.Whole),
        ]);

    private static void AddIfPresent(Dictionary<string, object?> values, string field, string? value)
    {
        if (!string.IsNullOrEmpty(value))
        {
            values[field] = value;
        }
    }

    private static DatabaseStorageState ToState(StoredDocument document) => new(
        SystemDocuments.ReadString(document, "database_key") ?? document.Id,
        SystemDocuments.ReadRequiredString(document, "project_id"),
        SystemDocuments.ReadRequiredString(document, "database_name"),
        SystemDocuments.ReadString(document, "tier") ?? StorageTier.Hot,
        SystemDocuments.ReadLong(document, "last_seq"),
        SystemDocuments.ReadLong(document, "max_hlc"),
        SystemDocuments.ReadLong(document, "raw_bytes"),
        SystemDocuments.ReadLong(document, "compressed_bytes"),
        SystemDocuments.ReadString(document, "raw_sha256"),
        SystemDocuments.ReadString(document, "s3_key"),
        SystemDocuments.ReadTimestamp(document, "last_evicted_at"),
        SystemDocuments.ReadString(document, "last_evicted_node"),
        SystemDocuments.ReadLong(document, "restore_epoch"))
    {
        NodeId = SystemDocuments.ReadString(document, "node_id") ?? SystemDocuments.ReadString(document, "last_evicted_node") ?? string.Empty,
        ManifestKey = SystemDocuments.ReadString(document, "manifest_key"),
    };

    private DatabaseStorageState RememberIfCurrent(string documentId, DatabaseStorageState state, long epoch)
    {
        SetIfCurrent(documentId, new CachedTierState(state), epoch);
        return state;
    }

    private TierStateSaved Saved(string documentId, DatabaseStorageState state)
    {
        _cache.Set(documentId, new CachedTierState(state));
        return new TierStateSaved(state.DatabaseKey);
    }

    private void SetIfCurrent(string key, CachedTierState value, long epoch)
    {
        if (Volatile.Read(ref _cacheEpoch) != epoch)
        {
            return;
        }

        _cache.Set(key, value);
        Thread.MemoryBarrier();
        if (Volatile.Read(ref _cacheEpoch) != epoch)
        {
            _cache.Remove(key);
        }
    }

    private void InvalidateLegacy(string databaseKey)
    {
        Interlocked.Increment(ref _cacheEpoch);
        _cache.Remove($"legacy:{databaseKey}");
    }

    private void ClearCache()
    {
        Interlocked.Increment(ref _cacheEpoch);
        _cache.Clear();
    }

    private void OnCommit(CommittedOpBatch batch)
    {
        if (!string.Equals(batch.DatabaseKey, SystemStore.SystemDb, StringComparison.Ordinal))
        {
            return;
        }

        if (batch.SeqsChangingOtherRows.Count > 0)
        {
            ClearCache();
            return;
        }

        for (var i = 0; i < batch.Entries.Count; i++)
        {
            var entry = batch.Entries[i];
            if (string.Equals(entry.Collection, Collection, StringComparison.Ordinal))
            {
                if (entry.DocId is { } id)
                {
                    Invalidate(id);
                }
                else
                {
                    ClearCache();
                    return;
                }
            }
            else if (string.Equals(entry.Collection, LegacyCollection, StringComparison.Ordinal))
            {
                if (entry.DocId is { } id)
                {
                    InvalidateLegacy(id);
                }
                else
                {
                    ClearCache();
                    return;
                }
            }
            else if (string.Equals(entry.Collection, SystemStore.ProjectsCol, StringComparison.Ordinal)
                && entry.Kind is OpLogKinds.DocumentDelete or OpLogKinds.CollectionDrop or CommittedOpBatch.CollectionInvalidated)
            {
                ClearCache();
                return;
            }
        }
    }

    private void OnDatabaseRestored(DatabaseRestoredEvent restored)
    {
        if (string.Equals(restored.DatabaseKey, SystemStore.SystemDb, StringComparison.Ordinal))
        {
            ClearCache();
        }
    }

    private static List<DatabaseStorageState> ToStates(QueryResponse response)
    {
        var states = new List<DatabaseStorageState>(response.Items.Count);
        foreach (var document in response.Items)
        {
            states.Add(ToState(document));
        }

        return states;
    }
}

public readonly record struct CachedTierState(DatabaseStorageState? State);
