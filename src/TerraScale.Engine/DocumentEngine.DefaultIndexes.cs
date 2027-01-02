using Microsoft.Data.Sqlite;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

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
    DeclaredIndexBlocked,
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

    public async ValueTask<DefaultIndexStepOutcome> StepDefaultIndexesAsync(
        string databaseKey,
        long maxRows,
        IReadOnlySet<DeclaredIndexKey> blocked,
        CancellationToken cancellationToken = default)
    {
        if (!Identifiers.IsValidDatabaseKey(databaseKey)
            || _pendingRemoteDeletes.ContainsKey(databaseKey)
            || _hot.TryEnterReader(databaseKey) is not { } slot)
        {
            return new DefaultIndexDatabaseCold(databaseKey);
        }

        if (slot.State != HotState.Hot || !File.Exists(slot.Path))
        {
            slot.ExitReader();
            return new DefaultIndexDatabaseCold(databaseKey);
        }

        var rowCounts = new Dictionary<string, long>(StringComparer.Ordinal);
        var opened = await OpenExistingTrackedAsync(slot, cancellationToken).ConfigureAwait(false);
        if (opened is SqliteStorageFailure
            && (slot.State != HotState.Hot || !File.Exists(slot.Path) || _pendingRemoteDeletes.ContainsKey(databaseKey)))
        {
            return new DefaultIndexDatabaseCold(databaseKey);
        }

        var surveyed = opened switch
        {
            SqliteConnection conn => await SurveyDefaultIndexesAsync(conn, databaseKey, maxRows, blocked, rowCounts, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
        return surveyed switch
        {
            DeclaredIndexRebuild or DefaultIndexCreate or DefaultIndexDrop => await StepDefaultIndexesLockedAsync(databaseKey, maxRows, blocked, rowCounts, cancellationToken).ConfigureAwait(false),
            DefaultIndexesInPlace done => done,
            StorageFailure f => f,
        };
    }

    private static async ValueTask<DefaultIndexPlanOutcome> SurveyDefaultIndexesAsync(
        SqliteConnection conn,
        string databaseKey,
        long maxRows,
        IReadOnlySet<DeclaredIndexKey> blocked,
        Dictionary<string, long> rowCounts,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            return await PlanDefaultIndexChangeAsync(conn, databaseKey, maxRows, blocked, rowCounts, cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask<DefaultIndexStepOutcome> StepDefaultIndexesLockedAsync(
        string databaseKey,
        long maxRows,
        IReadOnlySet<DeclaredIndexKey> blocked,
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
            if (!_hot.IsHot(databaseKey)
                || _pendingRemoteDeletes.ContainsKey(databaseKey)
                || _hot.Peek(databaseKey) is not { State: HotState.Hot } slot
                || !File.Exists(slot.Path))
            {
                return new DefaultIndexDatabaseCold(databaseKey);
            }

            var opened = await OpenExistingLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
            return opened switch
            {
                SqliteConnection conn => await ApplyDefaultIndexStepAsync(conn, databaseKey, maxRows, blocked, rowCounts, started, cancellationToken).ConfigureAwait(false),
                DatabaseAbsent => new DefaultIndexDatabaseCold(databaseKey),
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
    }

    private async ValueTask<DefaultIndexStepOutcome> ApplyDefaultIndexStepAsync(
        SqliteConnection conn,
        string databaseKey,
        long maxRows,
        IReadOnlySet<DeclaredIndexKey> blocked,
        Dictionary<string, long> rowCounts,
        long started,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var planned = await PlanDefaultIndexChangeAsync(conn, databaseKey, maxRows, blocked, rowCounts, cancellationToken).ConfigureAwait(false);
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
        SqliteBusy b => StorageFailure.Busy(b.Detail),
        SqliteStorageFailure f => new StorageFailure(f.Detail),
    };

    private static async ValueTask<DefaultIndexPlanOutcome> PlanDefaultIndexChangeAsync(
        SqliteConnection conn,
        string databaseKey,
        long maxRows,
        IReadOnlySet<DeclaredIndexKey> blocked,
        Dictionary<string, long> rowCounts,
        CancellationToken cancellationToken)
    {
        var loaded = await LoadSchemasAsync(conn, transaction: null, cancellationToken).ConfigureAwait(false);
        return loaded switch
        {
            Dictionary<string, CollectionDefinition> schemas => await SurveyDeclaredIndexesAsync(conn, schemas, blocked, cancellationToken).ConfigureAwait(false) switch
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

    public long DefaultIndexMaxRows { get; init; }

    private static async ValueTask<SqliteWriteOutcome> WriteDefaultIndexesAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        List<DefaultIndex> indexes,
        bool rebuild,
        CancellationToken cancellationToken)
    {
        if (indexes.Count == 0)
        {
            return 0;
        }

        var result = await SqliteAdapter.ExecuteAsync(conn, tx, DefaultIndexes.EnsureStatTableSql, [], cancellationToken).ConfigureAwait(false);
        foreach (var index in indexes)
        {
            if (result is int && rebuild)
            {
                result = await SqliteAdapter.ExecuteAsync(conn, tx, DefaultIndexes.DropSql(index.Name), [], cancellationToken).ConfigureAwait(false);
            }

            if (result is int)
            {
                result = await SqliteAdapter.ExecuteAsync(conn, tx, index.Sql, [], cancellationToken).ConfigureAwait(false);
            }

            if (result is not int)
            {
                return result;
            }

            result = await SqliteAdapter.ExecuteAsync(conn, tx, DefaultIndexes.WriteStatSql,
                [("@tbl", index.TableName), ("@idx", index.Name), ("@stat", index.Stat)], cancellationToken).ConfigureAwait(false);
        }

        return result is int
            ? await SqliteAdapter.ExecuteAsync(conn, tx, DefaultIndexes.ReloadStatsSql, [], cancellationToken).ConfigureAwait(false)
            : result;
    }

    private static async ValueTask<SqliteWriteOutcome> ApplyDefaultIndexCreateAsync(SqliteConnection conn, DefaultIndex index, CancellationToken cancellationToken)
    {
        if (!SqliteAdapter.TryBeginImmediate(conn, out var opened, out var refused))
        {
            return refused.Kind is StorageContended ? new SqliteBusy(refused.Detail) : new SqliteStorageFailure(refused.Detail);
        }

        await using var tx = opened;
        var written = await WriteDefaultIndexesAsync(conn, tx, [index], rebuild: true, cancellationToken).ConfigureAwait(false);
        if (written is not int)
        {
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return written;
        }

        return await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<SqliteWriteOutcome> ApplyDefaultIndexDropAsync(SqliteConnection conn, string name, CancellationToken cancellationToken)
    {
        if (!SqliteAdapter.TryBeginImmediate(conn, out var opened, out var refused))
        {
            return refused.Kind is StorageContended ? new SqliteBusy(refused.Detail) : new SqliteStorageFailure(refused.Detail);
        }

        await using var tx = opened;
        var written = await SqliteAdapter.ExecuteAsync(conn, tx, DefaultIndexes.DropSql(name), [], cancellationToken).ConfigureAwait(false);
        if (written is not int)
        {
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return written;
        }

        return await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false);
    }
}
