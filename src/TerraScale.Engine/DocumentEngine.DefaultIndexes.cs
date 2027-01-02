using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Query;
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
    private readonly ConcurrentDictionary<(string DatabaseKey, string Collection), byte> _createdAtIndexRequests = new();
    private readonly Lock _createdAtIndexListenerLock = new();
    private Action<string>[] _createdAtIndexListeners = [];

    private sealed class CreatedAtIndexSubscription(DocumentEngine engine, Action<string> listener) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                engine.UnsubscribeCreatedAtIndexListener(listener);
            }
        }
    }

    public IDisposable AddCreatedAtIndexRequestedListener(Action<string> listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        lock (_createdAtIndexListenerLock)
        {
            var next = new Action<string>[_createdAtIndexListeners.Length + 1];
            Array.Copy(_createdAtIndexListeners, next, _createdAtIndexListeners.Length);
            next[^1] = listener;
            Volatile.Write(ref _createdAtIndexListeners, next);
        }

        return new CreatedAtIndexSubscription(this, listener);
    }

    private void UnsubscribeCreatedAtIndexListener(Action<string> listener)
    {
        lock (_createdAtIndexListenerLock)
        {
            Volatile.Write(ref _createdAtIndexListeners, Without(_createdAtIndexListeners, listener));
        }
    }

    public void RequestCreatedAtIndex(string databaseKey, string collectionName)
    {
        if (string.IsNullOrEmpty(databaseKey)
            || string.IsNullOrEmpty(collectionName)
            || string.Equals(databaseKey, SystemDatabaseKey, StringComparison.Ordinal))
        {
            return;
        }

        if (!_createdAtIndexRequests.TryAdd((databaseKey, collectionName), 0))
        {
            return;
        }

        var listeners = Volatile.Read(ref _createdAtIndexListeners);
        for (var i = 0; i < listeners.Length; i++)
        {
            try
            {
                listeners[i](databaseKey);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                ListenerFaulted?.Invoke(new ListenerFault(listeners[i], databaseKey, ex));
            }
        }
    }

    internal bool IsCreatedAtIndexRequested(string databaseKey, string collectionName) =>
        _createdAtIndexRequests.ContainsKey((databaseKey, collectionName));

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

    private async ValueTask<DefaultIndexPlanOutcome> SurveyDefaultIndexesAsync(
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
                DefaultIndexCreate create => CompleteDefaultIndexCreate(
                    databaseKey,
                    create.Index.Name,
                    await ApplyDefaultIndexCreateAsync(conn, create.Index, cancellationToken).ConfigureAwait(false),
                    new DefaultIndexBuilt(databaseKey, create.Index.Name, create.Rows, timeProvider.GetElapsedTime(started))),
                DefaultIndexDrop drop => CompleteDefaultIndexDrop(
                    databaseKey,
                    await ApplyDefaultIndexDropAsync(conn, drop.Name, cancellationToken).ConfigureAwait(false),
                    new DefaultIndexDropped(databaseKey, drop.Name, timeProvider.GetElapsedTime(started))),
                DefaultIndexesInPlace done => done,
                StorageFailure f => f,
            };
        }
    }

    private DefaultIndexStepOutcome CompleteDefaultIndexCreate(
        string databaseKey,
        string indexName,
        SqliteWriteOutcome written,
        DefaultIndexStepOutcome applied)
    {
        if (written is int)
        {
            if (DefaultIndexes.IsCreatedAtAutoIndex(indexName, out var collection))
            {
                _createdAtIndexRequests.TryRemove((databaseKey, collection), out _);
            }

            InvalidateCatalog(databaseKey);
        }

        return ToStepOutcome(written, applied);
    }

    private DefaultIndexStepOutcome CompleteDefaultIndexDrop(
        string databaseKey,
        SqliteWriteOutcome written,
        DefaultIndexStepOutcome applied)
    {
        if (written is int)
        {
            InvalidateCatalog(databaseKey);
        }

        return ToStepOutcome(written, applied);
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

    private async ValueTask<DefaultIndexPlanOutcome> PlanDefaultIndexChangeAsync(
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
            Dictionary<string, CollectionDefinition> schemas => await SurveyDeclaredIndexesAsync(conn, schemas, blocked, CompactStorageEnabled, cancellationToken).ConfigureAwait(false) switch
            {
                DeclaredIndexRebuild rebuild => rebuild,
                DeclaredIndexesSound sound => await PlanDefaultIndexChangeAsync(conn, databaseKey, schemas, sound.Unrepairable, maxRows, rowCounts, cancellationToken).ConfigureAwait(false),
                StorageFailure f => f,
            },
            StorageFailure f => f,
        };
    }

    private async ValueTask<DefaultIndexPlanOutcome> PlanDefaultIndexChangeAsync(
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

    private async ValueTask<DefaultIndexPlanOutcome> PlanDefaultIndexChangeAsync(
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
            var schema = catalog.Schemas[collection];
            var includeCreatedAt = DefaultIndexes.CreatedAtFor(schema) is { } createdCandidate
                && (catalog.Present.Contains(createdCandidate.Name) || IsCreatedAtIndexRequested(databaseKey, collection));
            foreach (var index in DefaultIndexes.For(schema, includeCreatedAt))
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

    internal void MaybeRequestCreatedAtIndex(string databaseKey, string collectionName, QueryRequest request)
    {
        if (string.Equals(databaseKey, SystemDatabaseKey, StringComparison.Ordinal) || !ReferencesCreatedAt(request))
        {
            return;
        }

        RequestCreatedAtIndex(databaseKey, collectionName);
    }

    private static bool ReferencesCreatedAt(QueryRequest request)
    {
        if (request.Sort is { Count: > 0 } sort)
        {
            for (var i = 0; i < sort.Count; i++)
            {
                if (string.Equals(sort[i].Field, "createdAt", StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        return request.Where is not null && FilterReferencesCreatedAt(request.Where);
    }

    private static bool FilterReferencesCreatedAt(FilterNode node)
    {
        if (string.Equals(node.Field, "createdAt", StringComparison.Ordinal))
        {
            return true;
        }

        if (node.Fields is { Count: > 0 } fields)
        {
            for (var i = 0; i < fields.Count; i++)
            {
                if (string.Equals(fields[i], "createdAt", StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }

        if (node.Children is { Count: > 0 } children)
        {
            for (var i = 0; i < children.Count; i++)
            {
                if (FilterReferencesCreatedAt(children[i]))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
