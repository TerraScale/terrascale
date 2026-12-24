using Microsoft.Data.Sqlite;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    public const int MaxCollectionsPerRequest = 100;

    public async ValueTask<CreateCollectionOutcome> CreateCollectionAsync(
        string databaseKey,
        CreateCollectionRequest request,
        CancellationToken cancellationToken = default)
    {
        var created = await CreateCollectionsAsync(databaseKey, [request], skipExisting: false, cancellationToken).ConfigureAwait(false);
        return created switch
        {
            CollectionsCreated done => done.Created[0],
            CollectionAlreadyExists exists => exists,
            EngineValidationFailure invalid => invalid,
            StorageFailure failure => failure,
        };
    }

    public async ValueTask<CreateCollectionsOutcome> CreateCollectionsAsync(
        string databaseKey,
        IReadOnlyList<CreateCollectionRequest> requests,
        bool skipExisting,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(requests);
        if (requests.Count is 0 or > MaxCollectionsPerRequest)
        {
            return new EngineValidationFailure($"collections must contain between 1 and {MaxCollectionsPerRequest} collections.");
        }

        await using var lease = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        var openOutcome = await OpenAndBootstrapLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            SqliteConnection conn => await RunCreateCollectionsAsync(conn, databaseKey, requests, skipExisting, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private async ValueTask<CreateCollectionsOutcome> RunCreateCollectionsAsync(
        SqliteConnection conn,
        string databaseKey,
        IReadOnlyList<CreateCollectionRequest> requests,
        bool skipExisting,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var loaded = await LoadSchemasAsync(conn, transaction: null, cancellationToken).ConfigureAwait(false);
            return loaded switch
            {
                StorageFailure f => f,
                Dictionary<string, CollectionDefinition> existing => PlanCollections(requests, existing, skipExisting) switch
                {
                    CollectionsCreated { Created.Count: 0 } nothing => nothing,
                    CollectionsCreated plan => await CommitCreateCollectionsAsync(conn, databaseKey, plan, cancellationToken).ConfigureAwait(false),
                    CollectionAlreadyExists exists => exists,
                    EngineValidationFailure invalid => invalid,
                    StorageFailure failure => failure,
                },
            };
        }
    }

    private static CreateCollectionsOutcome PlanCollections(
        IReadOnlyList<CreateCollectionRequest> requests,
        Dictionary<string, CollectionDefinition> stored,
        bool skipExisting)
    {
        var known = new Dictionary<string, CollectionDefinition>(stored, StringComparer.Ordinal);
        var created = new List<CollectionDefinition>(requests.Count);
        var existing = new List<CollectionDefinition>();
        foreach (var request in requests)
        {
            if (request is null)
            {
                return new EngineValidationFailure("Each collection must be a JSON object.");
            }

            if (SchemaCompiler.ValidateShape(request) is { } shapeError)
            {
                return new EngineValidationFailure(shapeError.Message);
            }

            if (known.TryGetValue(request.Name, out var present))
            {
                if (!skipExisting || !stored.ContainsKey(request.Name))
                {
                    return new CollectionAlreadyExists(request.Name);
                }

                existing.Add(present);
                continue;
            }

            var validated = SchemaCompiler.Validate(request, known);
            if (validated is SchemaValidationError invalid)
            {
                return new EngineValidationFailure(invalid.Message);
            }

            if (validated is CollectionDefinition schema)
            {
                known.Add(schema.Name, schema);
                created.Add(schema);
            }
        }

        return new CollectionsCreated(created, existing);
    }

    private async ValueTask<CreateCollectionsOutcome> CommitCreateCollectionsAsync(
        SqliteConnection conn,
        string databaseKey,
        CollectionsCreated plan,
        CancellationToken cancellationToken)
    {
        var ops = new List<PendingOp>(plan.Created.Count);
        foreach (var schema in plan.Created)
        {
            var payload = EngineJson.SerializeSchema(schema);
            if (CheckSchemaOpSize(payload) is { } tooLarge)
            {
                return tooLarge;
            }

            ops.Add(new PendingOp(OpLogKinds.CollectionCreate, schema.Name, null, payload, Clock.Next()));
        }

        var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
        if (!SqliteAdapter.TryBeginImmediate(conn, out var opened, out var refused))
        {
            return refused;
        }

        await using var tx = opened;
        for (var i = 0; i < ops.Count; i++)
        {
            var schema = plan.Created[i];
            var ddl = await ApplyCreateCollectionDdlAsync(conn, tx, schema, now, ops[i].Hlc, nodeId, cancellationToken).ConfigureAwait(false);
            if (ddl is int && DefaultIndexMaxRows > 0 && !string.Equals(databaseKey, SystemDatabaseKey, StringComparison.Ordinal))
            {
                ddl = FromWrite(await WriteDefaultIndexesAsync(conn, tx, DefaultIndexes.For(schema), rebuild: false, cancellationToken).ConfigureAwait(false));
            }

            if (MapCreateCollectionError(ddl) is { } failed)
            {
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                return failed;
            }
        }

        return MapCollectionsCommit(databaseKey, plan, await CommitWithOpLogAsync(conn, tx, databaseKey, ops, cancellationToken).ConfigureAwait(false));
    }

    private CreateCollectionsOutcome MapCollectionsCommit(string databaseKey, CollectionsCreated plan, SqliteWriteOutcome commit) => commit switch
    {
        int => OnCollectionsCreated(databaseKey, plan),
        SqliteUniqueViolation => new CollectionAlreadyExists(plan.Created[0].Name),
        SqliteForeignKeyViolation fk => new EngineValidationFailure(fk.Detail),
        SqliteConstraintViolation c => new EngineValidationFailure(c.Detail),
        SqliteBusy b => StorageFailure.Busy(b.Detail),
        SqliteStorageFailure f => new StorageFailure(f.Detail),
    };

    private CollectionsCreated OnCollectionsCreated(string databaseKey, CollectionsCreated plan)
    {
        InvalidateCatalog(databaseKey);
        return plan;
    }

    private static CreateCollectionsOutcome? MapCreateCollectionError(SchemaDdlOutcome outcome) => outcome switch
    {
        int => null,
        SchemaValidationError err => new EngineValidationFailure(err.Message),
        SqliteUniqueViolation u => new EngineValidationFailure(u.Detail),
        SqliteForeignKeyViolation fk => new EngineValidationFailure(fk.Detail),
        SqliteConstraintViolation c => new EngineValidationFailure(c.Detail),
        SqliteBusy b => StorageFailure.Busy(b.Detail),
        SqliteStorageFailure f => new StorageFailure(f.Detail),
    };
}
