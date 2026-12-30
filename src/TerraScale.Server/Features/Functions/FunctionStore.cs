using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Functions;

public sealed record StoreMissing;

public sealed record StoreFailed(string Message);

public sealed record StoreWritten;

public readonly union StoreWriteOutcome(StoreWritten, StoreFailed);

public readonly union StoreReadOutcome<T>(T, StoreMissing, StoreFailed);

public sealed record StorePage<T>(IReadOnlyList<T> Items, string? NextCursor);

public readonly union StoreListOutcome<T>(StorePage<T>, StoreFailed);

public sealed record StoreKeys(string ProjectId, string? Function = null, string? Tag = null);

public sealed class FunctionStore(DocumentEngine engine) : IServerInitializer
{
    public const string Database = SystemStore.SystemDb;
    public const string Functions = "fn_functions";
    public const string Versions = "fn_versions";
    public const string Environments = "fn_environments";
    public const string Deployments = "fn_deployments";
    public const string Activations = "fn_activations";
    public const string Secrets = "fn_secrets";
    public const string Idempotency = "fn_idempotency";
    public const string Egress = "fn_egress";
    public const string Schedules = "fn_schedules";

    public const string ProjectField = "project_id";
    private const string FunctionField = "function";
    private const string TagField = "tag";
    private const string RecordField = "record";

    public static readonly IReadOnlyList<string> ProjectCollections = [Functions, Versions, Environments, Deployments, Activations, Secrets, Idempotency];

    public int Order => 40;

    public async ValueTask<StartupOutcome> InitializeServerAsync(CancellationToken cancellationToken)
    {
        foreach (var name in new[] { Functions, Versions, Environments, Deployments, Activations, Secrets, Idempotency, Egress, Schedules })
        {
            var definition = new CreateCollectionRequest(
                name,
                CollectionMode.Schema,
                [
                    new FieldDefinition(ProjectField, FieldType.Text, Required: true, MaxLength: 64),
                    new FieldDefinition(FunctionField, FieldType.Text, MaxLength: 64),
                    new FieldDefinition(TagField, FieldType.Text, MaxLength: 64),
                    new FieldDefinition(RecordField, FieldType.Json, Required: true),
                ],
                [new IndexDefinition(name + "_scope", [ProjectField, FunctionField, TagField]), new IndexDefinition(name + "_tag", [TagField])]);
            if (await engine.CreateCollectionAsync(Database, definition, cancellationToken) is EngineValidationFailure or StorageFailure)
            {
                return new StartupFailed("Functions", $"Could not create the {name} collection.");
            }
        }

        return new StartupReady();
    }

    public static string Id(params string[] parts) => string.Join('_', parts);

    public async ValueTask<StoreReadOutcome<T>> GetAsync<T>(string collection, string id, CancellationToken cancellationToken)
        where T : class
    {
        if (!Identifiers.IsValidDocumentId(id))
        {
            return new StoreMissing();
        }

        return await engine.GetDocumentAsync(Database, collection, id, cancellationToken: cancellationToken) switch
        {
            StoredDocument document => Read<T>(document) is { } value ? value : new StoreFailed($"a stored {collection} record is unreadable"),
            DocumentNotFound => new StoreMissing(),
            CollectionNotFound missing => new StoreFailed(missing.Name + " is missing"),
            EngineValidationFailure invalid => new StoreFailed(invalid.Message),
            StorageFailure failure => new StoreFailed(failure.Detail),
        };
    }

    public async ValueTask<StoreWriteOutcome> PutAsync<T>(string collection, string id, StoreKeys keys, T record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var payload = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
        {
            [ProjectField] = JsonSerializer.SerializeToElement(keys.ProjectId, ServerJson.Options),
            [RecordField] = JsonSerializer.SerializeToElement(record, ServerJson.Options),
        };
        if (keys.Function is { } function)
        {
            payload[FunctionField] = JsonSerializer.SerializeToElement(function, ServerJson.Options);
        }

        if (keys.Tag is { } tag)
        {
            payload[TagField] = JsonSerializer.SerializeToElement(tag, ServerJson.Options);
        }

        return await engine.UpsertDocumentAsync(Database, collection, id, JsonSerializer.SerializeToElement(payload, ServerJson.Options), cancellationToken) switch
        {
            StoredDocument => new StoreWritten(),
            CollectionNotFound missing => new StoreFailed(missing.Name + " is missing"),
            DocumentNotFound => new StoreFailed("the record disappeared while it was written"),
            EngineValidationFailure invalid => new StoreFailed(invalid.Message),
            UniqueConstraintFailure unique => new StoreFailed(unique.Detail),
            ForeignKeyFailure foreign => new StoreFailed(foreign.Detail),
            StorageFailure failure => new StoreFailed(failure.Detail),
        };
    }

