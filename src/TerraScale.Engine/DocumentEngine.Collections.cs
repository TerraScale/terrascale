using System.Text;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    public async ValueTask<ListCollectionsOutcome> ListCollectionsAsync(
        string databaseKey,
        CancellationToken cancellationToken = default)
    {
        var openOutcome = await OpenHotExistingAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            HotConnectionScope scope => await RunListCollectionsAsync(scope, databaseKey, cancellationToken).ConfigureAwait(false),
            DatabaseAbsent => Array.Empty<CollectionDefinition>(),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public async ValueTask<GetCollectionOutcome> GetCollectionAsync(
        string databaseKey,
        string collectionName,
        CancellationToken cancellationToken = default)
    {
        var openOutcome = await OpenExistingAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            SqliteConnection conn => await RunGetCollectionAsync(conn, databaseKey, collectionName, cancellationToken).ConfigureAwait(false),
            DatabaseAbsent => new CollectionNotFound(collectionName),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public async ValueTask<CreateCollectionOutcome> CreateCollectionAsync(
        string databaseKey,
        CreateCollectionRequest request,
        CancellationToken cancellationToken = default)
    {
        await using var lease = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        var openOutcome = await OpenAndBootstrapLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            SqliteConnection conn => await RunCreateCollectionAsync(conn, databaseKey, request, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public async ValueTask<AlterCollectionOutcome> AddFieldAsync(
        string databaseKey,
        string collectionName,
        FieldDefinition field,
        CancellationToken cancellationToken = default)
    {
        await using var lease = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        var openOutcome = await OpenExistingLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            DatabaseAbsent => new CollectionNotFound(collectionName),
            SqliteConnection conn => await RunAddFieldAsync(conn, databaseKey, collectionName, field, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public async ValueTask<AlterCollectionOutcome> AddRelationAsync(
        string databaseKey,
        string collectionName,
        RelationDefinition relation,
        CancellationToken cancellationToken = default)
    {
        await using var lease = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        var openOutcome = await OpenExistingLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            DatabaseAbsent => new CollectionNotFound(collectionName),
            SqliteConnection conn => await RunAddRelationAsync(conn, databaseKey, collectionName, relation, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public async ValueTask<AlterCollectionOutcome> CreateIndexAsync(
        string databaseKey,
        string collectionName,
        CreateIndexRequest request,
        CancellationToken cancellationToken = default)
    {
        await using var lease = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        var openOutcome = await OpenExistingLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            DatabaseAbsent => new CollectionNotFound(collectionName),
            SqliteConnection conn => await RunCreateIndexAsync(conn, databaseKey, collectionName, request, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public async ValueTask<DropIndexOutcome> DropIndexAsync(
        string databaseKey,
        string collectionName,
        string indexName,
        CancellationToken cancellationToken = default)
    {
        if (!Identifiers.IsValidName(indexName))
        {
            return new EngineValidationFailure("Invalid index name.");
        }

        await using var lease = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        var openOutcome = await OpenExistingLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            DatabaseAbsent => new CollectionNotFound(collectionName),
            SqliteConnection conn => await RunDropIndexAsync(conn, databaseKey, collectionName, indexName, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public async ValueTask<DropCollectionOutcome> DropCollectionAsync(
        string databaseKey,
        string collectionName,
        CancellationToken cancellationToken = default)
    {
        await using var lease = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        var openOutcome = await OpenExistingLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            DatabaseAbsent => new CollectionNotFound(collectionName),
            SqliteConnection conn => await RunDropCollectionAsync(conn, databaseKey, collectionName, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private async ValueTask<ListCollectionsOutcome> RunListCollectionsAsync(
        HotConnectionScope scope,
        string databaseKey,
        CancellationToken cancellationToken)
    {
        using (scope)
        {
            var loaded = await LoadCatalogAsync(databaseKey, scope.Connection, transaction: null, cancellationToken).ConfigureAwait(false);
            return loaded switch
            {
                CompiledSchemaCatalog catalog => (IReadOnlyList<CollectionDefinition>)catalog.Schemas.Values.OrderBy(static c => c.Name, StringComparer.Ordinal).ToArray(),
                StorageFailure f => f,
            };
        }
    }

    private async ValueTask<GetCollectionOutcome> RunGetCollectionAsync(
        SqliteConnection conn,
        string databaseKey,
        string collectionName,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var loaded = await LoadCatalogAsync(databaseKey, conn, transaction: null, cancellationToken).ConfigureAwait(false);
            return loaded switch
            {
                CompiledSchemaCatalog catalog when catalog.Schemas.TryGetValue(collectionName, out var def) => def,
                CompiledSchemaCatalog => new CollectionNotFound(collectionName),
                StorageFailure f => f,
            };
        }
    }

    private async ValueTask<CreateCollectionOutcome> RunCreateCollectionAsync(
        SqliteConnection conn,
        string databaseKey,
        CreateCollectionRequest request,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var loaded = await LoadSchemasAsync(conn, transaction: null, cancellationToken).ConfigureAwait(false);
            return loaded switch
            {
                StorageFailure f => f,
                Dictionary<string, CollectionDefinition> existing => await ExecuteCreateCollectionAsync(conn, databaseKey, request, existing, cancellationToken).ConfigureAwait(false),
            };
        }
    }

    private async ValueTask<CreateCollectionOutcome> ExecuteCreateCollectionAsync(
        SqliteConnection conn,
        string databaseKey,
        CreateCollectionRequest request,
        Dictionary<string, CollectionDefinition> existing,
        CancellationToken cancellationToken)
    {
        if (SchemaCompiler.ValidateShape(request) is { } shapeError)
        {
            return new EngineValidationFailure(shapeError.Message);
        }

        if (existing.ContainsKey(request.Name))
        {
            return new CollectionAlreadyExists(request.Name);
        }

        var validated = SchemaCompiler.Validate(request, existing);
        return validated switch
        {
            SchemaValidationError err => new EngineValidationFailure(err.Message),
            CollectionDefinition schema => await CommitCreateCollectionAsync(conn, databaseKey, schema, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<CreateCollectionOutcome> CommitCreateCollectionAsync(
        SqliteConnection conn,
        string databaseKey,
        CollectionDefinition schema,
        CancellationToken cancellationToken)
    {
        var payload = EngineJson.SerializeSchema(schema);
        if (CheckSchemaOpSize(payload) is { } tooLarge)
        {
            return tooLarge;
        }

        var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
        if (!SqliteAdapter.TryBeginImmediate(conn, out var opened, out var refused))
        {
            return refused;
        }

        await using var tx = opened;

        var createHlc = Clock.Next();
        var ddl = await ApplyCreateCollectionDdlAsync(conn, tx, schema, now, createHlc, nodeId, cancellationToken).ConfigureAwait(false);
        if (ddl is int && DefaultIndexMaxRows > 0 && !string.Equals(databaseKey, SystemDatabaseKey, StringComparison.Ordinal))
        {
            ddl = FromWrite(await WriteDefaultIndexesAsync(conn, tx, DefaultIndexes.For(schema), rebuild: false, cancellationToken).ConfigureAwait(false));
        }

        if (MapCreateCollectionError(ddl) is { } ddlErr)
        {
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return ddlErr;
        }

        var commit = await CommitWithOpLogAsync(
            conn,
            tx,
            databaseKey,
            [new PendingOp(OpLogKinds.CollectionCreate, schema.Name, null, payload, createHlc)],
            cancellationToken).ConfigureAwait(false);
        return commit switch
        {
            int => OnCollectionCreated(databaseKey, schema),
            SqliteUniqueViolation => new CollectionAlreadyExists(schema.Name),
            SqliteForeignKeyViolation fk => new EngineValidationFailure(fk.Detail),
            SqliteConstraintViolation c => new EngineValidationFailure(c.Detail),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private CollectionDefinition OnCollectionCreated(string databaseKey, CollectionDefinition schema)
    {
        InvalidateCatalog(databaseKey);
        return schema;
    }

    private async ValueTask<AlterCollectionOutcome> RunAddFieldAsync(
        SqliteConnection conn,
        string databaseKey,
        string collectionName,
        FieldDefinition field,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var loaded = await LoadSchemasAsync(conn, transaction: null, cancellationToken).ConfigureAwait(false);
            return loaded switch
            {
                StorageFailure f => f,
                Dictionary<string, CollectionDefinition> existing => await ExecuteAddFieldAsync(conn, databaseKey, collectionName, field, existing, cancellationToken).ConfigureAwait(false),
            };
        }
    }

    private async ValueTask<AlterCollectionOutcome> ExecuteAddFieldAsync(
        SqliteConnection conn,
        string databaseKey,
        string collectionName,
        FieldDefinition field,
        Dictionary<string, CollectionDefinition> existing,
        CancellationToken cancellationToken)
    {
        if (SchemaCompiler.ValidateFieldShape(field) is { } shapeError)
        {
            return new EngineValidationFailure(shapeError.Message);
        }

        if (!existing.TryGetValue(collectionName, out var schema))
        {
            return new CollectionNotFound(collectionName);
        }
        if (schema.Mode == CollectionMode.Schemaless)
        {
            return new EngineValidationFailure("Cannot add typed fields to a Schemaless collection; create a Schema or Hybrid collection.");
        }
        if (field.Required && field.DefaultValue is null)
        {
            return new EngineValidationFailure("New Required fields on an existing collection must provide a defaultValue.");
        }
        if (field.Type == FieldType.Ref && field.DefaultValue is not null)
        {
            return new EngineValidationFailure("Ref fields added to an existing collection cannot declare a defaultValue.");
        }

        var validated = ValidateAddField(existing, schema, field);
        return validated switch
        {
            SchemaValidationError err => new EngineValidationFailure(err.Message),
            CollectionDefinition updated => await CommitAddFieldAsync(conn, databaseKey, updated, field, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<AlterCollectionOutcome> CommitAddFieldAsync(
        SqliteConnection conn,
        string databaseKey,
        CollectionDefinition updated,
        FieldDefinition field,
        CancellationToken cancellationToken)
    {
        var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
        if (!SqliteAdapter.TryBeginImmediate(conn, out var opened, out var refused))
        {
            return refused;
        }

        await using var tx = opened;
        var ddl = await ApplyAddFieldDdlAsync(conn, tx, updated, field, now, cancellationToken).ConfigureAwait(false);
        return await CommitSchemaChangeAsync(
            conn,
            tx,
            databaseKey,
            updated,
            ddl,
            new PendingOp(OpLogKinds.CollectionAddField, updated.Name, null, EngineJson.SerializeCollectionAddField(new CollectionAddFieldPayload(updated.Name, field))),
            cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<AlterCollectionOutcome> CommitSchemaChangeAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string databaseKey,
        CollectionDefinition updated,
        SchemaDdlOutcome ddl,
        PendingOp op,
        CancellationToken cancellationToken)
    {
        if (MapAlterError(ddl) is { } ddlErr)
        {
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return ddlErr;
        }

        if (CheckSchemaOpSize(op.Payload) is { } tooLarge)
        {
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return tooLarge;
        }

        var commit = await CommitWithOpLogAsync(conn, tx, databaseKey, [op], cancellationToken).ConfigureAwait(false);
        return commit switch
        {
            int => OnCollectionCreated(databaseKey, updated),
            SqliteUniqueViolation u => new UniqueConstraintFailure(u.Detail),
            SqliteForeignKeyViolation fk => new ForeignKeyFailure(fk.Detail),
            SqliteConstraintViolation c => new EngineValidationFailure(c.Detail),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private async ValueTask<AlterCollectionOutcome> RunAddRelationAsync(
        SqliteConnection conn,
        string databaseKey,
        string collectionName,
        RelationDefinition relation,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var loaded = await LoadSchemasAsync(conn, transaction: null, cancellationToken).ConfigureAwait(false);
            return loaded switch
            {
                StorageFailure f => f,
                Dictionary<string, CollectionDefinition> existing => await ExecuteAddRelationAsync(conn, databaseKey, collectionName, relation, existing, cancellationToken).ConfigureAwait(false),
            };
        }
    }

    private async ValueTask<AlterCollectionOutcome> ExecuteAddRelationAsync(
        SqliteConnection conn,
        string databaseKey,
        string collectionName,
        RelationDefinition relation,
        Dictionary<string, CollectionDefinition> existing,
        CancellationToken cancellationToken)
    {
        if (SchemaCompiler.ValidateRelationShape(relation) is { } shapeError)
        {
            return new EngineValidationFailure(shapeError.Message);
        }

        if (!existing.TryGetValue(collectionName, out var schema))
        {
            return new CollectionNotFound(collectionName);
        }
        if (relation.TargetCollection != collectionName && !existing.ContainsKey(relation.TargetCollection))
        {
            return new EngineValidationFailure($"Relation target collection '{relation.TargetCollection}' does not exist.");
        }

        var nextRelations = new List<RelationDefinition>(schema.Relations.Count + 1);
        nextRelations.AddRange(schema.Relations);
        nextRelations.Add(relation);

        var validated = SchemaCompiler.Validate(
            new CreateCollectionRequest(schema.Name, schema.Mode, schema.Fields, schema.Indexes, nextRelations),
            existing);

        return validated switch
        {
            SchemaValidationError err => new EngineValidationFailure(err.Message),
            CollectionDefinition updated => await CommitRelationAsync(conn, databaseKey, updated, relation, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<AlterCollectionOutcome> CommitRelationAsync(
        SqliteConnection conn,
        string databaseKey,
        CollectionDefinition updated,
        RelationDefinition relation,
        CancellationToken cancellationToken)
    {
        var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
        if (!SqliteAdapter.TryBeginImmediate(conn, out var opened, out var refused))
        {
            return refused;
        }

        await using var tx = opened;
        var ddl = await ApplyAddRelationDdlAsync(conn, tx, updated, now, cancellationToken).ConfigureAwait(false);
        return await CommitSchemaChangeAsync(
            conn,
            tx,
            databaseKey,
            updated,
            ddl,
            new PendingOp(OpLogKinds.CollectionAddRelation, updated.Name, null, EngineJson.SerializeCollectionAddRelation(new CollectionAddRelationPayload(updated.Name, relation))),
            cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<AlterCollectionOutcome> RunCreateIndexAsync(
        SqliteConnection conn,
        string databaseKey,
        string collectionName,
        CreateIndexRequest request,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var loaded = await LoadSchemasAsync(conn, transaction: null, cancellationToken).ConfigureAwait(false);
            return loaded switch
            {
                StorageFailure f => f,
                Dictionary<string, CollectionDefinition> existing => await ExecuteCreateIndexAsync(conn, databaseKey, collectionName, request, existing, cancellationToken).ConfigureAwait(false),
            };
        }
    }

    private async ValueTask<AlterCollectionOutcome> ExecuteCreateIndexAsync(
        SqliteConnection conn,
        string databaseKey,
        string collectionName,
        CreateIndexRequest request,
        Dictionary<string, CollectionDefinition> existing,
        CancellationToken cancellationToken)
    {
        if (request is null)
        {
            return new EngineValidationFailure("Index request body is required.");
        }

        if (SchemaCompiler.ValidateIndexShape(new IndexDefinition(request.Name, request.Fields, request.Unique)) is { } shapeError)
        {
            return new EngineValidationFailure(shapeError.Message);
        }

        if (!existing.TryGetValue(collectionName, out var schema))
        {
            return new CollectionNotFound(collectionName);
        }

        var nextIndex = new IndexDefinition(request.Name, request.Fields, request.Unique);
        var nextIndexes = new List<IndexDefinition>(schema.Indexes.Count + 1);
        nextIndexes.AddRange(schema.Indexes);
        nextIndexes.Add(nextIndex);

        var validated = SchemaCompiler.Validate(
            new CreateCollectionRequest(schema.Name, schema.Mode, schema.Fields, nextIndexes, schema.Relations),
            existing);

        return validated switch
        {
            SchemaValidationError err => new EngineValidationFailure(err.Message),
            CollectionDefinition updated => await CommitCreateIndexAsync(conn, databaseKey, updated, nextIndex, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<AlterCollectionOutcome> CommitCreateIndexAsync(
        SqliteConnection conn,
        string databaseKey,
        CollectionDefinition updated,
        IndexDefinition index,
        CancellationToken cancellationToken)
    {
        var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
        if (!SqliteAdapter.TryBeginImmediate(conn, out var opened, out var refused))
        {
            return refused;
        }

        await using var tx = opened;
        var ddl = await ApplyCreateIndexDdlAsync(conn, tx, updated, index, now, cancellationToken).ConfigureAwait(false);
        return await CommitSchemaChangeAsync(
            conn,
            tx,
            databaseKey,
            updated,
            ddl,
            new PendingOp(OpLogKinds.IndexCreate, updated.Name, null, EngineJson.SerializeIndexCreate(new IndexCreatePayload(updated.Name, index))),
            cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<DropIndexOutcome> RunDropIndexAsync(
        SqliteConnection conn,
        string databaseKey,
        string collectionName,
        string indexName,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var loaded = await LoadSchemasAsync(conn, transaction: null, cancellationToken).ConfigureAwait(false);
            return loaded switch
            {
                StorageFailure f => f,
                Dictionary<string, CollectionDefinition> existing => await ExecuteDropIndexAsync(conn, databaseKey, collectionName, indexName, existing, cancellationToken).ConfigureAwait(false),
            };
        }
    }

    private async ValueTask<DropIndexOutcome> ExecuteDropIndexAsync(
        SqliteConnection conn,
        string databaseKey,
        string collectionName,
        string indexName,
        Dictionary<string, CollectionDefinition> existing,
        CancellationToken cancellationToken)
    {
        if (!existing.TryGetValue(collectionName, out var schema))
        {
            return new CollectionNotFound(collectionName);
        }

        var remaining = schema.Indexes.Where(i => i.Name != indexName).ToArray();
        if (remaining.Length == schema.Indexes.Count)
        {
            return new IndexNotFound(collectionName, indexName);
        }

        var updated = schema with { Indexes = remaining };
        var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
        if (!SqliteAdapter.TryBeginImmediate(conn, out var opened, out var refused))
        {
            return refused;
        }

        await using var tx = opened;

        var ddl = await ApplyDropIndexDdlAsync(conn, tx, updated, indexName, now, cancellationToken).ConfigureAwait(false);
        if (MapDropIndexError(ddl) is { } ddlErr)
        {
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return ddlErr;
        }

        var commit = await CommitWithOpLogAsync(
            conn,
            tx,
            databaseKey,
            [new PendingOp(OpLogKinds.IndexDrop, collectionName, null, EngineJson.SerializeIndexDrop(new IndexDropPayload(collectionName, indexName)))],
            cancellationToken).ConfigureAwait(false);
        return commit switch
        {
            int => OnIndexDropped(databaseKey, collectionName, indexName),
            SqliteUniqueViolation u => new StorageFailure(u.Detail),
            SqliteForeignKeyViolation fk => new StorageFailure(fk.Detail),
            SqliteConstraintViolation c => new StorageFailure(c.Detail),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private IndexDeleted OnIndexDropped(string databaseKey, string collectionName, string indexName)
    {
        InvalidateCatalog(databaseKey);
        return new IndexDeleted(collectionName, indexName);
    }

    private async ValueTask<DropCollectionOutcome> RunDropCollectionAsync(
        SqliteConnection conn,
        string databaseKey,
        string collectionName,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var loaded = await LoadSchemasAsync(conn, transaction: null, cancellationToken).ConfigureAwait(false);
            return loaded switch
            {
                StorageFailure f => f,
                Dictionary<string, CollectionDefinition> existing => await ExecuteDropCollectionAsync(conn, databaseKey, collectionName, existing, cancellationToken).ConfigureAwait(false),
            };
        }
    }

    private async ValueTask<DropCollectionOutcome> ExecuteDropCollectionAsync(
        SqliteConnection conn,
        string databaseKey,
        string collectionName,
        Dictionary<string, CollectionDefinition> existing,
        CancellationToken cancellationToken)
    {
        if (!existing.ContainsKey(collectionName))
        {
            return new CollectionNotFound(collectionName);
        }

        if (!SqliteAdapter.TryBeginImmediate(conn, out var opened, out var refused))
        {
            return refused;
        }

        await using var tx = opened;

        var ddl = await ApplyDropCollectionDdlAsync(conn, tx, existing, collectionName, cancellationToken).ConfigureAwait(false);
        if (MapDropCollectionError(ddl) is { } ddlErr)
        {
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return ddlErr;
        }

        var commit = await CommitWithOpLogAsync(
            conn,
            tx,
            databaseKey,
            [new PendingOp(OpLogKinds.CollectionDrop, collectionName, null, EngineJson.SerializeCollectionDrop(new CollectionDropPayload(collectionName)))],
            cancellationToken).ConfigureAwait(false);
        return commit switch
        {
            int => OnCollectionDropped(databaseKey, collectionName),
            SqliteUniqueViolation u => new StorageFailure(u.Detail),
            SqliteForeignKeyViolation fk => new ForeignKeyFailure(fk.Detail),
            SqliteConstraintViolation c => new StorageFailure(c.Detail),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private CollectionDeleted OnCollectionDropped(string databaseKey, string collectionName)
    {
        InvalidateCatalog(databaseKey);
        return new CollectionDeleted(collectionName);
    }

    private static CreateCollectionOutcome? MapCreateCollectionError(SchemaDdlOutcome outcome) => outcome switch
    {
        int => null,
        SchemaValidationError err => new EngineValidationFailure(err.Message),
        SqliteUniqueViolation u => new EngineValidationFailure(u.Detail),
        SqliteForeignKeyViolation fk => new EngineValidationFailure(fk.Detail),
        SqliteConstraintViolation c => new EngineValidationFailure(c.Detail),
        SqliteBusy b => StorageFailure.Busy(b.Detail),
        SqliteStorageFailure f => new StorageFailure(f.Detail),
    };

    private EngineValidationFailure? CheckSchemaOpSize(string payload)
    {
        var bytes = Encoding.UTF8.GetByteCount(payload);
        return bytes > _maxDocumentBytes
            ? new EngineValidationFailure($"Collection definition change would be {bytes} bytes once stored; the maximum is {_maxDocumentBytes} bytes.")
            : null;
    }

    private static AlterCollectionOutcome? MapAlterError(SchemaDdlOutcome outcome) => outcome switch
    {
        int => null,
        SchemaValidationError err => new EngineValidationFailure(err.Message),
        SqliteUniqueViolation u => new UniqueConstraintFailure(u.Detail),
        SqliteForeignKeyViolation fk => new ForeignKeyFailure(fk.Detail),
        SqliteConstraintViolation c => new EngineValidationFailure(c.Detail),
        SqliteBusy b => StorageFailure.Busy(b.Detail),
        SqliteStorageFailure f => new StorageFailure(f.Detail),
    };

    private static DropIndexOutcome? MapDropIndexError(SqliteWriteOutcome outcome) => outcome switch
    {
        int => null,
        SqliteUniqueViolation u => new StorageFailure(u.Detail),
        SqliteForeignKeyViolation fk => new StorageFailure(fk.Detail),
        SqliteConstraintViolation c => new StorageFailure(c.Detail),
        SqliteBusy b => StorageFailure.Busy(b.Detail),
        SqliteStorageFailure f => new StorageFailure(f.Detail),
    };

    private static DropCollectionOutcome? MapDropCollectionError(SqliteWriteOutcome outcome) => outcome switch
    {
        int => null,
        SqliteUniqueViolation u => new StorageFailure(u.Detail),
        SqliteForeignKeyViolation fk => new ForeignKeyFailure(fk.Detail),
        SqliteConstraintViolation c => new StorageFailure(c.Detail),
        SqliteBusy b => StorageFailure.Busy(b.Detail),
        SqliteStorageFailure f => new StorageFailure(f.Detail),
    };
}
