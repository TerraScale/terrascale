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

    public async ValueTask<AlterCollectionOutcome> AddRelationAsync(
        string databaseKey,
        string collectionName,
        RelationDefinition relation,
        CancellationToken cancellationToken = default)
    {
        var gate = GetGate(databaseKey);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var openOutcome = await OpenAndBootstrapAsync(databaseKey, cancellationToken).ConfigureAwait(false);
            return openOutcome switch
            {
                SqliteConnection conn => await RunAddRelationAsync(conn, collectionName, relation, cancellationToken).ConfigureAwait(false),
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

    private readonly union CollectionDdlOutcome(IReadOnlyList<string>, SchemaValidationError);

    private static CollectionDdlOutcome BuildCollectionDdl(CollectionDefinition schema)
    {
        var statements = new List<string>(schema.Indexes.Count + 2);
        var tableError = SchemaCompiler.BuildCreateTableSql(schema) switch
        {
            DdlSql ddl => AddStatement(statements, ddl.Sql),
            SchemaValidationError err => err,
        };
        if (tableError is { } failedTable)
        {
            return failedTable;
        }

        statements.Add(SchemaCompiler.BuildCreateFtsSql(schema.Name));

        for (var i = 0; i < schema.Indexes.Count; i++)
        {
            var indexError = SchemaCompiler.BuildCreateIndexSql(schema, schema.Indexes[i]) switch
            {
                DdlSql ddl => AddStatement(statements, ddl.Sql),
                SchemaValidationError err => err,
            };
            if (indexError is { } failedIndex)
            {
                return failedIndex;
            }
        }

        return statements;
    }

    private static SchemaValidationError? AddStatement(List<string> statements, string sql)
    {
        statements.Add(sql);
        return null;
    }

    private async ValueTask<CreateCollectionOutcome> CommitCreateCollectionAsync(
        SqliteConnection conn,
        CollectionDefinition schema,
        CancellationToken cancellationToken)
    {
        var ddlOutcome = BuildCollectionDdl(schema);
        return ddlOutcome switch
        {
            SchemaValidationError err => new EngineValidationFailure(err.Message),
            IReadOnlyList<string> statements => await CommitCreateCollectionStatementsAsync(conn, schema, statements, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<CreateCollectionOutcome> CommitCreateCollectionStatementsAsync(
        SqliteConnection conn,
        CollectionDefinition schema,
        IReadOnlyList<string> statements,
        CancellationToken cancellationToken)
    {
        var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
        await using var tx = conn.BeginTransaction();

        for (var i = 0; i < statements.Count; i++)
        {
            var executed = await SqliteAdapter.ExecuteAsync(conn, tx, statements[i], [], cancellationToken).ConfigureAwait(false);
            if (MapCreateCollectionError(executed) is { } ddlErr)
            {
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                return ddlErr;
            }
        }

        var json = EngineJson.SerializeSchema(schema);
        var insertMeta = await SqliteAdapter.ExecuteAsync(
            conn,
            tx,
            "INSERT INTO _ts_collections (name, definition, created_at, updated_at) VALUES (@name, @def, @now, @now);",
            [("@name", schema.Name), ("@def", json), ("@now", now)],
            cancellationToken).ConfigureAwait(false);
        if (MapCreateCollectionError(insertMeta) is { } metaErr)
        {
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return metaErr;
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
        if (field.Type == FieldType.Ref && field.DefaultValue is not null)
        {
            return new EngineValidationFailure("Ref fields added to an existing collection cannot declare a defaultValue.");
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
        var alterOutcome = SchemaCompiler.BuildAddColumnSql(updated.Name, field);
        return alterOutcome switch
        {
            SchemaValidationError err => new EngineValidationFailure(err.Message),
            DdlSql alter => await CommitAddFieldStatementsAsync(conn, updated, field, alter.Sql, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<AlterCollectionOutcome> CommitAddFieldStatementsAsync(
        SqliteConnection conn,
        CollectionDefinition updated,
        FieldDefinition field,
        string alterSql,
        CancellationToken cancellationToken)
    {
        var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
        await using var tx = conn.BeginTransaction();

        var alter = await SqliteAdapter.ExecuteAsync(conn, tx, alterSql, [], cancellationToken).ConfigureAwait(false);
        if (MapAlterError(alter) is { } alterErr)
        {
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return alterErr;
        }

        if (updated.Mode == CollectionMode.Hybrid)
        {
            var backfill = await BackfillHybridFieldAsync(conn, tx, updated.Name, field, cancellationToken).ConfigureAwait(false);
            if (backfill is { } backfillErr)
            {
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                return backfillErr;
            }
        }

        if (field.Unique)
        {
            var uniqueIndex = await SqliteAdapter.ExecuteAsync(conn, tx, SchemaCompiler.BuildUniqueFieldIndexSql(updated.Name, field), [], cancellationToken).ConfigureAwait(false);
            if (MapAlterError(uniqueIndex) is { } uniqueErr)
            {
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                return uniqueErr;
            }
        }

        return await CommitSchemaMetaAsync(conn, tx, updated, now, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<AlterCollectionOutcome?> BackfillHybridFieldAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string collectionName,
        FieldDefinition field,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<(string Name, object? Value)> pathParam = [("@path", $"$.{field.Name}")];
        var typeCheck = await SqliteAdapter.ScalarAsync(
            conn,
            tx,
            SchemaCompiler.BuildHybridBackfillTypeCheckSql(collectionName, field),
            pathParam,
            cancellationToken).ConfigureAwait(false);

        return typeCheck switch
        {
            SqliteScalarValue sv when ToInt64(sv.Value) > 0 => (AlterCollectionOutcome?)new EngineValidationFailure(
                $"{ToInt64(sv.Value)} existing document(s) store '{field.Name}' with a value incompatible with type {field.Type}."),
            SqliteScalarValue => MapAlterError(await SqliteAdapter.ExecuteAsync(
                conn,
                tx,
                SchemaCompiler.BuildHybridBackfillSql(collectionName, field),
                pathParam,
                cancellationToken).ConfigureAwait(false)),
            SqliteUniqueViolation u => new UniqueConstraintFailure(u.Detail),
            SqliteForeignKeyViolation fk => new ForeignKeyFailure(fk.Detail),
            SqliteConstraintViolation c => new EngineValidationFailure(c.Detail),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<AlterCollectionOutcome> CommitSchemaMetaAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition updated,
        string now,
        CancellationToken cancellationToken)
    {
        var updateMeta = await SqliteAdapter.ExecuteAsync(
            conn,
            tx,
            "UPDATE _ts_collections SET definition = @def, updated_at = @now WHERE name = @name;",
            [("@name", updated.Name), ("@def", EngineJson.SerializeSchema(updated)), ("@now", now)],
            cancellationToken).ConfigureAwait(false);
        if (MapAlterError(updateMeta) is { } metaErr)
        {
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return metaErr;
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

    private async ValueTask<AlterCollectionOutcome> RunAddRelationAsync(
        SqliteConnection conn,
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
                Dictionary<string, CollectionDefinition> existing => await ExecuteAddRelationAsync(conn, collectionName, relation, existing, cancellationToken).ConfigureAwait(false),
            };
        }
    }

    private async ValueTask<AlterCollectionOutcome> ExecuteAddRelationAsync(
        SqliteConnection conn,
        string collectionName,
        RelationDefinition relation,
        Dictionary<string, CollectionDefinition> existing,
        CancellationToken cancellationToken)
    {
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
            CollectionDefinition updated => await CommitRelationAsync(conn, updated, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<AlterCollectionOutcome> CommitRelationAsync(
        SqliteConnection conn,
        CollectionDefinition updated,
        CancellationToken cancellationToken)
    {
        var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
        await using var tx = conn.BeginTransaction();
        return await CommitSchemaMetaAsync(conn, tx, updated, now, cancellationToken).ConfigureAwait(false);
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
        var indexOutcome = SchemaCompiler.BuildCreateIndexSql(updated, index);
        return indexOutcome switch
        {
            SchemaValidationError err => new EngineValidationFailure(err.Message),
            DdlSql ddl => await CommitCreateIndexStatementAsync(conn, updated, ddl.Sql, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<AlterCollectionOutcome> CommitCreateIndexStatementAsync(
        SqliteConnection conn,
        CollectionDefinition updated,
        string indexSql,
        CancellationToken cancellationToken)
    {
        var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
        await using var tx = conn.BeginTransaction();

        var createIdx = await SqliteAdapter.ExecuteAsync(conn, tx, indexSql, [], cancellationToken).ConfigureAwait(false);
        if (MapAlterError(createIdx) is { } idxErr)
        {
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return idxErr;
        }

        return await CommitSchemaMetaAsync(conn, tx, updated, now, cancellationToken).ConfigureAwait(false);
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

        foreach (var other in existing.Values)
        {
            if (other.Name == collectionName)
            {
                continue;
            }
            for (var i = 0; i < other.Fields.Count; i++)
            {
                var field = other.Fields[i];
                if (field.Type == FieldType.Ref && field.RefCollection == collectionName)
                {
                    return new ForeignKeyFailure($"Collection '{collectionName}' is referenced by '{other.Name}.{field.Name}'; remove that reference before dropping it.");
                }
            }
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
