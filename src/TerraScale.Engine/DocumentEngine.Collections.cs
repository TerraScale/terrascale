using Microsoft.Data.Sqlite;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    public async ValueTask<ListCollectionsOutcome> ListCollectionsAsync(
        string databaseKey,
        CancellationToken cancellationToken = default)
    {
        var openOutcome = await OpenAndBootstrapAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            SqliteConnection conn => await RunListCollectionsAsync(conn, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public async ValueTask<GetCollectionOutcome> GetCollectionAsync(
        string databaseKey,
        string collectionName,
        CancellationToken cancellationToken = default)
    {
        var openOutcome = await OpenAndBootstrapAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            SqliteConnection conn => await RunGetCollectionAsync(conn, collectionName, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public async ValueTask<CreateCollectionOutcome> CreateCollectionAsync(
        string databaseKey,
        CreateCollectionRequest request,
        CancellationToken cancellationToken = default)
    {
        var gate = GetGate(databaseKey);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var openOutcome = await OpenAndBootstrapAsync(databaseKey, cancellationToken).ConfigureAwait(false);
            return openOutcome switch
            {
                SqliteConnection conn => await RunCreateCollectionAsync(conn, request, cancellationToken).ConfigureAwait(false),
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
        finally
        {
            gate.Release();
        }
    }

    public async ValueTask<AlterCollectionOutcome> AddFieldAsync(
        string databaseKey,
        string collectionName,
        FieldDefinition field,
        CancellationToken cancellationToken = default)
    {
        var gate = GetGate(databaseKey);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var openOutcome = await OpenAndBootstrapAsync(databaseKey, cancellationToken).ConfigureAwait(false);
            return openOutcome switch
            {
                SqliteConnection conn => await RunAddFieldAsync(conn, collectionName, field, cancellationToken).ConfigureAwait(false),
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
        finally
        {
            gate.Release();
        }
    }

    public async ValueTask<AlterCollectionOutcome> CreateIndexAsync(
        string databaseKey,
        string collectionName,
        CreateIndexRequest request,
        CancellationToken cancellationToken = default)
    {
        var gate = GetGate(databaseKey);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var openOutcome = await OpenAndBootstrapAsync(databaseKey, cancellationToken).ConfigureAwait(false);
            return openOutcome switch
            {
                SqliteConnection conn => await RunCreateIndexAsync(conn, collectionName, request, cancellationToken).ConfigureAwait(false),
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
        finally
        {
            gate.Release();
        }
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

        var gate = GetGate(databaseKey);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var openOutcome = await OpenAndBootstrapAsync(databaseKey, cancellationToken).ConfigureAwait(false);
            return openOutcome switch
            {
                SqliteConnection conn => await RunDropIndexAsync(conn, collectionName, indexName, cancellationToken).ConfigureAwait(false),
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
        finally
        {
            gate.Release();
        }
    }

    public async ValueTask<DropCollectionOutcome> DropCollectionAsync(
        string databaseKey,
        string collectionName,
        CancellationToken cancellationToken = default)
    {
        var gate = GetGate(databaseKey);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var openOutcome = await OpenAndBootstrapAsync(databaseKey, cancellationToken).ConfigureAwait(false);
            return openOutcome switch
            {
                SqliteConnection conn => await RunDropCollectionAsync(conn, collectionName, cancellationToken).ConfigureAwait(false),
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
        finally
        {
            gate.Release();
        }
    }

    private static async ValueTask<ListCollectionsOutcome> RunListCollectionsAsync(
        SqliteConnection conn,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var loaded = await LoadSchemasAsync(conn, transaction: null, cancellationToken).ConfigureAwait(false);
            return loaded switch
            {
                Dictionary<string, CollectionDefinition> map => (IReadOnlyList<CollectionDefinition>)map.Values.OrderBy(static c => c.Name, StringComparer.Ordinal).ToArray(),
                StorageFailure f => f,
            };
        }
    }

    private static async ValueTask<GetCollectionOutcome> RunGetCollectionAsync(
        SqliteConnection conn,
        string collectionName,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var loaded = await LoadSchemasAsync(conn, transaction: null, cancellationToken).ConfigureAwait(false);
            return loaded switch
            {
                Dictionary<string, CollectionDefinition> map when map.TryGetValue(collectionName, out var def) => def,
                Dictionary<string, CollectionDefinition> => new CollectionNotFound(collectionName),
                StorageFailure f => f,
            };
        }
    }

    private async ValueTask<CreateCollectionOutcome> RunCreateCollectionAsync(
        SqliteConnection conn,
        CreateCollectionRequest request,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var loaded = await LoadSchemasAsync(conn, transaction: null, cancellationToken).ConfigureAwait(false);
            return loaded switch
            {
                StorageFailure f => f,
                Dictionary<string, CollectionDefinition> existing => await ExecuteCreateCollectionAsync(conn, request, existing, cancellationToken).ConfigureAwait(false),
            };
        }
    }

    private async ValueTask<CreateCollectionOutcome> ExecuteCreateCollectionAsync(
        SqliteConnection conn,
        CreateCollectionRequest request,
        Dictionary<string, CollectionDefinition> existing,
        CancellationToken cancellationToken)
    {
        if (existing.ContainsKey(request.Name))
        {
            return new CollectionAlreadyExists(request.Name);
        }

        var validated = SchemaCompiler.Validate(request, existing);
        return validated switch
        {
            SchemaValidationError err => new EngineValidationFailure(err.Message),
            CollectionDefinition schema => await CommitCreateCollectionAsync(conn, schema, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<CreateCollectionOutcome> CommitCreateCollectionAsync(
        SqliteConnection conn,
        CollectionDefinition schema,
        CancellationToken cancellationToken)
    {
        var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
        await using var tx = conn.BeginTransaction();

        var createTable = await SqliteAdapter.ExecuteAsync(conn, tx, SchemaCompiler.BuildCreateTableSql(schema), [], cancellationToken).ConfigureAwait(false);
        var tableErr = MapCreateCollectionError(createTable);
        if (tableErr is { } err1)
        {
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return err1;
        }

        var createFts = await SqliteAdapter.ExecuteAsync(conn, tx, SchemaCompiler.BuildCreateFtsSql(schema.Name), [], cancellationToken).ConfigureAwait(false);
        var ftsErr = MapCreateCollectionError(createFts);
        if (ftsErr is { } err2)
        {
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return err2;
        }

        for (var i = 0; i < schema.Indexes.Count; i++)
        {
            var createIdx = await SqliteAdapter.ExecuteAsync(conn, tx, SchemaCompiler.BuildCreateIndexSql(schema, schema.Indexes[i]), [], cancellationToken).ConfigureAwait(false);
            var idxErr = MapCreateCollectionError(createIdx);
            if (idxErr is { } err3)
            {
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                return err3;
            }
        }

        var json = EngineJson.SerializeSchema(schema);
        var insertMeta = await SqliteAdapter.ExecuteAsync(
            conn,
            tx,
            "INSERT INTO _ts_collections (name, definition, created_at, updated_at) VALUES (@name, @def, @now, @now);",
            [("@name", schema.Name), ("@def", json), ("@now", now)],
            cancellationToken).ConfigureAwait(false);
        var metaErr = MapCreateCollectionError(insertMeta);
        if (metaErr is { } err4)
        {
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return err4;
        }

        var commit = await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false);
        return commit switch
        {
            int => schema,
            SqliteUniqueViolation => new CollectionAlreadyExists(schema.Name),
            SqliteForeignKeyViolation fk => new EngineValidationFailure(fk.Detail),
            SqliteConstraintViolation c => new EngineValidationFailure(c.Detail),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private async ValueTask<AlterCollectionOutcome> RunAddFieldAsync(
        SqliteConnection conn,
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
                Dictionary<string, CollectionDefinition> existing => await ExecuteAddFieldAsync(conn, collectionName, field, existing, cancellationToken).ConfigureAwait(false),
            };
        }
    }

    private async ValueTask<AlterCollectionOutcome> ExecuteAddFieldAsync(
        SqliteConnection conn,
        string collectionName,
        FieldDefinition field,
        Dictionary<string, CollectionDefinition> existing,
        CancellationToken cancellationToken)
    {
        if (!existing.TryGetValue(collectionName, out var schema))
        {
            return new CollectionNotFound(collectionName);
        }
        if (schema.Mode == CollectionMode.Schemaless)
        {
            return new EngineValidationFailure("Cannot add typed SQL columns to a Schemaless collection; create a Schema or Hybrid collection.");
        }
        if (field.Required && field.DefaultValue is null)
        {
            return new EngineValidationFailure("New Required fields on an existing collection must provide a defaultValue.");
        }

        var nextFields = new List<FieldDefinition>(schema.Fields.Count + 1);
        nextFields.AddRange(schema.Fields);
        nextFields.Add(field);

        var validated = SchemaCompiler.Validate(
            new CreateCollectionRequest(schema.Name, schema.Mode, nextFields, schema.Indexes, schema.Relations),
            existing);

        return validated switch
        {
            SchemaValidationError err => new EngineValidationFailure(err.Message),
            CollectionDefinition updated => await CommitAddFieldAsync(conn, updated, field, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<AlterCollectionOutcome> CommitAddFieldAsync(
        SqliteConnection conn,
        CollectionDefinition updated,
        FieldDefinition field,
        CancellationToken cancellationToken)
    {
        var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
        await using var tx = conn.BeginTransaction();

        var alter = await SqliteAdapter.ExecuteAsync(conn, tx, SchemaCompiler.BuildAddColumnSql(updated.Name, field), [], cancellationToken).ConfigureAwait(false);
        var alterErr = MapAlterError(alter);
        if (alterErr is { } err1)
        {
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return err1;
        }

        var updateMeta = await SqliteAdapter.ExecuteAsync(
            conn,
            tx,
            "UPDATE _ts_collections SET definition = @def, updated_at = @now WHERE name = @name;",
            [("@name", updated.Name), ("@def", EngineJson.SerializeSchema(updated)), ("@now", now)],
            cancellationToken).ConfigureAwait(false);
        var metaErr = MapAlterError(updateMeta);
        if (metaErr is { } err2)
        {
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return err2;
        }

        var commit = await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false);
        return commit switch
        {
            int => updated,
            SqliteUniqueViolation u => new UniqueConstraintFailure(u.Detail),
            SqliteForeignKeyViolation fk => new ForeignKeyFailure(fk.Detail),
            SqliteConstraintViolation c => new EngineValidationFailure(c.Detail),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private async ValueTask<AlterCollectionOutcome> RunCreateIndexAsync(
        SqliteConnection conn,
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
                Dictionary<string, CollectionDefinition> existing => await ExecuteCreateIndexAsync(conn, collectionName, request, existing, cancellationToken).ConfigureAwait(false),
            };
        }
    }

    private async ValueTask<AlterCollectionOutcome> ExecuteCreateIndexAsync(
        SqliteConnection conn,
        string collectionName,
        CreateIndexRequest request,
        Dictionary<string, CollectionDefinition> existing,
        CancellationToken cancellationToken)
    {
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
            CollectionDefinition updated => await CommitCreateIndexAsync(conn, updated, nextIndex, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<AlterCollectionOutcome> CommitCreateIndexAsync(
        SqliteConnection conn,
        CollectionDefinition updated,
        IndexDefinition index,
        CancellationToken cancellationToken)
    {
        var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
        await using var tx = conn.BeginTransaction();

        var createIdx = await SqliteAdapter.ExecuteAsync(conn, tx, SchemaCompiler.BuildCreateIndexSql(updated, index), [], cancellationToken).ConfigureAwait(false);
        var idxErr = MapAlterError(createIdx);
        if (idxErr is { } err1)
        {
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return err1;
        }

        var updateMeta = await SqliteAdapter.ExecuteAsync(
            conn,
            tx,
            "UPDATE _ts_collections SET definition = @def, updated_at = @now WHERE name = @name;",
            [("@name", updated.Name), ("@def", EngineJson.SerializeSchema(updated)), ("@now", now)],
            cancellationToken).ConfigureAwait(false);
        var metaErr = MapAlterError(updateMeta);
        if (metaErr is { } err2)
        {
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return err2;
        }

        var commit = await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false);
        return commit switch
        {
            int => updated,
            SqliteUniqueViolation u => new UniqueConstraintFailure(u.Detail),
            SqliteForeignKeyViolation fk => new ForeignKeyFailure(fk.Detail),
            SqliteConstraintViolation c => new EngineValidationFailure(c.Detail),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private async ValueTask<DropIndexOutcome> RunDropIndexAsync(
        SqliteConnection conn,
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
                Dictionary<string, CollectionDefinition> existing => await ExecuteDropIndexAsync(conn, collectionName, indexName, existing, cancellationToken).ConfigureAwait(false),
            };
        }
    }

    private async ValueTask<DropIndexOutcome> ExecuteDropIndexAsync(
        SqliteConnection conn,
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
            return new EngineValidationFailure($"Index '{indexName}' does not exist on collection '{collectionName}'.");
        }

        var updated = schema with { Indexes = remaining };
        var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
        await using var tx = conn.BeginTransaction();

        var drop = await SqliteAdapter.ExecuteAsync(conn, tx, SchemaCompiler.BuildDropIndexSql(collectionName, indexName), [], cancellationToken).ConfigureAwait(false);
        if (drop is not int)
        {
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return new StorageFailure("Failed to drop index.");
        }

        var updateMeta = await SqliteAdapter.ExecuteAsync(
            conn,
            tx,
            "UPDATE _ts_collections SET definition = @def, updated_at = @now WHERE name = @name;",
            [("@name", updated.Name), ("@def", EngineJson.SerializeSchema(updated)), ("@now", now)],
            cancellationToken).ConfigureAwait(false);
        if (updateMeta is not int)
        {
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return new StorageFailure("Failed to update collection schema.");
        }

        var commit = await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false);
        return commit switch
        {
            int => new IndexDeleted(collectionName, indexName),
            SqliteUniqueViolation u => new StorageFailure(u.Detail),
            SqliteForeignKeyViolation fk => new StorageFailure(fk.Detail),
            SqliteConstraintViolation c => new StorageFailure(c.Detail),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<DropCollectionOutcome> RunDropCollectionAsync(
        SqliteConnection conn,
        string collectionName,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var loaded = await LoadSchemasAsync(conn, transaction: null, cancellationToken).ConfigureAwait(false);
            return loaded switch
            {
                StorageFailure f => f,
                Dictionary<string, CollectionDefinition> existing => await ExecuteDropCollectionAsync(conn, collectionName, existing, cancellationToken).ConfigureAwait(false),
            };
        }
    }

    private static async ValueTask<DropCollectionOutcome> ExecuteDropCollectionAsync(
        SqliteConnection conn,
        string collectionName,
        Dictionary<string, CollectionDefinition> existing,
        CancellationToken cancellationToken)
    {
        if (!existing.ContainsKey(collectionName))
        {
            return new CollectionNotFound(collectionName);
        }

        await using var tx = conn.BeginTransaction();

        var dropTable = await SqliteAdapter.ExecuteAsync(conn, tx, SchemaCompiler.BuildDropTableSql(collectionName), [], cancellationToken).ConfigureAwait(false);
        if (dropTable is SqliteForeignKeyViolation fk)
        {
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return new ForeignKeyFailure(fk.Detail);
        }
        if (dropTable is not int)
        {
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return new StorageFailure("Failed to drop collection table.");
        }

        var dropFts = await SqliteAdapter.ExecuteAsync(conn, tx, SchemaCompiler.BuildDropFtsSql(collectionName), [], cancellationToken).ConfigureAwait(false);
        if (dropFts is not int)
        {
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return new StorageFailure("Failed to drop search index.");
        }

        var delMeta = await SqliteAdapter.ExecuteAsync(
            conn,
            tx,
            "DELETE FROM _ts_collections WHERE name = @name;",
            [("@name", collectionName)],
            cancellationToken).ConfigureAwait(false);
        if (delMeta is not int)
        {
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return new StorageFailure("Failed to remove collection metadata.");
        }

        var commit = await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false);
        return commit switch
        {
            int => new CollectionDeleted(collectionName),
            SqliteUniqueViolation u => new StorageFailure(u.Detail),
            SqliteForeignKeyViolation fk2 => new ForeignKeyFailure(fk2.Detail),
            SqliteConstraintViolation c => new StorageFailure(c.Detail),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static CreateCollectionOutcome? MapCreateCollectionError(SqliteWriteOutcome outcome) => outcome switch
    {
        int => null,
        SqliteUniqueViolation u => new EngineValidationFailure(u.Detail),
        SqliteForeignKeyViolation fk => new EngineValidationFailure(fk.Detail),
        SqliteConstraintViolation c => new EngineValidationFailure(c.Detail),
        SqliteBusy b => new StorageFailure(b.Detail),
        SqliteStorageFailure f => new StorageFailure(f.Detail),
    };

    private static AlterCollectionOutcome? MapAlterError(SqliteWriteOutcome outcome) => outcome switch
    {
        int => null,
        SqliteUniqueViolation u => new UniqueConstraintFailure(u.Detail),
        SqliteForeignKeyViolation fk => new ForeignKeyFailure(fk.Detail),
        SqliteConstraintViolation c => new EngineValidationFailure(c.Detail),
        SqliteBusy b => new StorageFailure(b.Detail),
        SqliteStorageFailure f => new StorageFailure(f.Detail),
    };
}
