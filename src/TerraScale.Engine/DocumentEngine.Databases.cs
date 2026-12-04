using Microsoft.Data.Sqlite;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    public async ValueTask<DeleteDatabaseOutcome> DeleteDatabaseAsync(string databaseKey, CancellationToken cancellationToken = default)
    {
        if (!Identifiers.IsValidDatabaseKey(databaseKey))
        {
            return new StorageFailure(InvalidDatabaseKey(databaseKey).Detail);
        }

        long hlc;
        await using (await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false))
        {
            var exclusive = await BeginExclusiveAsync(databaseKey, cancellationToken).ConfigureAwait(false);
            if (!exclusive.Acquired)
            {
                return new DatabaseBusy(databaseKey, exclusive.ActiveReaders);
            }

            var removed = false;
            try
            {
                var recorded = string.Equals(databaseKey, SystemDatabaseKey, StringComparison.Ordinal)
                    ? 0L
                    : await RecordDatabaseTombstoneAsync(databaseKey, cancellationToken).ConfigureAwait(false);
                var failure = recorded switch
                {
                    long => (StorageFailure?)null,
                    StorageFailure f => f,
                };
                if (failure is { } tombstoneFailure)
                {
                    return tombstoneFailure;
                }

                hlc = recorded switch
                {
                    long value => value,
                    StorageFailure => 0L,
                };
                RemoveLocalDatabaseFiles(databaseKey, HotState.Unknown);
                removed = true;
            }
            finally
            {
                if (!removed)
                {
                    EndExclusive(exclusive);
                }
            }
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

    private async ValueTask<PeerCursorOutcome> RecordDatabaseTombstoneAsync(string databaseKey, CancellationToken cancellationToken)
    {
        await using var lease = await _gates.AcquireAsync(SystemDatabaseKey, cancellationToken).ConfigureAwait(false);
        var openOutcome = await OpenAndBootstrapLockedAsync(SystemDatabaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            SqliteConnection conn => await WriteTombstoneOpAsync(conn, databaseKey, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure($"Recording the deletion tombstone for '{databaseKey}' failed: {b.Detail}"),
            SqliteStorageFailure f => new StorageFailure($"Recording the deletion tombstone for '{databaseKey}' failed: {f.Detail}"),
        };
    }

    private async ValueTask<PeerCursorOutcome> WriteTombstoneOpAsync(SqliteConnection conn, string databaseKey, CancellationToken cancellationToken)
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
                now,
                timeProvider);
            await using var tx = conn.BeginTransaction();
            var tombstone = await SqliteAdapter.ExecuteAsync(
                conn,
                tx,
                ReplicationSchema.UpsertTombstoneSql,
                [("@key", databaseKey), ("@hlc", entry.Hlc), ("@origin", nodeId), ("@at", now)],
                cancellationToken).ConfigureAwait(false);
            if (MapReplicationWriteFailure(tombstone) is { } tombstoneFailure)
            {
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                return tombstoneFailure;
            }

            var appended = await OpLogWriter.AppendAsync(conn, tx, entry, now, cancellationToken).ConfigureAwait(false);
            var appendFailure = appended switch
            {
                OpLogEntry => (StorageFailure?)null,
                SqliteUniqueViolation u => new StorageFailure(u.Detail),
                SqliteForeignKeyViolation fk => new StorageFailure(fk.Detail),
                SqliteConstraintViolation c => new StorageFailure(c.Detail),
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
            if (appendFailure is { } failedAppend)
            {
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                return failedAppend;
            }

            var recorded = appended switch
            {
                OpLogEntry written => written,
                SqliteUniqueViolation => entry,
                SqliteForeignKeyViolation => entry,
                SqliteConstraintViolation => entry,
                SqliteBusy => entry,
                SqliteStorageFailure => entry,
            };
            var commit = await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false);
            return commit switch
            {
                int rows => RaiseLocalCommit(SystemDatabaseKey, [recorded], rows) switch
                {
                    int => recorded.Hlc,
                    SqliteUniqueViolation u => new StorageFailure(u.Detail),
                    SqliteForeignKeyViolation fk => new StorageFailure(fk.Detail),
                    SqliteConstraintViolation c => new StorageFailure(c.Detail),
                    SqliteBusy b => new StorageFailure(b.Detail),
                    SqliteStorageFailure f => new StorageFailure(f.Detail),
                },
                SqliteUniqueViolation u => new StorageFailure(u.Detail),
                SqliteForeignKeyViolation fk => new StorageFailure(fk.Detail),
                SqliteConstraintViolation c => new StorageFailure(c.Detail),
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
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
            var eligible = !DatabaseExists(databaseKey)
                || await ReadLocalMaxHlcLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false) switch
                {
                    long maxHlc => maxHlc <= tombstoneHlc,
                    StorageFailure => false,
                };
            if (eligible)
            {
                var exclusive = await BeginExclusiveAsync(databaseKey, cancellationToken).ConfigureAwait(false);
                if (exclusive.Acquired)
                {
                    try
                    {
                        RemoveLocalDatabaseFiles(databaseKey, HotState.Unknown);
                        deleted = true;
                    }
                    finally
                    {
                        if (!deleted)
                        {
                            EndExclusive(exclusive);
                        }
                    }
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

    public ValueTask<PeerCursorOutcome> GetTombstoneHlcAsync(string databaseKey, CancellationToken cancellationToken = default) =>
        string.Equals(databaseKey, SystemDatabaseKey, StringComparison.Ordinal)
            ? ValueTask.FromResult<PeerCursorOutcome>(0L)
            : ReadTombstoneHlcAsync(databaseKey, cancellationToken);

    private async ValueTask<PeerCursorOutcome> ReadTombstoneHlcAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var tombstone = await GetDatabaseTombstoneAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return tombstone switch
        {
            DatabaseTombstone found => found.Hlc,
            DatabaseTombstoneMissing => 0L,
            StorageFailure failure => failure,
        };
    }
}
