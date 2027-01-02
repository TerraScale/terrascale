using Microsoft.Data.Sqlite;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private const string FtsRowidLinkedMetaKey = "fts_rowid_linked";

    private const string SetNullRepairedMetaKey = "fts_set_null_repaired";

    private const long CurrentSchemaVersion = 2;

    private static readonly (string CountSql, string AlterSql)[] AddedColumns =
    [
        (ReplicationSchema.SupersededColumnCountSql, ReplicationSchema.AddSupersededColumnSql),
        (ReplicationSchema.CollectionVersionColumnCountSql, ReplicationSchema.AddCollectionVersionColumnsSql),
        (ReplicationSchema.DeferredNextAttemptColumnCountSql, ReplicationSchema.AddDeferredNextAttemptColumnSql),
        (ReplicationSchema.DeferredWaitKeyColumnCountSql, ReplicationSchema.AddDeferredWaitKeyColumnSql),
        (ReplicationSchema.DeferredRetriesColumnCountSql, ReplicationSchema.AddDeferredRetriesColumnSql),
        .. EpochColumns("_ts_oplog"),
        .. EpochColumns("_ts_deferred_ops"),
        .. EpochColumns("_ts_dead_letters"),
    ];

    private static readonly (string CountSql, string AlterSql)[] PlatformAddedColumns =
    [
        (ReplicationSchema.TombstoneQueuedColumnCountSql, ReplicationSchema.AddTombstoneQueuedColumnSql),
    ];

    private static (string CountSql, string AlterSql)[] EpochColumns(string table) =>
    [
        (ReplicationSchema.EpochColumnCountSql(table, "epoch_hlc"), ReplicationSchema.AddEpochColumnSql(table, "epoch_hlc", "INTEGER")),
        (ReplicationSchema.EpochColumnCountSql(table, "epoch_origin"), ReplicationSchema.AddEpochColumnSql(table, "epoch_origin", "TEXT")),
    ];

    private async ValueTask<StorageFailure?> RunMigrationsAsync(SqliteConnection conn, bool isPlatform, CancellationToken cancellationToken)
    {
        if (await MigrateSchemaAsync(conn, isPlatform, cancellationToken).ConfigureAwait(false) is { } migrationFailure)
        {
            return migrationFailure;
        }

        if (await RollbackSafeParkedAttemptsIfNeededAsync(conn, cancellationToken).ConfigureAwait(false) is { } attemptsFailure)
        {
            return attemptsFailure;
        }

        if (!isPlatform)
        {
            return null;
        }

        if (await QueueUncoveredRemoteTombstonesAsync(conn, cancellationToken).ConfigureAwait(false) is { } seedFailure)
        {
            return seedFailure;
        }

        if (await TryGivenUpDeletesAgainAsync(conn, cancellationToken).ConfigureAwait(false) is { } againFailure)
        {
            return againFailure;
        }

        if (await LoadPendingRemoteDeletesAsync(conn, cancellationToken).ConfigureAwait(false) is { } loadFailure)
        {
            return loadFailure;
        }

        return await LoadBacklogRegistryAsync(conn, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<SqliteStorageFailure?> PrepareSnapshotSchemaAsync(SqliteConnection conn, CancellationToken cancellationToken, bool isPlatform = false)
    {
        var bootstrap = isPlatform
            ? $"{SchemaCompiler.BootstrapSql}\n{SchemaCatalogCache.BootstrapSql}\n{ReplicationSchema.BootstrapSql}\n{ReplicationSchema.PlatformBootstrapSql}"
            : $"{SchemaCompiler.BootstrapSql}\n{SchemaCatalogCache.BootstrapSql}\n{ReplicationSchema.BootstrapSql}";
        var boot = await SqliteAdapter.ExecuteAsync(conn, null, bootstrap, [], cancellationToken).ConfigureAwait(false);
        var failure = MapReplicationWriteFailure(boot)
            ?? await MigrateSchemaAsync(conn, isPlatform, cancellationToken).ConfigureAwait(false)
            ?? await RepairSetNullIndexesAsync(conn, cancellationToken).ConfigureAwait(false);
        return failure is { } failed ? new SqliteStorageFailure(failed.Detail) : null;
    }

    private static async ValueTask<StorageFailure?> MigrateSchemaAsync(SqliteConnection conn, bool isPlatform, CancellationToken cancellationToken)
    {
        var versionRead = await SqliteAdapter.ScalarAsync(conn, transaction: null, "PRAGMA user_version;", [], cancellationToken).ConfigureAwait(false);
        if (MapScalarFailure(versionRead) is { } versionFailure)
        {
            return versionFailure;
        }

        var schemaVersion = versionRead is SqliteScalarValue { Value: long parsedVersion } ? parsedVersion : 0L;
        if (schemaVersion >= CurrentSchemaVersion)
        {
            return null;
        }

        if (schemaVersion < 1 && await MigrateInitialSchemaAsync(conn, isPlatform, cancellationToken).ConfigureAwait(false) is { } initialFailure)
        {
            return initialFailure;
        }

        return await MigrateCollectionIndexesAsync(conn, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<StorageFailure?> MigrateInitialSchemaAsync(SqliteConnection conn, bool isPlatform, CancellationToken cancellationToken)
    {
        for (var i = 0; i < AddedColumns.Length; i++)
        {
            if (await EnsureColumnAsync(conn, AddedColumns[i].CountSql, AddedColumns[i].AlterSql, cancellationToken).ConfigureAwait(false) is { } columnFailure)
            {
                return columnFailure;
            }
        }

        if (isPlatform)
        {
            for (var i = 0; i < PlatformAddedColumns.Length; i++)
            {
                if (await EnsureColumnAsync(conn, PlatformAddedColumns[i].CountSql, PlatformAddedColumns[i].AlterSql, cancellationToken).ConfigureAwait(false) is { } columnFailure)
                {
                    return columnFailure;
                }
            }
        }

        return await RelinkFtsRowidsAsync(conn, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<StorageFailure?> RollbackSafeParkedAttemptsIfNeededAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        var probe = await SqliteAdapter.ScalarAsync(
            conn,
            transaction: null,
            "SELECT 1 FROM _ts_deferred_ops WHERE attempts >= 0 LIMIT 1;",
            [],
            cancellationToken).ConfigureAwait(false);
        if (MapScalarFailure(probe) is { } probeFailure)
        {
            return probeFailure;
        }

        if (probe is SqliteScalarValue { Value: null or DBNull })
        {
            return null;
        }

        return MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(
            conn,
            transaction: null,
            ReplicationSchema.RollbackSafeParkedAttemptsSql,
            [("@attempts", RollbackSafeParkAttempts)],
            cancellationToken).ConfigureAwait(false));
    }

    private readonly record struct UnqueuedTombstone(string DatabaseKey, long Hlc, string OriginNode, string OpId);

    private async ValueTask<StorageFailure?> QueueUncoveredRemoteTombstonesAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        var loaded = await SqliteAdapter.QueryAsync(
            conn,
            transaction: null,
            ReplicationSchema.UnqueuedRemoteTombstonesSql,
            [("@self", nodeId)],
            static reader => new UnqueuedTombstone(reader.GetString(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3)),
            cancellationToken).ConfigureAwait(false);
        if (loaded is not IReadOnlyList<UnqueuedTombstone> tombstones)
        {
            return loaded switch
            {
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
                IReadOnlyList<UnqueuedTombstone> => null,
            };
        }

        if (tombstones.Count == 0)
        {
            return null;
        }

        var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
        await using var tx = conn.BeginTransaction();
        StorageFailure? failure = null;
        for (var i = 0; failure is null && i < tombstones.Count; i++)
        {
            var tombstone = tombstones[i];
            if (!DatabaseExists(tombstone.DatabaseKey))
            {
                continue;
            }

            failure = MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(
                conn,
                tx,
                ReplicationSchema.SeedPendingDatabaseDeleteSql,
                [("@key", tombstone.DatabaseKey), ("@opId", tombstone.OpId), ("@hlc", tombstone.Hlc), ("@origin", tombstone.OriginNode), ("@now", now)],
                cancellationToken).ConfigureAwait(false));
        }

        failure ??= MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(conn, tx, ReplicationSchema.MarkRemoteTombstonesQueuedSql, [("@self", nodeId)], cancellationToken).ConfigureAwait(false));
        if (failure is { } writeFailure)
        {
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return writeFailure;
        }

        return MapReplicationWriteFailure(await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false));
    }

    private async ValueTask<StorageFailure?> LoadPendingRemoteDeletesAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        var loaded = await SqliteAdapter.QueryAsync(
            conn,
            transaction: null,
            "SELECT database_key, hlc FROM _ts_pending_db_deletes WHERE seeded <= 0;",
            [],
            static reader => (Key: reader.GetString(0), Hlc: reader.GetInt64(1)),
            cancellationToken).ConfigureAwait(false);
        switch (loaded)
        {
            case IReadOnlyList<(string Key, long Hlc)> rows:
                for (var i = 0; i < rows.Count; i++)
                {
                    var (key, hlc) = rows[i];
                    _pendingRemoteDeletes.AddOrUpdate(key, hlc, (_, known) => Math.Max(known, hlc));
                }

                return null;
            case SqliteBusy b:
                return new StorageFailure(b.Detail);
            case SqliteStorageFailure f:
                return new StorageFailure(f.Detail);
        }

        return null;
    }

    private static StorageFailure? MapScalarFailure(SqliteScalarOutcome outcome) => outcome switch
    {
        SqliteScalarValue => null,
        SqliteUniqueViolation u => new StorageFailure(u.Detail),
        SqliteForeignKeyViolation fk => new StorageFailure(fk.Detail),
        SqliteConstraintViolation c => new StorageFailure(c.Detail),
        SqliteBusy b => new StorageFailure(b.Detail),
        SqliteStorageFailure f => new StorageFailure(f.Detail),
    };

    private static async ValueTask<StorageFailure?> EnsureColumnAsync(SqliteConnection conn, string countSql, string alterSql, CancellationToken cancellationToken)
    {
        var present = await SqliteAdapter.ScalarAsync(conn, transaction: null, countSql, [], cancellationToken).ConfigureAwait(false);
        return present switch
        {
            SqliteScalarValue { Value: long count } when count > 0 => null,
            SqliteScalarValue => MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(conn, transaction: null, alterSql, [], cancellationToken).ConfigureAwait(false)),
            SqliteUniqueViolation u => new StorageFailure(u.Detail),
            SqliteForeignKeyViolation fk => new StorageFailure(fk.Detail),
            SqliteConstraintViolation c => new StorageFailure(c.Detail),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static ValueTask<StorageFailure?> RelinkFtsRowidsAsync(SqliteConnection conn, CancellationToken cancellationToken) =>
        RepairSearchIndexesAsync(conn, FtsRowidLinkedMetaKey, cancellationToken);

    private static ValueTask<StorageFailure?> RepairSetNullIndexesAsync(SqliteConnection conn, CancellationToken cancellationToken) =>
        RepairSearchIndexesAsync(conn, SetNullRepairedMetaKey, cancellationToken);

    private static async ValueTask<StorageFailure?> RepairSearchIndexesAsync(SqliteConnection conn, string markerKey, CancellationToken cancellationToken)
    {
        var marker = await ReadMetaLongAsync(conn, null, markerKey, cancellationToken).ConfigureAwait(false);
        if (marker is StorageFailure readFailure) { return readFailure; }
        if (marker is long value && value == 1) { return null; }
        if (!SqliteAdapter.TryBeginImmediate(conn, out var opened, out var refused)) { return refused; }

        await using var tx = opened;
        var loaded = await LoadCatalogSnapshotAsync(conn, tx, cancellationToken).ConfigureAwait(false);
        var failure = loaded switch
        {
            Dictionary<string, CollectionDefinition> schemas =>
                MapReplicationWriteFailure(await FtsIndex.RepairAsync(conn, tx, schemas.Values, markerKey == FtsRowidLinkedMetaKey, cancellationToken).ConfigureAwait(false)),
            StorageFailure f => f,
        };
        if (failure is { } failed) { return failed; }

        var stamped = await WriteMetaAsync(conn, tx, markerKey, "1", cancellationToken).ConfigureAwait(false);
        return MapReplicationWriteFailure(stamped) ?? MapReplicationWriteFailure(await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false));
    }
}
