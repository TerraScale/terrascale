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

    internal static bool ShouldCreateFtsEagerly(CollectionDefinition schema)
    {
        for (var i = 0; i < schema.Fields.Count; i++)
        {
            if (schema.Fields[i].Searchable)
            {
                return true;
            }
        }

        return false;
    }

    internal static CollectionDdlOutcome BuildCollectionDdl(CollectionDefinition schema, bool compact = false)
    {
        var statements = new List<string>(schema.Indexes.Count + 2);
        var tableError = SchemaCompiler.BuildCreateTableSql(schema, compact) switch
        {
            DdlSql ddl => AddStatement(statements, ddl.Sql),
            SchemaValidationError err => err,
        };
        if (tableError is { } failedTable)
        {
            return failedTable;
        }

        if (!compact || ShouldCreateFtsEagerly(schema))
        {
            statements.Add(SchemaCompiler.BuildCreateFtsSql(schema.Name, compact));
        }

        if (AddIndexStatements(statements, schema, schema.Indexes, compact) is { } failedIndex)
        {
            return failedIndex;
        }

        return statements;
    }

    private static SchemaValidationError? AddIndexStatements(
        List<string> statements,
        CollectionDefinition schema,
        IReadOnlyList<IndexDefinition> indexes,
        bool compact)
    {
        for (var i = 0; i < indexes.Count; i++)
        {
            if (SchemaCompiler.IsRedundantDeclaredIndex(schema, indexes[i]))
            {
                continue;
            }

            var indexError = SchemaCompiler.BuildCreateIndexSql(schema, indexes[i], compact) switch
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
        CancellationToken cancellationToken,
        bool compact = false)
    {
        var ddl = BuildCollectionDdl(schema, compact);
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
        CancellationToken cancellationToken,
        bool compact = false)
    {
        var statements = new List<string>(1);
        var tableError = SchemaCompiler.BuildCreateTableSql(schema, compact) switch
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
        CancellationToken cancellationToken,
        bool compact = false)
    {
        var statements = new List<string>(schema.Indexes.Count);
        if (AddIndexStatements(statements, schema, schema.Indexes, compact) is { } failedIndex)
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
        CancellationToken cancellationToken,
        bool compact = false) =>
        FromWrite(await SqliteAdapter.ExecuteAsync(conn, tx, SchemaCompiler.BuildCreateFtsSql(collectionName, compact), [], cancellationToken).ConfigureAwait(false));

    internal static async ValueTask<SchemaDdlOutcome> ApplyAddFieldDdlAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition updated,
        FieldDefinition field,
        string now,
        CancellationToken cancellationToken,
        bool compact = false)
    {
        var alterOutcome = SchemaCompiler.BuildAddColumnSql(updated.Name, field, compact);
        return alterOutcome switch
        {
            SchemaValidationError err => err,
            DdlSql alter => await ApplyAddFieldStatementsAsync(conn, tx, updated, field, alter.Sql, now, compact, cancellationToken).ConfigureAwait(false),
        };
    }

    private static async ValueTask<SchemaDdlOutcome> ApplyAddFieldStatementsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition updated,
        FieldDefinition field,
        string alterSql,
        string now,
        bool compact,
        CancellationToken cancellationToken)
    {
        var altered = await SqliteAdapter.ExecuteAsync(conn, tx, alterSql, [], cancellationToken).ConfigureAwait(false);
        return altered switch
        {
            int => await BackfillAndFinishAddFieldAsync(conn, tx, updated, field, now, compact, cancellationToken).ConfigureAwait(false),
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
        bool compact,
        CancellationToken cancellationToken)
    {
        var promoted = updated.Mode == CollectionMode.Hybrid
            ? updated.Indexes.Where(index => index.Fields.Any(path => string.Equals(path.Split('.')[0], field.Name, StringComparison.Ordinal))).ToArray()
            : [];
        var rebuilt = new List<string>(promoted.Length);
        if (AddIndexStatements(rebuilt, updated, promoted, compact) is { } rebuildError)
        {
            return rebuildError;
        }

        var dropped = await RunWriteStepsAsync(
            [.. promoted.Select(index => (Func<ValueTask<SqliteWriteOutcome>>)(() => SqliteAdapter.ExecuteAsync(conn, tx, SchemaCompiler.BuildDropIndexSql(updated.Name, index.Name), [], cancellationToken)))],
            0).ConfigureAwait(false);
        return dropped switch
        {
            int => await BackfillAndRebuildAsync(conn, tx, updated, field, rebuilt, now, compact, cancellationToken).ConfigureAwait(false),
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
        bool compact,
        CancellationToken cancellationToken)
    {
        var backfilled = updated.Mode == CollectionMode.Hybrid
            ? await BackfillHybridFieldAsync(conn, tx, updated.Name, field, compact, cancellationToken).ConfigureAwait(false)
            : 0;
        return backfilled switch
        {
            int => FromWrite(await RunWriteStepsAsync(
                [
                    .. rebuilt.Select(sql => (Func<ValueTask<SqliteWriteOutcome>>)(() => SqliteAdapter.ExecuteAsync(conn, tx, sql, [], cancellationToken))),
                    .. field.Unique
                        ? new Func<ValueTask<SqliteWriteOutcome>>[] { () => SqliteAdapter.ExecuteAsync(conn, tx, SchemaCompiler.BuildUniqueFieldIndexSql(updated.Name, field), [], cancellationToken) }
                        : [],
                    () => UpdateCollectionMetaAsync(conn, tx, updated, now, cancellationToken),
                    () => SyncFtsAfterAddFieldAsync(conn, tx, updated, field, compact, cancellationToken),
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

    private static async ValueTask<SqliteWriteOutcome> SyncFtsAfterAddFieldAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition updated,
        FieldDefinition field,
        bool compact,
        CancellationToken cancellationToken)
    {
        var modeOutcome = await FtsIndex.DetectModeAsync(conn, tx, updated.Name, cancellationToken).ConfigureAwait(false);
        return modeOutcome switch
        {
            FtsTableMode.None when field.Searchable => await RunWriteStepsAsync(
                [
                    () => SqliteAdapter.ExecuteAsync(conn, tx, SchemaCompiler.BuildCreateFtsSql(updated.Name, compact), [], cancellationToken),
                    () => FtsIndex.ReindexAsync(conn, tx, updated, cancellationToken, freshTable: true),
                ],
                0).ConfigureAwait(false),
            FtsTableMode.None => 0,
            FtsTableMode when field.Searchable || (updated.Mode == CollectionMode.Hybrid && !ShouldCreateFtsEagerly(updated)) =>
                await FtsIndex.ReindexAsync(conn, tx, updated, cancellationToken, freshTable: false).ConfigureAwait(false),
            FtsTableMode => 0,
            SqliteBusy b => b,
            SqliteStorageFailure f => f,
        };
    }

    private static async ValueTask<SchemaDdlOutcome> BackfillHybridFieldAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string collectionName,
        FieldDefinition field,
        bool compact,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<(string Name, object? Value)> pathParam = [("@path", $"$.{field.Name}")];
        var extraExpr = compact ? "ts_json(_extra)" : "_extra";
        if (field.Type is FieldType.Text or FieldType.Ref)
        {
            var table = Identifiers.Quote(Identifiers.CollectionTable(collectionName));
            var nulCheck = await SqliteAdapter.ScalarAsync(
                conn,
                tx,
                $"SELECT EXISTS (SELECT 1 FROM {table} WHERE json_type({extraExpr}, @path) = 'text' AND instr(CAST(json_extract({extraExpr}, @path) AS BLOB), X'00') > 0);",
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
            SchemaCompiler.BuildHybridBackfillTypeCheckSql(collectionName, field, compact),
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
                SchemaCompiler.BuildHybridBackfillSql(collectionName, field, compact),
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
        CancellationToken cancellationToken,
        bool compact = false)
    {
        if (SchemaCompiler.IsRedundantDeclaredIndex(updated, index))
        {
            return FromWrite(await UpdateCollectionMetaAsync(conn, tx, updated, now, cancellationToken).ConfigureAwait(false));
        }

        var indexOutcome = SchemaCompiler.BuildCreateIndexSql(updated, index, compact);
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

    internal static async ValueTask<SqliteWriteOutcome> ApplyDropIndexDdlAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition updated,
        string indexName,
        string now,
        CancellationToken cancellationToken,
        bool compact = false)
    {
        var dropped = await RunWriteStepsAsync(
            [
                () => SqliteAdapter.ExecuteAsync(conn, tx, SchemaCompiler.BuildDropIndexSql(updated.Name, indexName), [], cancellationToken),
                () => UpdateCollectionMetaAsync(conn, tx, updated, now, cancellationToken),
            ],
            0).ConfigureAwait(false);
        if (dropped is not int || updated.Indexes.Count == 0)
        {
            return dropped;
        }

        return await RestoreDeduplicatedIndexesAsync(conn, tx, updated, compact, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<SqliteWriteOutcome> RestoreDeduplicatedIndexesAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        CollectionDefinition updated,
        bool compact,
        CancellationToken cancellationToken)
    {
        var tableName = Identifiers.CollectionTable(updated.Name);
        var listed = await SqliteAdapter.QueryAsync(
            conn,
            tx,
            "SELECT name FROM sqlite_schema WHERE type = 'index' AND tbl_name = @tbl;",
            [("@tbl", tableName)],
            static reader => reader.GetString(0),
            cancellationToken).ConfigureAwait(false);
        var present = listed switch
        {
            IReadOnlyList<string> names => new HashSet<string>(names, StringComparer.Ordinal),
            SqliteBusy => null,
            SqliteStorageFailure => null,
        };
        if (present is null)
        {
            return listed switch
            {
                SqliteBusy b => b,
                SqliteStorageFailure f => f,
                IReadOnlyList<string> => 0,
            };
        }

        for (var i = 0; i < updated.Indexes.Count; i++)
        {
            var idx = updated.Indexes[i];
            if (SchemaCompiler.IsRedundantDeclaredIndex(updated, idx))
            {
                continue;
            }

            if (present.Contains(Identifiers.IndexName(updated.Name, idx.Name)))
            {
                continue;
            }

            if (SchemaCompiler.BuildCreateIndexSql(updated, idx, compact) is DdlSql ddl)
            {
                var created = await SqliteAdapter.ExecuteAsync(conn, tx, ddl.Sql, [], cancellationToken).ConfigureAwait(false);
                if (created is not int)
                {
                    return created;
                }
            }
        }

        return 0;
    }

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