    public async ValueTask<StoreWriteOutcome> DeleteAsync(string collection, string id, CancellationToken cancellationToken) =>
        await engine.DeleteDocumentAsync(Database, collection, id, cancellationToken) switch
        {
            DocumentDeleted => new StoreWritten(),
            DocumentNotFound => new StoreWritten(),
            CollectionNotFound missing => new StoreFailed(missing.Name + " is missing"),
            ForeignKeyFailure foreign => new StoreFailed(foreign.Detail),
            StorageFailure failure => new StoreFailed(failure.Detail),
        };

    public async ValueTask<StoreListOutcome<T>> ListAsync<T>(string collection, StoreKeys keys, int limit, string? cursor, CancellationToken cancellationToken)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(keys);
        var filters = new List<FilterNode> { Eq(ProjectField, keys.ProjectId) };
        if (keys.Function is { } function)
        {
            filters.Add(Eq(FunctionField, function));
        }

        if (keys.Tag is { } tag)
        {
            filters.Add(Eq(TagField, tag));
        }

        var query = new QueryRequest(
            Where: new FilterNode(FilterOperator.And, Children: filters),
            Sort: [new SortSpec("id", SortDirection.Desc)],
            Limit: Math.Clamp(limit, 1, 1000),
            Cursor: cursor,
            IncludeTotal: false);
        return await engine.QueryAsync(Database, collection, query, cancellationToken) switch
        {
            QueryResponse page => Page<T>(collection, page),
            CollectionNotFound missing => new StoreFailed(missing.Name + " is missing"),
            EngineValidationFailure invalid => new StoreFailed(invalid.Message),
            StorageFailure failure => new StoreFailed(failure.Detail),
        };
    }

    public async ValueTask<StoreListOutcome<T>> ListTaggedAsync<T>(string collection, string tag, int limit, CancellationToken cancellationToken)
        where T : class
    {
        var query = new QueryRequest(Where: Eq(TagField, tag), Limit: Math.Clamp(limit, 1, 1000), IncludeTotal: false);
        return await engine.QueryAsync(Database, collection, query, cancellationToken) switch
        {
            QueryResponse page => Page<T>(collection, page),
            CollectionNotFound missing => new StoreFailed(missing.Name + " is missing"),
            EngineValidationFailure invalid => new StoreFailed(invalid.Message),
            StorageFailure failure => new StoreFailed(failure.Detail),
        };
    }

    public async ValueTask<StoreListOutcome<T>> ListPageAsync<T>(string collection, int limit, string? cursor, CancellationToken cancellationToken)
        where T : class
    {
        var query = new QueryRequest(
            Sort: [new SortSpec("id", SortDirection.Asc)],
            Limit: Math.Clamp(limit, 1, 1000),
            Cursor: cursor,
            IncludeTotal: false);
        return await engine.QueryAsync(Database, collection, query, cancellationToken) switch
        {
            QueryResponse page => Page<T>(collection, page),
            CollectionNotFound missing => new StoreFailed(missing.Name + " is missing"),
            EngineValidationFailure invalid => new StoreFailed(invalid.Message),
            StorageFailure failure => new StoreFailed(failure.Detail),
        };
    }

    public async ValueTask<StoreListOutcome<T>> ListAllAsync<T>(string collection, StoreKeys keys, int max, CancellationToken cancellationToken)
        where T : class
    {
        var items = new List<T>();
        string? cursor = null;
        do
        {
            switch (await ListAsync<T>(collection, keys, 500, cursor, cancellationToken))
            {
                case StorePage<T> page:
                    items.AddRange(page.Items);
                    cursor = page.NextCursor;
                    break;
                case StoreFailed failed:
                    return failed;
            }
        }
        while (cursor is not null && items.Count < max);

        return new StorePage<T>(items, null);
    }

    private static StoreListOutcome<T> Page<T>(string collection, QueryResponse page)
        where T : class
    {
        var items = new List<T>(page.Items.Count);
        foreach (var document in page.Items)
        {
            if (Read<T>(document) is not { } value)
            {
                return new StoreFailed($"a stored {collection} record is unreadable");
            }

            items.Add(value);
        }

        return new StorePage<T>(items, page.NextCursor);
    }

    private static T? Read<T>(StoredDocument document)
        where T : class
    {
        if (!document.Data.TryGetValue(RecordField, out var record))
        {
            return null;
        }

        try
        {
            return record.Deserialize<T>(ServerJson.Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static FilterNode Eq(string field, string value) =>
        new(FilterOperator.Eq, field, JsonSerializer.SerializeToElement(value, ServerJson.Options));
}
