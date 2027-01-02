using Microsoft.Data.Sqlite;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    public const int MaxCollectionsPerRequest = 100;
    public const int MaxCollectionsPerSchema = 500;

    private static readonly SemaphoreSlim LargeSchemas = new(Math.Max(1, Environment.ProcessorCount / 2));

    private sealed record PlannedCollections(
        IReadOnlyList<CollectionDefinition> Created,
        IReadOnlyList<CollectionDefinition> Existing,
        IReadOnlyList<PendingOp> Ops);

    private readonly union PlanCollectionsOutcome(PlannedCollections, CollectionAlreadyExists, EngineValidationFailure);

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

        return await CreateInOneTransactionAsync(databaseKey, TargetsFirst(requests), skipExisting, relationsApart: false, cancellationToken).ConfigureAwait(false);
    }

    private static IReadOnlyList<CreateCollectionRequest> TargetsFirst(IReadOnlyList<CreateCollectionRequest> requests) =>
        requests.All(static request => request?.Name is not null) && CollectionOrder.TargetsFirst(requests) is IReadOnlyList<CreateCollectionRequest> ordered
            ? ordered
            : requests;

    public async ValueTask<CreateCollectionsOutcome> CreateSchemaAsync(
        string databaseKey,
        IReadOnlyList<CreateCollectionRequest> requests,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(requests);
        if (requests.Count is 0 or > MaxCollectionsPerSchema)
        {
            return new EngineValidationFailure($"A schema must contain between 1 and {MaxCollectionsPerSchema} collections.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (requests.Count <= MaxCollectionsPerRequest)
        {
            return await CreateInOneTransactionAsync(databaseKey, requests, skipExisting: true, relationsApart: true, CancellationToken.None).ConfigureAwait(false);
        }

        await LargeSchemas.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await CreateInOneTransactionAsync(databaseKey, requests, skipExisting: true, relationsApart: true, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            LargeSchemas.Release();
        }
    }

    private async ValueTask<CreateCollectionsOutcome> CreateInOneTransactionAsync(
        string databaseKey,
        IReadOnlyList<CreateCollectionRequest> requests,
        bool skipExisting,
        bool relationsApart,
        CancellationToken cancellationToken)
    {
        await using var lease = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        _hot.Peek(databaseKey)?.ReleaseLive();
        var openOutcome = await OpenAndBootstrapLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            SqliteConnection conn => await RunCreateCollectionsAsync(conn, databaseKey, requests, skipExisting, relationsApart, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private async ValueTask<CreateCollectionsOutcome> RunCreateCollectionsAsync(
        SqliteConnection conn,
        string databaseKey,
        IReadOnlyList<CreateCollectionRequest> requests,
        bool skipExisting,
        bool relationsApart,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var loaded = await LoadSchemasAsync(conn, transaction: null, cancellationToken).ConfigureAwait(false);
            return loaded switch
            {
                StorageFailure f => f,
                Dictionary<string, CollectionDefinition> existing => PlanCollections(requests, existing, skipExisting, relationsApart) switch
                {
                    PlannedCollections { Created.Count: 0 } nothing => new CollectionsCreated([], nothing.Existing),
                    PlannedCollections plan => await CommitCreateCollectionsAsync(conn, databaseKey, plan, cancellationToken).ConfigureAwait(false),
                    CollectionAlreadyExists exists => exists,
                    EngineValidationFailure invalid => invalid,
                },
            };
        }
    }

    private PlanCollectionsOutcome PlanCollections(
        IReadOnlyList<CreateCollectionRequest> requests,
        Dictionary<string, CollectionDefinition> stored,
        bool skipExisting,
        bool relationsApart)
    {
        var known = new Dictionary<string, CollectionDefinition>(stored, StringComparer.Ordinal);
        var created = new List<string>(requests.Count);
        var existing = new List<CollectionDefinition>();
        var later = new List<CreateCollectionRequest>();
        var ops = new List<PendingOp>(requests.Count);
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

            var first = relationsApart ? request with { Relations = [] } : WithKnownRelations(request, known);
            var validated = SchemaCompiler.Validate(first, known);
            if (validated is SchemaValidationError invalid)
            {
                return new EngineValidationFailure(invalid.Message);
            }

            if (validated is CollectionDefinition schema)
            {
                var payload = EngineJson.SerializeSchema(schema);
                if (CheckSchemaOpSize(payload) is { } tooLarge)
                {
                    return tooLarge;
                }

                known.Add(schema.Name, schema);
                created.Add(schema.Name);
                ops.Add(new PendingOp(OpLogKinds.CollectionCreate, schema.Name, null, payload, Clock.Next()));
                if ((first.Relations?.Count ?? 0) < (request.Relations?.Count ?? 0))
                {
                    later.Add(request);
                }
            }
        }

        foreach (var request in later)
        {
            if (AddLaterRelations(request, known, ops) is { } failed)
            {
                return failed;
            }
        }

        return new PlannedCollections([.. created.Select(name => known[name])], existing, ops);
    }

    private static CreateCollectionRequest WithKnownRelations(CreateCollectionRequest request, Dictionary<string, CollectionDefinition> known)
    {
        var relations = request.Relations ?? [];
        var possible = relations.TakeWhile(relation => IsKnownTarget(request, relation, known)).ToArray();
        return possible.Length == relations.Count ? request : request with { Relations = possible };
    }

    private static bool IsKnownTarget(CreateCollectionRequest request, RelationDefinition relation, Dictionary<string, CollectionDefinition> known) =>
        string.Equals(relation.TargetCollection, request.Name, StringComparison.Ordinal) || known.ContainsKey(relation.TargetCollection);

    private EngineValidationFailure? AddLaterRelations(CreateCollectionRequest request, Dictionary<string, CollectionDefinition> known, List<PendingOp> ops)
    {
        var current = known[request.Name];
        var added = (request.Relations ?? []).Skip(current.Relations.Count).ToArray();
        foreach (var relation in added)
        {
            if (!IsKnownTarget(request, relation, known))
            {
                return new EngineValidationFailure($"Relation '{request.Name}.{relation.Name}' targets collection '{relation.TargetCollection}', which does not exist and is not in this list.");
            }
        }

        var validated = SchemaCompiler.Validate(
            new CreateCollectionRequest(current.Name, current.Mode, current.Fields, current.Indexes, [.. current.Relations, .. added], current.Description, current.SearchUndeclared),
            known);
        return validated switch
        {
            SchemaValidationError invalid => new EngineValidationFailure(invalid.Message),
            CollectionDefinition updated => QueueRelations(updated, added, known, ops),
        };
    }

    private EngineValidationFailure? QueueRelations(
        CollectionDefinition updated,
        RelationDefinition[] added,
        Dictionary<string, CollectionDefinition> known,
        List<PendingOp> ops)
    {
        foreach (var relation in added)
        {
            var payload = EngineJson.SerializeCollectionAddRelation(new CollectionAddRelationPayload(updated.Name, relation));
            if (CheckSchemaOpSize(payload) is { } tooLarge)
            {
                return tooLarge;
            }

            ops.Add(new PendingOp(OpLogKinds.CollectionAddRelation, updated.Name, null, payload, Clock.Next()));
        }

        known[updated.Name] = updated;
        return null;
    }

    private async ValueTask<CreateCollectionsOutcome> CommitCreateCollectionsAsync(
        SqliteConnection conn,
        string databaseKey,
        PlannedCollections plan,
        CancellationToken cancellationToken)
    {
        var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
        if (!SqliteAdapter.TryBeginImmediate(conn, out var opened, out var refused))
        {
            return refused;
        }

        await using var tx = opened;
        var compact = CompactStorageEnabled;
        var indexed = DefaultIndexMaxRows > 0 && !string.Equals(databaseKey, SystemDatabaseKey, StringComparison.Ordinal);
        var indexes = new List<DefaultIndex>();
        for (var i = 0; i < plan.Created.Count; i++)
        {
            var schema = plan.Created[i];
            var table = await ApplyCreateCollectionTableAsync(conn, tx, schema, now, plan.Ops[i].Hlc, nodeId, cancellationToken, compact).ConfigureAwait(false);
            if (MapCreateCollectionError(table) is { } failedTable)
            {
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                return failedTable;
            }

            if (indexed)
            {
                indexes.AddRange(DefaultIndexes.For(schema));
            }
        }

        for (var i = 0; i < plan.Created.Count; i++)
        {
            var declared = await ApplyCreateCollectionIndexesAsync(conn, tx, plan.Created[i], cancellationToken, compact).ConfigureAwait(false);
            if (MapCreateCollectionError(declared) is { } failedDeclared)
            {
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                return failedDeclared;
            }
        }

        var written = FromWrite(await WriteDefaultIndexesAsync(conn, tx, indexes, rebuild: false, cancellationToken).ConfigureAwait(false));
        if (MapCreateCollectionError(written) is { } unindexed)
        {
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return unindexed;
        }

        for (var i = 0; i < plan.Created.Count; i++)
        {
            if (compact && !ShouldCreateFtsEagerly(plan.Created[i]))
            {
                continue;
            }

            var fts = await ApplyCreateCollectionFtsAsync(conn, tx, plan.Created[i].Name, cancellationToken, compact).ConfigureAwait(false);
            if (MapCreateCollectionError(fts) is { } failedFts)
            {
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                return failedFts;
            }
        }

        var created = new CollectionsCreated(plan.Created, plan.Existing);
        return MapCollectionsCommit(databaseKey, created, await CommitWithOpLogAsync(conn, tx, databaseKey, [.. plan.Ops], cancellationToken).ConfigureAwait(false));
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
