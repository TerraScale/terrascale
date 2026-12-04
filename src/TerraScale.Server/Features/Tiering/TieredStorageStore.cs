using System.Collections.Concurrent;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Tiering;

public sealed class TieredStorageStore(DocumentEngine engine)
{
    public const string Collection = "db_storage_state";

    private const int PageSize = 1000;

    private readonly ConcurrentDictionary<string, byte> _cold = new(StringComparer.Ordinal);

    public string NodeId => engine.NodeId;

    public int ColdCount => _cold.Count;

    public bool IsCold(string databaseKey) =>
        !string.IsNullOrEmpty(databaseKey) && _cold.ContainsKey(databaseKey);

    public IReadOnlyList<string> ColdKeys() => [.. _cold.Keys.Order(StringComparer.Ordinal)];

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

        return await LoadColdKeysAsync(cancellationToken);
    }

    public async ValueTask<TierStateLookupOutcome> GetAsync(string databaseKey, CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDocumentId(databaseKey))
        {
            return new TierStateMissing(databaseKey);
        }

        var found = await engine.GetDocumentAsync(SystemStore.SystemDb, Collection, databaseKey, cancellationToken: cancellationToken);
        return found switch
        {
            StoredDocument document => ToState(document),
            DocumentNotFound => new TierStateMissing(databaseKey),
            CollectionNotFound => new TierStateMissing(databaseKey),
            EngineValidationFailure => new TierStateMissing(databaseKey),
            StorageFailure s => new TierStorageFailure(s.Detail),
        };
    }

    public async ValueTask<TierStateListOutcome> ListByProjectAsync(string projectId, CancellationToken cancellationToken)
    {
        var filter = new FilterNode(FilterOperator.Eq, "project_id", SystemDocuments.ToElement(projectId));
        return await QueryAllAsync(filter, cancellationToken);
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
            StoredDocument => (TierStateWriteOutcome)new TierStateSaved(state.DatabaseKey),
            CollectionNotFound nf => new TierStorageFailure($"Collection '{nf.Name}' is missing; call InitializeAsync first."),
            DocumentNotFound dnf => new TierStorageFailure($"Storage state '{dnf.Id}' vanished during write."),
            EngineValidationFailure v => new TierStorageFailure(v.Message),
            UniqueConstraintFailure u => new TierStorageFailure(u.Detail),
            ForeignKeyFailure fk => new TierStorageFailure($"Project '{state.ProjectId}' does not exist: {fk.Detail}"),
            StorageFailure s => new TierStorageFailure(s.Detail),
        };
        if (outcome is TierStateSaved)
        {
            Track(state);
        }

        return outcome;
    }

    public async ValueTask<TierStateWriteOutcome> MarkHotAsync(string databaseKey, CancellationToken cancellationToken)
    {
        _cold.TryRemove(databaseKey, out _);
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
        _cold.TryRemove(databaseKey, out _);
        if (!Identifiers.IsValidDocumentId(databaseKey))
        {
            return new TierStateSaved(databaseKey);
        }

        var deleted = await engine.DeleteDocumentAsync(SystemStore.SystemDb, Collection, databaseKey, cancellationToken);
        return deleted switch
        {
            DocumentDeleted => new TierStateSaved(databaseKey),
            DocumentNotFound => new TierStateSaved(databaseKey),
            CollectionNotFound => new TierStateSaved(databaseKey),
            ForeignKeyFailure fk => new TierStorageFailure(fk.Detail),
            StorageFailure s => new TierStorageFailure(s.Detail),
        };
    }

    public int ForgetPrefix(string databaseKeyPrefix)
    {
        var removed = 0;
        foreach (var key in _cold.Keys)
        {
            if (key.StartsWith(databaseKeyPrefix, StringComparison.Ordinal) && _cold.TryRemove(key, out _))
            {
                removed++;
            }
        }

        return removed;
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

    private void Track(DatabaseStorageState state)
    {
        if (state.Tier == StorageTier.Cold && string.Equals(state.LastEvictedNode, engine.NodeId, StringComparison.Ordinal))
        {
            _cold[state.DatabaseKey] = 0;
        }
        else
        {
            _cold.TryRemove(state.DatabaseKey, out _);
        }
    }

    private async ValueTask<TierStateWriteOutcome> LoadColdKeysAsync(CancellationToken cancellationToken)
    {
        var filter = new FilterNode(FilterOperator.Eq, "tier", SystemDocuments.ToElement(StorageTier.Cold));
        var listed = await QueryAllAsync(filter, cancellationToken);
        return listed switch
        {
            IReadOnlyList<DatabaseStorageState> states => ReplaceColdKeys(states),
            TierStorageFailure failure => failure,
        };
    }

    private TierStateSaved ReplaceColdKeys(IReadOnlyList<DatabaseStorageState> states)
    {
        _cold.Clear();
        foreach (var state in states)
        {
            Track(state);
        }

        return new TierStateSaved(Collection);
    }

    private async ValueTask<TierStateListOutcome> QueryAllAsync(FilterNode filter, CancellationToken cancellationToken)
    {
        var results = new List<DatabaseStorageState>();
        var offset = 0;
        while (true)
        {
            var page = await engine.QueryAsync(
                SystemStore.SystemDb,
                Collection,
                new QueryRequest(Where: filter, Limit: PageSize, Offset: offset),
                cancellationToken);
            var failure = page switch
            {
                QueryResponse response => Append(results, response),
                CollectionNotFound => null,
                EngineValidationFailure v => new TierStorageFailure(v.Message),
                StorageFailure s => new TierStorageFailure(s.Detail),
            };
            if (failure is { } listFailure)
            {
                return listFailure;
            }

            if (page is not QueryResponse { Items.Count: PageSize })
            {
                return results;
            }

            offset += PageSize;
        }
    }

    private static TierStorageFailure? Append(List<DatabaseStorageState> results, QueryResponse response)
    {
        foreach (var document in response.Items)
        {
            results.Add(ToState(document));
        }

        return null;
    }
}
