using Microsoft.Data.Sqlite;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public readonly record struct DefaultIndexBuilt(string DatabaseKey, string IndexName, TimeSpan GateHeld);

public readonly record struct DefaultIndexDropped(string DatabaseKey, string IndexName, TimeSpan GateHeld);

public readonly record struct DefaultIndexesInPlace(string DatabaseKey, IReadOnlyList<string> DeferredOversized);

public readonly record struct DefaultIndexGateBusy(string DatabaseKey);

public readonly record struct DefaultIndexDatabaseCold(string DatabaseKey);

public readonly union DefaultIndexStepOutcome(
    DefaultIndexBuilt,
    DefaultIndexDropped,
    DefaultIndexesInPlace,
    DefaultIndexGateBusy,
    DefaultIndexDatabaseCold,
    StorageFailure);

public sealed partial class DocumentEngine
{
    private readonly record struct DefaultIndexChange(string Name, string Sql, bool Create);

    private readonly union DefaultIndexPlanOutcome(DefaultIndexChange, DefaultIndexesInPlace, StorageFailure);

    private readonly union RowEstimateOutcome(long, StorageFailure);

    public async ValueTask<DefaultIndexStepOutcome> StepDefaultIndexesAsync(string databaseKey, long maxRows, CancellationToken cancellationToken = default)
    {
        if (!Identifiers.IsValidDatabaseKey(databaseKey) || !_hot.IsHot(databaseKey))
        {
            return new DefaultIndexDatabaseCold(databaseKey);
        }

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
                SqliteConnection conn => await StepDefaultIndexesOnAsync(conn, databaseKey, maxRows, started, cancellationToken).ConfigureAwait(false),
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
    }

    private async ValueTask<DefaultIndexStepOutcome> StepDefaultIndexesOnAsync(
        SqliteConnection conn,
        string databaseKey,
        long maxRows,
        long started,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var loaded = await LoadSchemasAsync(conn, transaction: null, cancellationToken).ConfigureAwait(false);
            var planned = loaded switch
            {
                StorageFailure f => f,
                Dictionary<string, CollectionDefinition> schemas => await PlanDefaultIndexChangeAsync(conn, databaseKey, schemas, maxRows, cancellationToken).ConfigureAwait(false),
            };
            return planned switch
            {
                DefaultIndexChange change => await ApplyDefaultIndexChangeAsync(conn, databaseKey, change, started, cancellationToken).ConfigureAwait(false),
                DefaultIndexesInPlace done => done,
                StorageFailure f => f,
            };
        }
    }

    private static async ValueTask<DefaultIndexPlanOutcome> PlanDefaultIndexChangeAsync(
        SqliteConnection conn,
        string databaseKey,
        Dictionary<string, CollectionDefinition> schemas,
        long maxRows,
        CancellationToken cancellationToken)
    {
        var listed = await SqliteAdapter.QueryAsync(conn, transaction: null, DefaultIndexes.ListSql, [], static reader => reader.GetString(0), cancellationToken).ConfigureAwait(false);
        var presentNames = listed switch
        {
            IReadOnlyList<string> names => names,
            SqliteBusy => null,
            SqliteStorageFailure => null,
        };
        if (presentNames is null)
        {
            return listed switch
            {
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
                IReadOnlyList<string> => new StorageFailure("Default index listing failed."),
            };
        }

        var present = new HashSet<string>(presentNames, StringComparer.Ordinal);
        var desired = new HashSet<string>(StringComparer.Ordinal);
        var oversized = new List<string>();
        var estimates = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var collection in schemas.Keys.Order(StringComparer.Ordinal))
        {
            foreach (var index in DefaultIndexes.For(schemas[collection]))
            {
                desired.Add(index.Name);
                if (present.Contains(index.Name))
                {
                    continue;
                }

                var estimate = await EstimateRowsAsync(conn, index.Table, estimates, cancellationToken).ConfigureAwait(false);
                if (estimate is StorageFailure estimateFailure)
                {
                    return estimateFailure;
                }

                if (estimate is long rows && rows > maxRows)
                {
                    oversized.Add(index.Name);
                    continue;
                }

                return new DefaultIndexChange(index.Name, index.Sql, Create: true);
            }
        }

        foreach (var name in presentNames)
        {
            if (!desired.Contains(name))
            {
                return new DefaultIndexChange(name, DefaultIndexes.DropSql(name), Create: false);
            }
        }

        return new DefaultIndexesInPlace(databaseKey, oversized);
    }

    private static async ValueTask<RowEstimateOutcome> EstimateRowsAsync(
        SqliteConnection conn,
        string table,
        Dictionary<string, long> estimates,
        CancellationToken cancellationToken)
    {
        if (estimates.TryGetValue(table, out var known))
        {
            return known;
        }

        var scalar = await SqliteAdapter.ScalarAsync(conn, transaction: null, DefaultIndexes.RowEstimateSql(table), [], cancellationToken).ConfigureAwait(false);
        return scalar switch
        {
            SqliteScalarValue { Value: long rows } => estimates[table] = rows,
            SqliteScalarValue => estimates[table] = 0,
            SqliteUniqueViolation u => new StorageFailure(u.Detail),
            SqliteForeignKeyViolation fk => new StorageFailure(fk.Detail),
            SqliteConstraintViolation c => new StorageFailure(c.Detail),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private async ValueTask<DefaultIndexStepOutcome> ApplyDefaultIndexChangeAsync(
        SqliteConnection conn,
        string databaseKey,
        DefaultIndexChange change,
        long started,
        CancellationToken cancellationToken)
    {
        await using var tx = conn.BeginTransaction();
        var written = await SqliteAdapter.ExecuteAsync(conn, tx, change.Sql, [], cancellationToken).ConfigureAwait(false);
        var committed = written switch
        {
            int => await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false),
            SqliteUniqueViolation u => u,
            SqliteForeignKeyViolation fk => fk,
            SqliteConstraintViolation c => c,
            SqliteBusy b => b,
            SqliteStorageFailure f => f,
        };
        var held = timeProvider.GetElapsedTime(started);
        return committed switch
        {
            int when change.Create => new DefaultIndexBuilt(databaseKey, change.Name, held),
            int => new DefaultIndexDropped(databaseKey, change.Name, held),
            SqliteUniqueViolation u => new StorageFailure(u.Detail),
            SqliteForeignKeyViolation fk => new StorageFailure(fk.Detail),
            SqliteConstraintViolation c => new StorageFailure(c.Detail),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }
}
