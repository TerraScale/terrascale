using Microsoft.Data.Sqlite;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    public async ValueTask<DatabaseDeleted> DeleteDatabaseAsync(string databaseKey, CancellationToken cancellationToken = default)
    {
        await using (await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false))
        {
            RemoveLocalDatabaseFiles(databaseKey, HotState.Unknown);
        }

        var hlc = 0L;
        if (!string.Equals(databaseKey, SystemDatabaseKey, StringComparison.Ordinal))
        {
            hlc = await RecordDatabaseTombstoneAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        }

        RaiseDatabaseDeleted(new DatabaseDeletedEvent(databaseKey, hlc, Remote: false));
        return new DatabaseDeleted(databaseKey);
    }

    public async ValueTask<DatabaseTombstoneOutcome> GetDatabaseTombstoneAsync(string databaseKey, CancellationToken cancellationToken = default)
    {
        if (string.Equals(databaseKey, SystemDatabaseKey, StringComparison.Ordinal) || !File.Exists(DatabasePath(SystemDatabaseKey)))
        {
            return new DatabaseTombstoneMissing(databaseKey);
        }

        var openOutcome = await OpenAndBootstrapAsync(SystemDatabaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            SqliteConnection conn => await RunReadTombstoneAsync(conn, databaseKey, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<DatabaseTombstoneOutcome> RunReadTombstoneAsync(SqliteConnection conn, string databaseKey, CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var rows = await SqliteAdapter.QueryAsync(
                conn,
                transaction: null,
                "SELECT hlc, origin_node FROM _ts_db_tombstones WHERE database_key = @key LIMIT 1;",
                [("@key", databaseKey)],
                reader => new DatabaseTombstone(databaseKey, reader.GetInt64(0), reader.GetString(1)),
                cancellationToken).ConfigureAwait(false);
            return rows switch
            {
                IReadOnlyList<DatabaseTombstone> found when found.Count > 0 => found[0],
                IReadOnlyList<DatabaseTombstone> => new DatabaseTombstoneMissing(databaseKey),
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
    }

    private async ValueTask<long> RecordDatabaseTombstoneAsync(string databaseKey, CancellationToken cancellationToken)
    {
        await using var lease = await _gates.AcquireAsync(SystemDatabaseKey, cancellationToken).ConfigureAwait(false);
        var openOutcome = await OpenAndBootstrapLockedAsync(SystemDatabaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            SqliteConnection conn => await WriteTombstoneOpAsync(conn, databaseKey, cancellationToken).ConfigureAwait(false),
            SqliteBusy => 0L,
            SqliteStorageFailure => 0L,
        };
    }

    private async ValueTask<long> WriteTombstoneOpAsync(SqliteConnection conn, string databaseKey, CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
            var entry = OpLogWriter.CreateLocal(
                nodeId,
                Clock.Next(),
                OpLogKinds.DatabaseDelete,
                OpLogKinds.DatabaseDeleteCollection,
                null,
                EngineJson.SerializeDatabaseDelete(new DatabaseDeletePayload(databaseKey)),
                now);
            await using var tx = conn.BeginTransaction();
            var tombstone = await SqliteAdapter.ExecuteAsync(
                conn,
                tx,
                ReplicationSchema.UpsertTombstoneSql,
                [("@key", databaseKey), ("@hlc", entry.Hlc), ("@origin", nodeId), ("@at", now)],
                cancellationToken).ConfigureAwait(false);
            if (MapReplicationWriteFailure(tombstone) is not null)
            {
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                return 0L;
            }

            var appended = await OpLogWriter.AppendAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false);
            var recorded = appended switch
            {
                OpLogEntry written => written,
                SqliteUniqueViolation => null,
                SqliteForeignKeyViolation => null,
                SqliteConstraintViolation => null,
                SqliteBusy => null,
                SqliteStorageFailure => (OpLogEntry?)null,
            };
            if (recorded is null)
            {
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                return 0L;
            }

            var commit = await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false);
            return commit switch
            {
                int rows => RaiseLocalCommit(SystemDatabaseKey, [recorded], rows) is int ? recorded.Hlc : 0L,
                SqliteUniqueViolation => 0L,
                SqliteForeignKeyViolation => 0L,
                SqliteConstraintViolation => 0L,
                SqliteBusy => 0L,
                SqliteStorageFailure => 0L,
            };
        }
    }

    private async ValueTask ApplyRemoteDatabaseDeletesAsync(IReadOnlyList<OpLogEntry> applied, CancellationToken cancellationToken)
    {
        for (var i = 0; i < applied.Count; i++)
        {
            var entry = applied[i];
            if (!string.Equals(entry.Kind, OpLogKinds.DatabaseDelete, StringComparison.Ordinal))
            {
                continue;
            }

            var parsed = EngineJson.ParseDatabaseDelete(entry.Payload);
            var target = parsed switch
            {
                DatabaseDeletePayload payload => payload.DatabaseKey,
                JsonParseFailed => null,
            };
            if (target is { } databaseKey && !string.Equals(databaseKey, SystemDatabaseKey, StringComparison.Ordinal))
            {
                await DeleteDatabaseIfNotNewerAsync(databaseKey, entry.Hlc, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async ValueTask DeleteDatabaseIfNotNewerAsync(string databaseKey, long tombstoneHlc, CancellationToken cancellationToken)
    {
        var deleted = false;
        await using (await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false))
        {
            if (!File.Exists(DatabasePath(databaseKey)))
            {
                RemoveLocalDatabaseFiles(databaseKey, HotState.Unknown);
                deleted = true;
            }
            else
            {
                var newest = await ReadLocalMaxHlcLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
                if (newest is long maxHlc && maxHlc <= tombstoneHlc)
                {
                    RemoveLocalDatabaseFiles(databaseKey, HotState.Unknown);
                    deleted = true;
                }
            }
        }

        if (deleted)
        {
            RaiseDatabaseDeleted(new DatabaseDeletedEvent(databaseKey, tombstoneHlc, Remote: true));
        }
    }

    private async ValueTask<PeerCursorOutcome> ReadLocalMaxHlcLockedAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var openOutcome = await OpenAndBootstrapLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            SqliteConnection conn => await RunReadMaxHlcAsync(conn, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<PeerCursorOutcome> RunReadMaxHlcAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var stats = await ReadOpLogStatsAsync(conn, cancellationToken).ConfigureAwait(false);
            return stats switch
            {
                OpLogStats s => s.MaxHlc,
                StorageFailure f => f,
            };
        }
    }

    private async ValueTask<long> ReadTombstoneHlcAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var tombstone = await GetDatabaseTombstoneAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return tombstone switch
        {
            DatabaseTombstone found => found.Hlc,
            DatabaseTombstoneMissing => 0L,
            StorageFailure => 0L,
        };
    }
}
