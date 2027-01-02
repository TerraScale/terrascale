using Microsoft.Data.Sqlite;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    internal readonly union SchemaDdlOutcome(
        int,
        SchemaValidationError,
        SqliteUniqueViolation,
        SqliteForeignKeyViolation,
        SqliteConstraintViolation,
        SqliteBusy,
        SqliteStorageFailure);

    internal readonly union CollectionDdlOutcome(IReadOnlyList<string>, SchemaValidationError);

    internal static CollectionDdlOutcome BuildCollectionDdl(CollectionDefinition schema)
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

        if (FtsIndex.HasSearchableFields(schema))
        {
            statements.Add(SchemaCompiler.BuildCreateFtsSql(schema.Name));
        }
        if (AddIndexStatements(statements, schema, schema.Indexes) is { } failedIndex)
        {
            return failedIndex;
        }

        return statements;
    }

    private static SchemaValidationError? AddIndexStatements(List<string> statements, CollectionDefinition schema, IReadOnlyList<IndexDefinition> indexes)
    {
        for (var i = 0; i < indexes.Count; i++)
        {
            var indexError = SchemaCompiler.BuildCreateIndexSql(schema, indexes[i]) switch
            {
                DdlSql ddl => AddStatement(statements, ddl.Sql),
                SchemaValidationError err => err,
            };
            if (indexError is { } failedIndex)
            {
                return failedIndex;
            }
        }

        return null;
    }

    private static SchemaValidationError? AddStatement(List<string> statements, string sql)
    {
        statements.Add(sql);
        return null;
    }

    internal static async ValueTask<SchemaDdlOutcome> ApplyCreateCollectionDdlAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        string now,
        long hlc,
        string origin,
        CancellationToken cancellationToken)
    {
        var ddl = BuildCollectionDdl(schema);
        return ddl switch
        {
            SchemaValidationError err => err,
            IReadOnlyList<string> statements => FromWrite(await RunWriteStepsAsync(
                [
                    .. statements.Select(sql => (Func<ValueTask<SqliteWriteOutcome>>)(() => SqliteAdapter.ExecuteAsync(conn, tx, sql, [], cancellationToken))),
                    () => SqliteAdapter.ExecuteAsync(
                        conn,
                        tx,
                        "INSERT INTO _ts_collections (name, definition, created_at, updated_at, hlc, origin_node) VALUES (@name, @def, @now, @now, @hlc, @origin);",
                        [("@name", schema.Name), ("@def", EngineJson.SerializeSchema(schema)), ("@now", now), ("@hlc", hlc), ("@origin", origin)],
                        cancellationToken),
                ],
                0).ConfigureAwait(false)),
        };
    }

    internal static async ValueTask<SchemaDdlOutcome> ApplyCreateCollectionTableAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        string now,
        long hlc,
        string origin,
        CancellationToken cancellationToken)
    {
        var statements = new List<string>(1);
        var tableError = SchemaCompiler.BuildCreateTableSql(schema) switch
        {
            DdlSql ddl => AddStatement(statements, ddl.Sql),
            SchemaValidationError err => err,
        };
        if (tableError is { } failedTable)
        {
            return failedTable;
        }

        return FromWrite(await RunWriteStepsAsync(
            [
                () => SqliteAdapter.ExecuteAsync(conn, tx, statements[0], [], cancellationToken),
                () => SqliteAdapter.ExecuteAsync(
                    conn,
                    tx,
                    "INSERT INTO _ts_collections (name, definition, created_at, updated_at, hlc, origin_node) VALUES (@name, @def, @now, @now, @hlc, @origin);",
                    [("@name", schema.Name), ("@def", EngineJson.SerializeSchema(schema)), ("@now", now), ("@hlc", hlc), ("@origin", origin)],
                    cancellationToken),
            ],
            0).ConfigureAwait(false));
    }

    internal static async ValueTask<SchemaDdlOutcome> ApplyCreateCollectionIndexesAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition schema,
        CancellationToken cancellationToken)
    {
        var statements = new List<string>(schema.Indexes.Count);
        if (AddIndexStatements(statements, schema, schema.Indexes) is { } failedIndex)
        {
            return failedIndex;
        }

        if (statements.Count == 0)
        {
            return 0;
        }

        return FromWrite(await RunWriteStepsAsync(
            [.. statements.Select(sql => (Func<ValueTask<SqliteWriteOutcome>>)(() => SqliteAdapter.ExecuteAsync(conn, tx, sql, [], cancellationToken)))],
            0).ConfigureAwait(false));
    }

    internal static async ValueTask<SchemaDdlOutcome> ApplyCreateCollectionFtsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string collectionName,
        CancellationToken cancellationToken)
    {
        var defRead = await SqliteAdapter.ScalarAsync(
            conn,
            tx,
            "SELECT definition FROM _ts_collections WHERE name = @name LIMIT 1;",
            [("@name", collectionName)],
            cancellationToken).ConfigureAwait(false);
        switch (defRead)
        {
            case SqliteScalarValue { Value: string json }
                when EngineJson.ParseSchema(json) is CollectionDefinition schema && !FtsIndex.HasSearchableFields(schema):
                return 0;
            case SqliteScalarValue:
                break;
            case SqliteUniqueViolation u:
                return u;
            case SqliteForeignKeyViolation fk:
                return fk;
            case SqliteConstraintViolation c:
                return c;
            case SqliteBusy b:
                return b;
            case SqliteStorageFailure f:
                return f;
        }

        return FromWrite(await SqliteAdapter.ExecuteAsync(conn, tx, SchemaCompiler.BuildCreateFtsSql(collectionName), [], cancellationToken).ConfigureAwait(false));
    }

    internal static async ValueTask<SchemaDdlOutcome> ApplyAddFieldDdlAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition updated,
        FieldDefinition field,
        string now,
        CancellationToken cancellationToken)
    {
        var alterOutcome = SchemaCompiler.BuildAddColumnSql(updated.Name, field);
        return alterOutcome switch
        {
            SchemaValidationError err => err,
            DdlSql alter => await ApplyAddFieldStatementsAsync(conn, tx, updated, field, alter.Sql, now, cancellationToken).ConfigureAwait(false),
        };
    }

    private static async ValueTask<SchemaDdlOutcome> ApplyAddFieldStatementsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition updated,
        FieldDefinition field,
        string alterSql,
        string now,
        CancellationToken cancellationToken)
    {
        var altered = await SqliteAdapter.ExecuteAsync(conn, tx, alterSql, [], cancellationToken).ConfigureAwait(false);
        return altered switch
        {
            int => await BackfillAndFinishAddFieldAsync(conn, tx, updated, field, now, cancellationToken).ConfigureAwait(false),
            SqliteUniqueViolation u => u,
            SqliteForeignKeyViolation fk => fk,
            SqliteConstraintViolation c => c,
            SqliteBusy b => b,
            SqliteStorageFailure f => f,
        };
    }

    private static async ValueTask<SchemaDdlOutcome> BackfillAndFinishAddFieldAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition updated,
        FieldDefinition field,
        string now,
        CancellationToken cancellationToken)
    {
        var promoted = updated.Mode == CollectionMode.Hybrid
            ? updated.Indexes.Where(index => index.Fields.Any(path => string.Equals(path.Split('.')[0], field.Name, StringComparison.Ordinal))).ToArray()
            : [];
        var rebuilt = new List<string>(promoted.Length);
        if (AddIndexStatements(rebuilt, updated, promoted) is { } rebuildError)
        {
            return rebuildError;
        }

        var dropped = await RunWriteStepsAsync(
            [.. promoted.Select(index => (Func<ValueTask<SqliteWriteOutcome>>)(() => SqliteAdapter.ExecuteAsync(conn, tx, SchemaCompiler.BuildDropIndexSql(updated.Name, index.Name), [], cancellationToken)))],
            0).ConfigureAwait(false);
        return dropped switch
        {
            int => await BackfillAndRebuildAsync(conn, tx, updated, field, rebuilt, now, cancellationToken).ConfigureAwait(false),
            SqliteUniqueViolation u => u,
            SqliteForeignKeyViolation fk => fk,
            SqliteConstraintViolation c => c,
            SqliteBusy b => b,
            SqliteStorageFailure f => f,
        };
    }

    private static async ValueTask<SchemaDdlOutcome> BackfillAndRebuildAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition updated,
        FieldDefinition field,
        IReadOnlyList<string> rebuilt,
        string now,
        CancellationToken cancellationToken)
    {
        var backfilled = updated.Mode == CollectionMode.Hybrid
            ? await BackfillHybridFieldAsync(conn, tx, updated.Name, field, cancellationToken).ConfigureAwait(false)
            : 0;
        var reindex = updated.Mode == CollectionMode.Hybrid || field.Searchable;
        return backfilled switch
        {
            int => FromWrite(await RunWriteStepsAsync(
                [
                    .. rebuilt.Select(sql => (Func<ValueTask<SqliteWriteOutcome>>)(() => SqliteAdapter.ExecuteAsync(conn, tx, sql, [], cancellationToken))),
                    .. field.Unique
                        ? new Func<ValueTask<SqliteWriteOutcome>>[] { () => SqliteAdapter.ExecuteAsync(conn, tx, SchemaCompiler.BuildUniqueFieldIndexSql(updated.Name, field), [], cancellationToken) }
                        : [],
                    () => UpdateCollectionMetaAsync(conn, tx, updated, now, cancellationToken),
                    .. reindex
                        ? new Func<ValueTask<SqliteWriteOutcome>>[]
                        {
                            () => SqliteAdapter.ExecuteAsync(conn, tx, SchemaCompiler.BuildCreateFtsSql(updated.Name), [], cancellationToken),
                            () => FtsIndex.ReindexAsync(conn, tx, updated, cancellationToken),
                        }
                        : [],
                ],
                0).ConfigureAwait(false)),
            SchemaValidationError err => err,
            SqliteUniqueViolation u => u,
            SqliteForeignKeyViolation fk => fk,
            SqliteConstraintViolation c => c,
            SqliteBusy b => b,
            SqliteStorageFailure f => f,
        };
    }

    private static async ValueTask<SchemaDdlOutcome> BackfillHybridFieldAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string collectionName,
        FieldDefinition field,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<(string Name, object? Value)> pathParam = [("@path", $"$.{field.Name}")];
        if (field.Type is FieldType.Text or FieldType.Ref)
        {
            var table = Identifiers.Quote(Identifiers.CollectionTable(collectionName));
            var nulCheck = await SqliteAdapter.ScalarAsync(
                conn,
                tx,
                $"SELECT EXISTS (SELECT 1 FROM {table} WHERE json_type(_extra, @path) = 'text' AND instr(CAST(json_extract(_extra, @path) AS BLOB), X'00') > 0);",
                pathParam,
                cancellationToken).ConfigureAwait(false);
            switch (nulCheck)
            {
                case SqliteScalarValue sv when ToInt64(sv.Value) > 0:
                    return new SchemaValidationError($"Existing document(s) store '{field.Name}' with a NUL character (U+0000); typed text fields cannot store it.");
                case SqliteScalarValue:
                    break;
                case SqliteUniqueViolation u:
                    return u;
                case SqliteForeignKeyViolation fk:
                    return fk;
                case SqliteConstraintViolation c:
                    return c;
                case SqliteBusy b:
                    return b;
                case SqliteStorageFailure f:
                    return f;
            }
        }

        var typeCheck = await SqliteAdapter.ScalarAsync(
            conn,
            tx,
            SchemaCompiler.BuildHybridBackfillTypeCheckSql(collectionName, field),
            pathParam,
            cancellationToken).ConfigureAwait(false);

        return typeCheck switch
        {
            SqliteScalarValue sv when ToInt64(sv.Value) > 0 => new SchemaValidationError(
                $"{ToInt64(sv.Value)} existing document(s) store '{field.Name}' with a value incompatible with type {field.Type}."),
            SqliteScalarValue when field.Type == FieldType.DateTime
                && await NormalizeHybridDateTimesAsync(conn, tx, collectionName, field, cancellationToken).ConfigureAwait(false) is { } normalizeFailure => normalizeFailure,
            SqliteScalarValue => FromWrite(await SqliteAdapter.ExecuteAsync(
                conn,
                tx,
                SchemaCompiler.BuildHybridBackfillSql(collectionName, field),
                pathParam,
                cancellationToken).ConfigureAwait(false)),
            SqliteUniqueViolation u => u,
            SqliteForeignKeyViolation fk => fk,
            SqliteConstraintViolation c => c,
            SqliteBusy b => b,
            SqliteStorageFailure f => f,
        };
    }

    internal static async ValueTask<SchemaDdlOutcome> ApplyCollectionMetadataAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition updated,
        string now,
        CancellationToken cancellationToken) =>
        FromWrite(await UpdateCollectionMetaAsync(conn, tx, updated, now, cancellationToken).ConfigureAwait(false));

    internal static async ValueTask<SchemaDdlOutcome> ApplyCreateIndexDdlAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition updated,
        IndexDefinition index,
        string now,
        CancellationToken cancellationToken)
    {
        var indexOutcome = SchemaCompiler.BuildCreateIndexSql(updated, index);
        return indexOutcome switch
        {
            SchemaValidationError err => err,
            DdlSql ddl => FromWrite(await RunWriteStepsAsync(
                [
                    () => SqliteAdapter.ExecuteAsync(conn, tx, ddl.Sql, [], cancellationToken),
                    () => UpdateCollectionMetaAsync(conn, tx, updated, now, cancellationToken),
                ],
                0).ConfigureAwait(false)),
        };
    }

    internal static ValueTask<SqliteWriteOutcome> ApplyDropIndexDdlAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition updated,
        string indexName,
        string now,
        CancellationToken cancellationToken) =>
        RunWriteStepsAsync(
            [
                () => SqliteAdapter.ExecuteAsync(conn, tx, SchemaCompiler.BuildDropIndexSql(updated.Name, indexName), [], cancellationToken),
                () => UpdateCollectionMetaAsync(conn, tx, updated, now, cancellationToken),
            ],
            0);

    internal static ValueTask<SqliteWriteOutcome> ApplyDropCollectionDdlAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> existing,
        string collectionName,
        CancellationToken cancellationToken)
    {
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
                    return ValueTask.FromResult<SqliteWriteOutcome>(new SqliteForeignKeyViolation($"Collection '{collectionName}' is referenced by '{other.Name}.{field.Name}'; remove that reference before dropping it."));
                }
            }
        }

        return RunWriteStepsAsync(
            [
                () => SqliteAdapter.ExecuteAsync(conn, tx, SchemaCompiler.BuildDropTableSql(collectionName), [], cancellationToken),
                () => SqliteAdapter.ExecuteAsync(conn, tx, SchemaCompiler.BuildDropFtsSql(collectionName), [], cancellationToken),
                () => SqliteAdapter.ExecuteAsync(
                    conn,
                    tx,
                    "DELETE FROM _ts_collections WHERE name = @name;",
                    [("@name", collectionName)],
                    cancellationToken),
                () => OpLogWriter.ClearDocVersionsAsync(conn, tx, collectionName, cancellationToken),
            ],
            0);
    }

    internal static async ValueTask<SqliteWriteOutcome> RunWriteStepsAsync(
        IReadOnlyList<Func<ValueTask<SqliteWriteOutcome>>> steps,
        int index)
    {
        if (index >= steps.Count)
        {
            return 0;
        }

        var outcome = await steps[index]().ConfigureAwait(false);
        return outcome switch
        {
            int => await RunWriteStepsAsync(steps, index + 1).ConfigureAwait(false),
            SqliteUniqueViolation u => u,
            SqliteForeignKeyViolation fk => fk,
            SqliteConstraintViolation c => c,
            SqliteBusy b => b,
            SqliteStorageFailure f => f,
        };
    }

    private static ValueTask<SqliteWriteOutcome> UpdateCollectionMetaAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition updated,
        string now,
        CancellationToken cancellationToken) =>
        SqliteAdapter.ExecuteAsync(
            conn,
            tx,
            "UPDATE _ts_collections SET definition = @def, updated_at = @now WHERE name = @name;",
            [("@name", updated.Name), ("@def", EngineJson.SerializeSchema(updated)), ("@now", now)],
            cancellationToken);

    private static SchemaDdlOutcome FromWrite(SqliteWriteOutcome outcome) => outcome switch
    {
        int rows => rows,
        SqliteUniqueViolation u => u,
        SqliteForeignKeyViolation fk => fk,
        SqliteConstraintViolation c => c,
        SqliteBusy b => b,
        SqliteStorageFailure f => f,
    };
}
