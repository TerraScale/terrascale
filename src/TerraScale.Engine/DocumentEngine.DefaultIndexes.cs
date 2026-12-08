using Microsoft.Data.Sqlite;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public readonly record struct DeclaredIndexRepaired(
    string DatabaseKey,
    string Collection,
    string IndexName,
    long Rows,
    TimeSpan GateHeld,
    IReadOnlyList<string> EvictedIds);

public readonly record struct UnrepairableDeclaredIndex(string Collection, string IndexName, string Reason);

public readonly record struct DefaultIndexBuilt(string DatabaseKey, string IndexName, long Rows, TimeSpan GateHeld);

public readonly record struct DefaultIndexDropped(string DatabaseKey, string IndexName, TimeSpan GateHeld);

public readonly record struct DeferredDefaultIndex(string IndexName, long Rows);

public readonly record struct DefaultIndexesInPlace(
    string DatabaseKey,
    IReadOnlyList<DeferredDefaultIndex> Deferred,
    IReadOnlyList<UnrepairableDeclaredIndex> Unrepairable);

public readonly record struct DefaultIndexGateBusy(string DatabaseKey);

public readonly record struct DefaultIndexDatabaseCold(string DatabaseKey);

public readonly union DefaultIndexStepOutcome(
    DeclaredIndexRepaired,
    DefaultIndexBuilt,
    DefaultIndexDropped,
    DefaultIndexesInPlace,
    DefaultIndexGateBusy,
    DefaultIndexDatabaseCold,
    StorageFailure);

public sealed partial class DocumentEngine
{
    private readonly record struct DefaultIndexCreate(DefaultIndex Index, long Rows);

    private readonly record struct DefaultIndexDrop(string Name);

    private readonly record struct DefaultIndexCatalog(
        Dictionary<string, CollectionDefinition> Schemas,
        HashSet<string> Present,
        HashSet<string> WithStats);

    private readonly union DefaultIndexPlanOutcome(DeclaredIndexRebuild, DefaultIndexCreate, DefaultIndexDrop, DefaultIndexesInPlace, StorageFailure);

    private readonly union DefaultIndexCatalogOutcome(DefaultIndexCatalog, StorageFailure);

    private readonly union DefaultIndexNamesOutcome(HashSet<string>, StorageFailure);

    private readonly union RowCountOutcome(long, StorageFailure);

    private readonly record struct DeclaredIndexRebuild(CollectionDefinition Schema, IndexDefinition Index, string SqliteName, string Sql);

    private readonly record struct DeclaredIndexesSound(IReadOnlyList<UnrepairableDeclaredIndex> Unrepairable);

    private readonly record struct DeclaredIndexSound;

    private readonly record struct SchemaObject(string Type, string Name, string Table, string Sql);

    private readonly record struct DeclaredIndexRebuilt(long Rows, IReadOnlyList<string> EvictedIds);

    private readonly record struct DuplicateRow(string Id, long Hlc, string Origin, long Group);

    private readonly union DeclaredIndexSurveyOutcome(DeclaredIndexRebuild, DeclaredIndexesSound, StorageFailure);

    private readonly union DeclaredIndexVerdict(DeclaredIndexSound, DeclaredIndexRebuild, UnrepairableDeclaredIndex, StorageFailure);

    private readonly union ScratchIndexTextOutcome(string, UnrepairableDeclaredIndex, StorageFailure);

    private readonly union DeclaredIndexRebuildOutcome(
        DeclaredIndexRebuilt,
        SqliteUniqueViolation,
        SqliteForeignKeyViolation,
        SqliteConstraintViolation,
        SqliteBusy,
        SqliteStorageFailure);

