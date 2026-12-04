using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Tiering;

public readonly record struct TierColdLocal(string DatabaseKey, long RestoreEpoch);

public readonly record struct TierNotColdLocal(string DatabaseKey);

public readonly union TierColdLookupOutcome(TierColdLocal, TierNotColdLocal, TierStorageFailure);

public sealed class TieredStorageStore(DocumentEngine engine)
{
    public const string Collection = "db_storage_state";

    public const int CacheCapacity = BoundedLruCache<CachedTierState>.DefaultCapacity;

    private const int PageSize = 1000;

    private readonly BoundedLruCache<CachedTierState> _cache = new(CacheCapacity);

    public string NodeId => engine.NodeId;

    public int CachedCount => _cache.Count;

    public async ValueTask<TierColdLookupOutcome> GetLocalColdAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var state = await GetAsync(databaseKey, cancellationToken);
        return state switch
        {
            DatabaseStorageState found when IsLocallyColdState(found) => new TierColdLocal(databaseKey, found.RestoreEpoch),
            DatabaseStorageState => new TierNotColdLocal(databaseKey),
            TierStateMissing => new TierNotColdLocal(databaseKey),
            TierStorageFailure failure => failure,
        };
    }

    public void Invalidate(string databaseKey) => _cache.Remove(databaseKey);

    public async ValueTask<TierStateWriteOutcome> InitializeAsync(CancellationToken cancellationToken)
    {
        var created = await engine.CreateCollectionAsync(SystemStore.SystemDb, Definition(), cancellationToken);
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

        _cache.Clear();
        return new TierStateSaved(Collection);
    }

    public async ValueTask<TierStateLookupOutcome> GetAsync(string databaseKey, CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDocumentId(databaseKey))
        {
            return new TierStateMissing(databaseKey);
        }

        if (_cache.TryGet(databaseKey, out var cached))
        {
            return cached.State is { } hit ? hit : new TierStateMissing(databaseKey);
        }

        var found = await engine.GetDocumentAsync(SystemStore.SystemDb, Collection, databaseKey, cancellationToken: cancellationToken);
        return found switch
        {
            StoredDocument document => Remember(ToState(document)),
            DocumentNotFound => RememberMissing(databaseKey),
            CollectionNotFound => RememberMissing(databaseKey),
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

        var values = new Dictionary<string, object?>
        {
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
        AddIfPresent(values, "last_evicted_node", state.LastEvictedNode);
        if (state.LastEvictedAt is { } evictedAt)
        {
            values["last_evicted_at"] = SystemDocuments.Timestamp(evictedAt);
        }

        var written = await engine.UpsertDocumentAsync(
            SystemStore.SystemDb,
            Collection,
            state.DatabaseKey,
            SystemDocuments.BuildJson(values),
            cancellationToken);
        var outcome = written switch
        {
            StoredDocument document => (TierStateWriteOutcome)Saved(ToState(document)),
            CollectionNotFound nf => new TierStorageFailure($"Collection '{nf.Name}' is missing; call InitializeAsync first."),
            DocumentNotFound dnf => new TierStorageFailure($"Storage state '{dnf.Id}' vanished during write."),
            EngineValidationFailure v => new TierStorageFailure(v.Message),
            UniqueConstraintFailure u => new TierStorageFailure(u.Detail),
            ForeignKeyFailure fk => new TierStorageFailure($"Project '{state.ProjectId}' does not exist: {fk.Detail}"),
            StorageFailure s => new TierStorageFailure(s.Detail),
        };
        return outcome;
    }

    public async ValueTask<TierStateWriteOutcome> MarkHotAsync(string databaseKey, CancellationToken cancellationToken)
    {
        _cache.Remove(databaseKey);
        var current = await GetAsync(databaseKey, cancellationToken);
        return current switch
        {
            DatabaseStorageState state when state.Tier == StorageTier.Hot => new TierStateSaved(databaseKey),
            DatabaseStorageState state => await SaveAsync(state with { Tier = StorageTier.Hot }, cancellationToken),
            TierStateMissing => new TierStateSaved(databaseKey),
            TierStorageFailure failure => failure,
        };
    }

    public async ValueTask<TierStateWriteOutcome> DeleteAsync(string databaseKey, CancellationToken cancellationToken)
    {
        _cache.Remove(databaseKey);
        if (!Identifiers.IsValidDocumentId(databaseKey))
        {
            return new TierStateSaved(databaseKey);
        }

        var deleted = await engine.DeleteDocumentAsync(SystemStore.SystemDb, Collection, databaseKey, cancellationToken);
        _cache.Remove(databaseKey);
        return deleted switch
        {
            DocumentDeleted => new TierStateSaved(databaseKey),
            DocumentNotFound => new TierStateSaved(databaseKey),
            CollectionNotFound => new TierStateSaved(databaseKey),
            ForeignKeyFailure fk => new TierStorageFailure(fk.Detail),
            StorageFailure s => new TierStorageFailure(s.Detail),
        };
    }

    public int ForgetPrefix(string databaseKeyPrefix) => _cache.RemovePrefix(databaseKeyPrefix);

    public async ValueTask<TierStateListOutcome> ListPageByProjectAsync(string projectId, int limit, CancellationToken cancellationToken)
    {
        var filter = new FilterNode(FilterOperator.Eq, "project_id", SystemDocuments.ToElement(projectId));
        var page = await engine.QueryAsync(
            SystemStore.SystemDb,
            Collection,
            new QueryRequest(Where: filter, Limit: Math.Clamp(limit, 1, PageSize)),
            cancellationToken);
        return page switch
        {
            QueryResponse response => ToStates(response),
            CollectionNotFound => (TierStateListOutcome)Array.Empty<DatabaseStorageState>(),
            EngineValidationFailure v => new TierStorageFailure(v.Message),
            StorageFailure s => new TierStorageFailure(s.Detail),
        };
    }

    private static CreateCollectionRequest Definition() => new(
        Collection,
        CollectionMode.Schema,
        [
            new FieldDefinition("database_key", FieldType.Text, Required: true, Unique: true),
            new FieldDefinition("project_id", FieldType.Ref, Required: true, RefCollection: "projects", OnDelete: OnDeleteAction.Cascade),
            new FieldDefinition("database_name", FieldType.Text, Required: true),
            new FieldDefinition("tier", FieldType.Text, Required: true, AllowedValues: [StorageTier.Hot, StorageTier.Cold]),
            new FieldDefinition("last_seq", FieldType.Whole),
            new FieldDefinition("max_hlc", FieldType.Whole),
            new FieldDefinition("raw_bytes", FieldType.Whole),
            new FieldDefinition("compressed_bytes", FieldType.Whole),
            new FieldDefinition("raw_sha256", FieldType.Text),
            new FieldDefinition("s3_key", FieldType.Text),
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
        SystemDocuments.ReadLong(document, "restore_epoch"));

    private bool IsLocallyColdState(DatabaseStorageState state) =>
        state.Tier == StorageTier.Cold && string.Equals(state.LastEvictedNode, engine.NodeId, StringComparison.Ordinal);

    private DatabaseStorageState Remember(DatabaseStorageState state)
    {
        _cache.Set(state.DatabaseKey, new CachedTierState(state));
        return state;
    }

    private TierStateMissing RememberMissing(string databaseKey)
    {
        _cache.Set(databaseKey, new CachedTierState(null));
        return new TierStateMissing(databaseKey);
    }

    private TierStateSaved Saved(DatabaseStorageState state)
    {
        Remember(state);
        return new TierStateSaved(state.DatabaseKey);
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