    public async ValueTask<DefaultIndexStepOutcome> StepDefaultIndexesAsync(string databaseKey, long maxRows, CancellationToken cancellationToken = default)
    {
        if (!Identifiers.IsValidDatabaseKey(databaseKey) || _hot.TryEnterReader(databaseKey) is not { } slot)
        {
            return new DefaultIndexDatabaseCold(databaseKey);
        }

        var rowCounts = new Dictionary<string, long>(StringComparer.Ordinal);
        var opened = await OpenTrackedAsync(slot, cancellationToken).ConfigureAwait(false);
        var surveyed = opened switch
        {
            SqliteConnection conn => await SurveyDefaultIndexesAsync(conn, databaseKey, maxRows, rowCounts, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
        return surveyed switch
        {
            DeclaredIndexRebuild or DefaultIndexCreate or DefaultIndexDrop => await StepDefaultIndexesLockedAsync(databaseKey, maxRows, rowCounts, cancellationToken).ConfigureAwait(false),
            DefaultIndexesInPlace done => done,
            StorageFailure f => f,
        };
    }

    private static async ValueTask<DefaultIndexPlanOutcome> SurveyDefaultIndexesAsync(
        SqliteConnection conn,
        string databaseKey,
        long maxRows,
        Dictionary<string, long> rowCounts,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            return await PlanDefaultIndexChangeAsync(conn, databaseKey, maxRows, rowCounts, cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask<DefaultIndexStepOutcome> StepDefaultIndexesLockedAsync(
        string databaseKey,
        long maxRows,
        Dictionary<string, long> rowCounts,
        CancellationToken cancellationToken)
    {
        if (!_gates.TryAcquire(databaseKey, out var lease))
        {
            return new DefaultIndexGateBusy(databaseKey);
        }

        await using (lease)
        {
            var started = timeProvider.GetTimestamp();
            if (!_hot.IsHot(databaseKey))
            {
                return new DefaultIndexDatabaseCold(databaseKey);
            }

            var opened = await OpenAndBootstrapLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
            return opened switch
            {
                SqliteConnection conn => await ApplyDefaultIndexStepAsync(conn, databaseKey, maxRows, rowCounts, started, cancellationToken).ConfigureAwait(false),
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
    }

    private async ValueTask<DefaultIndexStepOutcome> ApplyDefaultIndexStepAsync(
        SqliteConnection conn,
        string databaseKey,
        long maxRows,
        Dictionary<string, long> rowCounts,
        long started,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var planned = await PlanDefaultIndexChangeAsync(conn, databaseKey, maxRows, rowCounts, cancellationToken).ConfigureAwait(false);
            return planned switch
            {
                DeclaredIndexRebuild rebuild => await RepairDeclaredIndexAsync(conn, databaseKey, rebuild, started, cancellationToken).ConfigureAwait(false),
                DefaultIndexCreate create => ToStepOutcome(
                    await ApplyDefaultIndexCreateAsync(conn, create.Index, cancellationToken).ConfigureAwait(false),
                    new DefaultIndexBuilt(databaseKey, create.Index.Name, create.Rows, timeProvider.GetElapsedTime(started))),
                DefaultIndexDrop drop => ToStepOutcome(
                    await ApplyDefaultIndexDropAsync(conn, drop.Name, cancellationToken).ConfigureAwait(false),
                    new DefaultIndexDropped(databaseKey, drop.Name, timeProvider.GetElapsedTime(started))),
                DefaultIndexesInPlace done => done,
                StorageFailure f => f,
            };
        }
    }

    private static DefaultIndexStepOutcome ToStepOutcome(SqliteWriteOutcome written, DefaultIndexStepOutcome applied) => written switch
    {
        int => applied,
        SqliteUniqueViolation u => new StorageFailure(u.Detail),
        SqliteForeignKeyViolation fk => new StorageFailure(fk.Detail),
        SqliteConstraintViolation c => new StorageFailure(c.Detail),
        SqliteBusy b => new StorageFailure(b.Detail),
        SqliteStorageFailure f => new StorageFailure(f.Detail),
    };

    private static async ValueTask<DefaultIndexPlanOutcome> PlanDefaultIndexChangeAsync(
        SqliteConnection conn,
        string databaseKey,
        long maxRows,
        Dictionary<string, long> rowCounts,
        CancellationToken cancellationToken)
    {
        var loaded = await LoadSchemasAsync(conn, transaction: null, cancellationToken).ConfigureAwait(false);
        return loaded switch
        {
            Dictionary<string, CollectionDefinition> schemas => await SurveyDeclaredIndexesAsync(conn, schemas, cancellationToken).ConfigureAwait(false) switch
            {
                DeclaredIndexRebuild rebuild => rebuild,
                DeclaredIndexesSound sound => await PlanDefaultIndexChangeAsync(conn, databaseKey, schemas, sound.Unrepairable, maxRows, rowCounts, cancellationToken).ConfigureAwait(false),
                StorageFailure f => f,
            },
            StorageFailure f => f,
        };
    }

    private static async ValueTask<DefaultIndexPlanOutcome> PlanDefaultIndexChangeAsync(
        SqliteConnection conn,
        string databaseKey,
        Dictionary<string, CollectionDefinition> schemas,
        IReadOnlyList<UnrepairableDeclaredIndex> unrepairable,
        long maxRows,
        Dictionary<string, long> rowCounts,
        CancellationToken cancellationToken) =>
        await LoadPresentDefaultIndexesAsync(conn, schemas, cancellationToken).ConfigureAwait(false) switch
        {
            DefaultIndexCatalog catalog => await PlanDefaultIndexChangeAsync(conn, databaseKey, catalog, unrepairable, maxRows, rowCounts, cancellationToken).ConfigureAwait(false),
            StorageFailure f => f,
        };

    private static async ValueTask<DefaultIndexCatalogOutcome> LoadPresentDefaultIndexesAsync(
        SqliteConnection conn,
        Dictionary<string, CollectionDefinition> schemas,
        CancellationToken cancellationToken)
    {
        var present = await ListNamesAsync(conn, DefaultIndexes.ListSql, cancellationToken).ConfigureAwait(false);
        return present switch
        {
            HashSet<string> { Count: 0 } none => new DefaultIndexCatalog(schemas, none, none),
            HashSet<string> names => await LoadDefaultIndexStatsAsync(conn, cancellationToken).ConfigureAwait(false) switch
            {
                HashSet<string> withStats => new DefaultIndexCatalog(schemas, names, withStats),
                StorageFailure f => f,
            },
            StorageFailure f => f,
        };
    }

    private static async ValueTask<DefaultIndexNamesOutcome> LoadDefaultIndexStatsAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        var statTable = await SqliteAdapter.ScalarAsync(conn, transaction: null, DefaultIndexes.StatTablePresentSql, [], cancellationToken).ConfigureAwait(false);
        return statTable switch
        {
            SqliteScalarValue { Value: > 0L } => await ListNamesAsync(conn, DefaultIndexes.ListStatsSql, cancellationToken).ConfigureAwait(false),
            SqliteScalarValue => new HashSet<string>(StringComparer.Ordinal),
            SqliteUniqueViolation u => new StorageFailure(u.Detail),
            SqliteForeignKeyViolation fk => new StorageFailure(fk.Detail),
            SqliteConstraintViolation c => new StorageFailure(c.Detail),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<DefaultIndexNamesOutcome> ListNamesAsync(SqliteConnection conn, string sql, CancellationToken cancellationToken)
    {
        var listed = await SqliteAdapter.QueryAsync(conn, transaction: null, sql, [], static reader => reader.GetString(0), cancellationToken).ConfigureAwait(false);
        return listed switch
        {
            IReadOnlyList<string> names => new HashSet<string>(names, StringComparer.Ordinal),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<DefaultIndexPlanOutcome> PlanDefaultIndexChangeAsync(
        SqliteConnection conn,
        string databaseKey,
        DefaultIndexCatalog catalog,
        IReadOnlyList<UnrepairableDeclaredIndex> unrepairable,
        long maxRows,
        Dictionary<string, long> rowCounts,
        CancellationToken cancellationToken)
    {
        var desired = new HashSet<string>(StringComparer.Ordinal);
        var deferred = new List<DeferredDefaultIndex>();
        var wanted = maxRows > 0 && !string.Equals(databaseKey, SystemDatabaseKey, StringComparison.Ordinal);
        foreach (var collection in wanted ? catalog.Schemas.Keys.Order(StringComparer.Ordinal).ToArray() : [])
        {
            foreach (var index in DefaultIndexes.For(catalog.Schemas[collection]))
            {
                desired.Add(index.Name);
                if (catalog.WithStats.Contains(index.Name) && catalog.Present.Contains(index.Name))
                {
                    continue;
                }

                var counted = await CountRowsAsync(conn, index.TableName, rowCounts, cancellationToken).ConfigureAwait(false);
                if (counted is StorageFailure failure)
                {
                    return failure;
                }

                if (counted is long rows && rows <= maxRows)
                {
                    return new DefaultIndexCreate(index, rows);
                }

                if (counted is long oversized)
                {
                    deferred.Add(new DeferredDefaultIndex(index.Name, oversized));
                }
            }
        }

        foreach (var name in catalog.Present.Order(StringComparer.Ordinal))
        {
            if (!desired.Contains(name))
            {
                return new DefaultIndexDrop(name);
            }
        }

        return new DefaultIndexesInPlace(databaseKey, deferred, unrepairable);
    }

    private static async ValueTask<RowCountOutcome> CountRowsAsync(
        SqliteConnection conn,
        string tableName,
        Dictionary<string, long> rowCounts,
        CancellationToken cancellationToken)
    {
        if (rowCounts.TryGetValue(tableName, out var known))
        {
            return known;
        }

        var scalar = await SqliteAdapter.ScalarAsync(conn, transaction: null, DefaultIndexes.CountRowsSql(tableName), [], cancellationToken).ConfigureAwait(false);
        return scalar switch
        {
            SqliteScalarValue { Value: long rows } => rowCounts[tableName] = rows,
            SqliteScalarValue => rowCounts[tableName] = 0,
            SqliteUniqueViolation u => new StorageFailure(u.Detail),
            SqliteForeignKeyViolation fk => new StorageFailure(fk.Detail),
            SqliteConstraintViolation c => new StorageFailure(c.Detail),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<SqliteWriteOutcome> ApplyDefaultIndexCreateAsync(SqliteConnection conn, DefaultIndex index, CancellationToken cancellationToken)
    {
        await using var tx = conn.BeginTransaction();
        var written = await RunWriteStepsAsync(
            [
                () => SqliteAdapter.ExecuteAsync(conn, tx, DefaultIndexes.EnsureStatTableSql, [], cancellationToken),
                () => SqliteAdapter.ExecuteAsync(conn, tx, DefaultIndexes.DropSql(index.Name), [], cancellationToken),
                () => SqliteAdapter.ExecuteAsync(conn, tx, index.Sql, [], cancellationToken),
                () => SqliteAdapter.ExecuteAsync(conn, tx, DefaultIndexes.WriteStatSql, [("@tbl", index.TableName), ("@idx", index.Name), ("@stat", index.Stat)], cancellationToken),
                () => SqliteAdapter.ExecuteAsync(conn, tx, DefaultIndexes.ReloadStatsSql, [], cancellationToken),
            ],
            0).ConfigureAwait(false);
        return written switch
        {
            int => await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false),
            SqliteUniqueViolation u => u,
            SqliteForeignKeyViolation fk => fk,
            SqliteConstraintViolation c => c,
            SqliteBusy b => b,
            SqliteStorageFailure f => f,
        };
    }

    private static async ValueTask<SqliteWriteOutcome> ApplyDefaultIndexDropAsync(SqliteConnection conn, string name, CancellationToken cancellationToken)
    {
        await using var tx = conn.BeginTransaction();
        var written = await SqliteAdapter.ExecuteAsync(conn, tx, DefaultIndexes.DropSql(name), [], cancellationToken).ConfigureAwait(false);
        return written switch
        {
            int => await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false),
            SqliteUniqueViolation u => u,
            SqliteForeignKeyViolation fk => fk,
            SqliteConstraintViolation c => c,
            SqliteBusy b => b,
            SqliteStorageFailure f => f,
        };
    }

    private static async ValueTask<DeclaredIndexSurveyOutcome> SurveyDeclaredIndexesAsync(
        SqliteConnection conn,
        Dictionary<string, CollectionDefinition> schemas,
        CancellationToken cancellationToken)
    {
        var listed = await SqliteAdapter.QueryAsync(
            conn,
            transaction: null,
            DefaultIndexes.ListSchemaObjectsSql,
            [],
            static reader => new SchemaObject(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3)),
            cancellationToken).ConfigureAwait(false);
        return listed switch
        {
            IReadOnlyList<SchemaObject> objects => await FindDeclaredIndexToRepairAsync(schemas, objects, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<DeclaredIndexSurveyOutcome> FindDeclaredIndexToRepairAsync(
        Dictionary<string, CollectionDefinition> schemas,
        IReadOnlyList<SchemaObject> objects,
        CancellationToken cancellationToken)
    {
        var byName = new Dictionary<string, SchemaObject>(objects.Count, StringComparer.Ordinal);
        foreach (var item in objects)
        {
            byName[item.Name] = item;
        }

        var unrepairable = new List<UnrepairableDeclaredIndex>();
        foreach (var collection in schemas.Keys.Order(StringComparer.Ordinal))
        {
            var schema = schemas[collection];
            for (var i = 0; i < schema.Indexes.Count; i++)
            {
                var verdict = await JudgeDeclaredIndexAsync(schema, schema.Indexes[i], byName, cancellationToken).ConfigureAwait(false);
                switch (verdict)
                {
                    case DeclaredIndexSound:
                        break;
                    case DeclaredIndexRebuild rebuild:
                        return rebuild;
                    case UnrepairableDeclaredIndex refused:
                        unrepairable.Add(refused);
                        break;
                    case StorageFailure failure:
                        return failure;
                }
            }
        }

        return new DeclaredIndexesSound(unrepairable);
    }

    private static async ValueTask<DeclaredIndexVerdict> JudgeDeclaredIndexAsync(
        CollectionDefinition schema,
        IndexDefinition index,
        Dictionary<string, SchemaObject> byName,
        CancellationToken cancellationToken) =>
        SchemaCompiler.BuildCreateIndexSql(schema, index) switch
        {
            DdlSql ddl => await JudgeCompiledIndexAsync(schema, index, ddl.Sql, byName, cancellationToken).ConfigureAwait(false),
            SchemaValidationError invalid => new UnrepairableDeclaredIndex(schema.Name, index.Name, invalid.Message),
        };

    private static async ValueTask<DeclaredIndexVerdict> JudgeCompiledIndexAsync(
        CollectionDefinition schema,
        IndexDefinition index,
        string sql,
        Dictionary<string, SchemaObject> byName,
        CancellationToken cancellationToken)
    {
        var sqliteName = Identifiers.IndexName(schema.Name, index.Name);
        var tableName = Identifiers.CollectionTable(schema.Name);
        if (!byName.TryGetValue(tableName, out var table) || table.Type != "table")
        {
            return new UnrepairableDeclaredIndex(schema.Name, index.Name, $"table {tableName} is missing");
        }

        if (!byName.TryGetValue(sqliteName, out var present))
        {
            return new DeclaredIndexRebuild(schema, index, sqliteName, sql);
        }

        if (present.Type != "index" || !string.Equals(present.Table, tableName, StringComparison.Ordinal))
        {
            return new UnrepairableDeclaredIndex(schema.Name, index.Name, $"the name {sqliteName} belongs to {present.Type} on {present.Table}");
        }

        if (DefaultIndexes.SameIndexText(present.Sql, sql))
        {
            return new DeclaredIndexSound();
        }

        var normalized = await NormalizeIndexTextAsync(schema, index, table.Sql, sqliteName, sql, cancellationToken).ConfigureAwait(false);
        return normalized switch
        {
            string text when string.Equals(text, present.Sql, StringComparison.Ordinal) => new DeclaredIndexSound(),
            string => new DeclaredIndexRebuild(schema, index, sqliteName, sql),
            UnrepairableDeclaredIndex refused => refused,
            StorageFailure f => f,
        };
    }

    private static async ValueTask<ScratchIndexTextOutcome> NormalizeIndexTextAsync(
        CollectionDefinition schema,
        IndexDefinition index,
        string tableSql,
        string sqliteName,
        string indexSql,
        CancellationToken cancellationToken)
    {
        var opened = await SqliteAdapter.OpenDirectAsync(DefaultIndexes.ScratchDatabase, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            SqliteConnection scratch => await NormalizeIndexTextOnAsync(scratch, schema, index, tableSql, sqliteName, indexSql, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<ScratchIndexTextOutcome> NormalizeIndexTextOnAsync(
        SqliteConnection scratch,
        CollectionDefinition schema,
        IndexDefinition index,
        string tableSql,
        string sqliteName,
        string indexSql,
        CancellationToken cancellationToken)
    {
        await using (scratch)
        {
            var created = await RunWriteStepsAsync(
                [
                    () => SqliteAdapter.ExecuteAsync(scratch, null, tableSql, [], cancellationToken),
                    () => SqliteAdapter.ExecuteAsync(scratch, null, indexSql, [], cancellationToken),
                ],
                0).ConfigureAwait(false);
            var refused = created switch
            {
                int => null,
                SqliteUniqueViolation u => u.Detail,
                SqliteForeignKeyViolation fk => fk.Detail,
                SqliteConstraintViolation c => c.Detail,
                SqliteBusy b => b.Detail,
                SqliteStorageFailure f => f.Detail,
            };
            if (refused is not null)
            {
                return new UnrepairableDeclaredIndex(schema.Name, index.Name, $"the compiled index does not build on a copy of its table: {refused}");
            }

            var read = await SqliteAdapter.ScalarAsync(scratch, null, DefaultIndexes.ReadIndexSql, [("@name", sqliteName)], cancellationToken).ConfigureAwait(false);
            return read switch
            {
                SqliteScalarValue { Value: string text } => text,
                SqliteScalarValue => new StorageFailure($"Index {sqliteName} vanished from its scratch copy."),
                SqliteUniqueViolation u => new StorageFailure(u.Detail),
                SqliteForeignKeyViolation fk => new StorageFailure(fk.Detail),
                SqliteConstraintViolation c => new StorageFailure(c.Detail),
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
    }

    private async ValueTask<DefaultIndexStepOutcome> RepairDeclaredIndexAsync(
        SqliteConnection conn,
        string databaseKey,
        DeclaredIndexRebuild rebuild,
        long started,
        CancellationToken cancellationToken)
    {
        await using var tx = conn.BeginTransaction();
        var rebuilt = await RebuildDeclaredIndexAsync(conn, tx, rebuild, cancellationToken).ConfigureAwait(false);
        return rebuilt switch
        {
            DeclaredIndexRebuilt result => ToStepOutcome(
                await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false),
                new DeclaredIndexRepaired(databaseKey, rebuild.Schema.Name, rebuild.Index.Name, result.Rows, timeProvider.GetElapsedTime(started), result.EvictedIds)),
            SqliteUniqueViolation u => new StorageFailure($"Declared index {rebuild.Index.Name} on {rebuild.Schema.Name} still has duplicates after resolution: {u.Detail}"),
            SqliteForeignKeyViolation fk => new StorageFailure($"Evicting a duplicate of declared index {rebuild.Index.Name} on {rebuild.Schema.Name} is blocked by a restricting reference: {fk.Detail}"),
            SqliteConstraintViolation c => new StorageFailure(c.Detail),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<DeclaredIndexRebuildOutcome> RebuildDeclaredIndexAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        DeclaredIndexRebuild rebuild,
        CancellationToken cancellationToken)
    {
        var counted = await SqliteAdapter.ScalarAsync(conn, tx, DefaultIndexes.CountRowsSql(Identifiers.CollectionTable(rebuild.Schema.Name)), [], cancellationToken).ConfigureAwait(false);
        return counted switch
        {
            SqliteScalarValue { Value: long rows } => await ReplaceDeclaredIndexAsync(conn, tx, rebuild, rows, cancellationToken).ConfigureAwait(false),
            SqliteScalarValue => await ReplaceDeclaredIndexAsync(conn, tx, rebuild, 0, cancellationToken).ConfigureAwait(false),
            SqliteUniqueViolation u => u,
            SqliteForeignKeyViolation fk => fk,
            SqliteConstraintViolation c => c,
            SqliteBusy b => b,
            SqliteStorageFailure f => f,
        };
    }

    private static async ValueTask<DeclaredIndexRebuildOutcome> ReplaceDeclaredIndexAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        DeclaredIndexRebuild rebuild,
        long rows,
        CancellationToken cancellationToken)
    {
        var written = await RunWriteStepsAsync(
            [
                () => SqliteAdapter.ExecuteAsync(conn, tx, DefaultIndexes.DropSql(rebuild.SqliteName), [], cancellationToken),
                () => SqliteAdapter.ExecuteAsync(conn, tx, rebuild.Sql, [], cancellationToken),
            ],
            0).ConfigureAwait(false);
        return written switch
        {
            int => new DeclaredIndexRebuilt(rows, []),
            SqliteUniqueViolation when rebuild.Index.Unique => await EvictDuplicatesAndRebuildAsync(conn, tx, rebuild, rows, cancellationToken).ConfigureAwait(false),
            SqliteUniqueViolation u => u,
            SqliteForeignKeyViolation fk => fk,
            SqliteConstraintViolation c => c,
            SqliteBusy b => b,
            SqliteStorageFailure f => f,
        };
    }

    private static async ValueTask<DeclaredIndexRebuildOutcome> EvictDuplicatesAndRebuildAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        DeclaredIndexRebuild rebuild,
        long rows,
        CancellationToken cancellationToken)
    {
        var keys = new List<string>(rebuild.Index.Fields.Count);
        foreach (var field in rebuild.Index.Fields)
        {
            switch (SchemaCompiler.ResolveFieldExpression(rebuild.Schema, field, "e"))
            {
                case FieldExpression expression:
                    keys.Add(expression.Sql);
                    break;
                case FieldPathError error:
                    return new SqliteStorageFailure(error.Message);
            }
        }

        var listed = await SqliteAdapter.QueryAsync(
            conn,
            tx,
            DefaultIndexes.DuplicateKeysSql(Identifiers.CollectionTable(rebuild.Schema.Name), keys),
            [("@collection", rebuild.Schema.Name)],
            static reader => new DuplicateRow(reader.GetString(0), reader.GetInt64(1), reader.GetString(2), reader.GetInt64(3)),
            cancellationToken).ConfigureAwait(false);
        return listed switch
        {
            IReadOnlyList<DuplicateRow> duplicates => await LoadSchemasAsync(conn, tx, cancellationToken).ConfigureAwait(false) switch
            {
                Dictionary<string, CollectionDefinition> schemas => await EvictLosersAndRebuildAsync(conn, tx, schemas, rebuild, rows, duplicates, cancellationToken).ConfigureAwait(false),
                StorageFailure f => new SqliteStorageFailure(f.Detail),
            },
            SqliteBusy b => b,
            SqliteStorageFailure f => f,
        };
    }

    private static async ValueTask<DeclaredIndexRebuildOutcome> EvictLosersAndRebuildAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        Dictionary<string, CollectionDefinition> schemas,
        DeclaredIndexRebuild rebuild,
        long rows,
        IReadOnlyList<DuplicateRow> duplicates,
        CancellationToken cancellationToken)
    {
        var evicted = new List<string>(duplicates.Count / 2);
        for (var start = 0; start < duplicates.Count;)
        {
            var end = start + 1;
            var winner = duplicates[start];
            while (end < duplicates.Count && duplicates[end].Group == winner.Group)
            {
                var candidate = duplicates[end];
                if (OpLogApplier.IncomingBeats(candidate.Hlc, candidate.Origin, candidate.Id, winner.Hlc, winner.Origin, winner.Id))
                {
                    winner = candidate;
                }

                end++;
            }

            for (var i = start; i < end; i++)
            {
                var loser = duplicates[i];
                if (string.Equals(loser.Id, winner.Id, StringComparison.Ordinal))
                {
                    continue;
                }

                var removed = await OpLogApplier.EvictLosingRowAsync(
                    conn,
                    tx,
                    schemas,
                    rebuild.Schema,
                    winner.Hlc,
                    winner.Origin,
                    loser.Id,
                    new DocVersionRecord(loser.Hlc, loser.Origin),
                    cancellationToken).ConfigureAwait(false);
                if (removed is not int)
                {
                    return ToRebuildFailure(removed);
                }

                evicted.Add(loser.Id);
            }

            start = end;
        }

        var created = await SqliteAdapter.ExecuteAsync(conn, tx, rebuild.Sql, [], cancellationToken).ConfigureAwait(false);
        return created switch
        {
            int => new DeclaredIndexRebuilt(rows, evicted),
            SqliteUniqueViolation u => u,
            SqliteForeignKeyViolation fk => fk,
            SqliteConstraintViolation c => c,
            SqliteBusy b => b,
            SqliteStorageFailure f => f,
        };
    }

    private static DeclaredIndexRebuildOutcome ToRebuildFailure(SqliteWriteOutcome failed) => failed switch
    {
        SqliteUniqueViolation u => u,
        SqliteForeignKeyViolation fk => fk,
        SqliteConstraintViolation c => c,
        SqliteBusy b => b,
        SqliteStorageFailure f => f,
        int => new SqliteStorageFailure("Eviction ended in an inconsistent state."),
    };
}
