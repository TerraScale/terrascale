using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public readonly record struct DbCreatedEmpty(string DatabaseKey);

public readonly union CreateEmptyDatabaseOutcome(DbCreatedEmpty, DbAlreadyLocal, StorageFailure);

public readonly record struct LocalCopyDiscarded(string DatabaseKey);

public readonly record struct LocalCopyBusy(string DatabaseKey, int ActiveReaders);

public readonly record struct LocalCopyKept(string DatabaseKey);

public readonly union DiscardLocalCopyOutcome(LocalCopyDiscarded, LocalCopyKept, LocalCopyBusy, StorageFailure);

public sealed partial class DocumentEngine
{
    private Func<string, CancellationToken, ValueTask<StorageFailure?>>? _newFileGuard;

    public void SetNewFileGuard(Func<string, CancellationToken, ValueTask<StorageFailure?>> guard) => Volatile.Write(ref _newFileGuard, guard);

    private async ValueTask<SqliteOpenOutcome?> RefuseNewFileAsync(string databaseKey, CancellationToken cancellationToken) =>
        IsPlatformDatabaseKey(databaseKey) || Volatile.Read(ref _newFileGuard) is not { } guard
            ? null
            : await guard(databaseKey, cancellationToken).ConfigureAwait(false) switch
            {
                null => null,
                { Kind: StorageContended } busy => new SqliteBusy(busy.Detail),
                { } refused => new SqliteStorageFailure(refused.Detail),
            };

    public ValueTask<CreateEmptyDatabaseOutcome> CreateEmptyDatabaseAsync(string databaseKey, CancellationToken cancellationToken = default) =>
        CreateEmptyDatabaseAsync(databaseKey, deletesSeen: null, cancellationToken);

    public long DatabaseDeletesSeen(string databaseKey) => TombstoneEpoch(databaseKey);

    public async ValueTask<CreateEmptyDatabaseOutcome> CreateEmptyDatabaseAsync(string databaseKey, long? deletesSeen, CancellationToken cancellationToken = default)
    {
        if (!Identifiers.IsValidDatabaseKey(databaseKey))
        {
            return new StorageFailure(InvalidDatabaseKey(databaseKey).Detail);
        }

        if (await SettleOwnDeleteAsync(databaseKey, cancellationToken).ConfigureAwait(false) is { } unsettled)
        {
            return unsettled;
        }

        await using var lease = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        if (deletesSeen is { } seen && TombstoneEpoch(databaseKey) != seen)
        {
            return StorageFailure.Busy($"Database '{databaseKey}' was deleted while its local file was about to be created.");
        }

        var path = DatabasePath(databaseKey);
        if (_hot.IsHot(databaseKey) || File.Exists(path))
        {
            return AnnounceCreated(databaseKey, deletesSeen, new DbAlreadyLocal(databaseKey));
        }

        if (EnsureParentDirectory(path) is { } directoryFailure)
        {
            return new StorageFailure(directoryFailure.Detail);
        }

        var opened = await SqliteAdapter.OpenAsync(path, cancellationToken).ConfigureAwait(false);
        SqliteOpenOutcome booted = opened switch
        {
            SqliteConnection conn => await BootstrapConnectionAsync(conn, new PendingAdmission(databaseKey, path, Hydrated: false, Fresh: true), cancellationToken).ConfigureAwait(false),
            SqliteBusy b => b,
            SqliteStorageFailure f => f,
        };
        return booted switch
        {
            SqliteConnection conn => AnnounceCreated(databaseKey, deletesSeen, await CloseCreatedAsync(conn, databaseKey).ConfigureAwait(false)),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private CreateEmptyDatabaseOutcome AnnounceCreated(string databaseKey, long? deletesSeen, CreateEmptyDatabaseOutcome created)
    {
        if (deletesSeen is null)
        {
            Raise(Volatile.Read(ref _createdListeners), databaseKey, new DatabaseCreatedEvent(databaseKey));
        }

        return created;
    }

    public async ValueTask<DiscardLocalCopyOutcome> DiscardLocalCopyAsync(string databaseKey, Func<bool> stillUnwanted, CancellationToken cancellationToken = default)
    {
        if (!Identifiers.IsValidDatabaseKey(databaseKey) || IsPlatformDatabaseKey(databaseKey))
        {
            return new StorageFailure(InvalidDatabaseKey(databaseKey).Detail);
        }

        await using var lease = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        if (!stillUnwanted())
        {
            return new LocalCopyKept(databaseKey);
        }

        var exclusive = await BeginExclusiveAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        if (!exclusive.Acquired)
        {
            return new LocalCopyBusy(databaseKey, exclusive.ActiveReaders);
        }

        RemoveLocalDatabaseFiles(databaseKey, HotState.Unknown);
        ForgetReplicationBacklog(databaseKey);
        return new LocalCopyDiscarded(databaseKey);
    }

    private static async ValueTask<CreateEmptyDatabaseOutcome> CloseCreatedAsync(SqliteConnection conn, string databaseKey)
    {
        await conn.DisposeAsync().ConfigureAwait(false);
        return new DbCreatedEmpty(databaseKey);
    }

    public async ValueTask<DeleteDatabaseOutcome> DeleteDatabaseAsync(string databaseKey, CancellationToken cancellationToken = default)
    {
        if (!Identifiers.IsValidDatabaseKey(databaseKey))
        {
            return new StorageFailure(InvalidDatabaseKey(databaseKey).Detail);
        }

        if (RefusesLocalWrite(databaseKey))
        {
            return StorageFailure.Retiring;
        }

        long hlc;
        await using (await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false))
        {
            var exclusive = await BeginExclusiveAsync(databaseKey, cancellationToken, discard: true).ConfigureAwait(false);
            if (!exclusive.Acquired)
            {
                return new DatabaseBusy(databaseKey, exclusive.ActiveReaders);
            }

            var removed = false;
            try
            {
                var recorded = IsPlatformDatabaseKey(databaseKey)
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
                ForgetReplicationBacklog(databaseKey);
                removed = true;
            }
            finally
            {
                if (!removed)
                {
                    EndExclusive(exclusive);
                }
            }

            RaiseDatabaseDeleted(new DatabaseDeletedEvent(databaseKey, hlc, Remote: false));
        }

        return new DatabaseDeleted(databaseKey);
    }

    public async ValueTask<DatabaseTombstoneOutcome> GetDatabaseTombstoneAsync(string databaseKey, CancellationToken cancellationToken = default)
    {
        if (IsPlatformDatabaseKey(databaseKey))
        {
            return new DatabaseTombstoneMissing(databaseKey);
        }

        if (_hot.Peek(SystemDatabaseKey) is { State: HotState.Hot } slot && slot.Tombstones is { } cached)
        {
            return cached.TryGetValue(databaseKey, out var found)
                ? found
                : new DatabaseTombstoneMissing(databaseKey);
        }

        if (_hot.Peek(SystemDatabaseKey) is null && !File.Exists(DatabasePath(SystemDatabaseKey)))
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

    private async ValueTask<DatabaseTombstoneOutcome> RunReadTombstoneAsync(SqliteConnection conn, string databaseKey, CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var systemSlot = _hot.Peek(SystemDatabaseKey);
            var version = systemSlot?.TombstoneVersion ?? 0;
            var rows = await SqliteAdapter.QueryAsync(
                conn,
                transaction: null,
                "SELECT database_key, hlc, origin_node FROM _ts_db_tombstones;",
                [],
                static reader => new DatabaseTombstone(reader.GetString(0), reader.GetInt64(1), reader.GetString(2)),
                cancellationToken).ConfigureAwait(false);
            return rows switch
            {
                IReadOnlyList<DatabaseTombstone> all => InstallAndLookupTombstone(systemSlot, version, all, databaseKey),
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
    }

    private static DatabaseTombstoneOutcome InstallAndLookupTombstone(
        DbLeaseSlot? systemSlot,
        long expectedVersion,
        IReadOnlyList<DatabaseTombstone> all,
        string databaseKey)
    {
        var map = new ConcurrentDictionary<string, DatabaseTombstone>(StringComparer.Ordinal);
        for (var i = 0; i < all.Count; i++)
        {
            map[all[i].DatabaseKey] = all[i];
        }

        systemSlot?.TryInstallTombstones(expectedVersion, map);
        return map.TryGetValue(databaseKey, out var found)
            ? found
            : new DatabaseTombstoneMissing(databaseKey);
    }

    private async ValueTask<PeerCursorOutcome> RecordDatabaseTombstoneAsync(string databaseKey, CancellationToken cancellationToken)
    {
        BumpTombstoneEpoch(databaseKey);
        await using var lease = await _gates.AcquireAsync(SystemDatabaseKey, cancellationToken).ConfigureAwait(false);
        var openOutcome = await OpenAndBootstrapLockedAsync(SystemDatabaseKey, cancellationToken).ConfigureAwait(false);
        PeerCursorOutcome recorded = openOutcome switch
        {
            SqliteConnection conn => await WriteTombstoneOpAsync(conn, databaseKey, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure($"Recording the deletion tombstone for '{databaseKey}' failed: {b.Detail}"),
            SqliteStorageFailure f => new StorageFailure($"Recording the deletion tombstone for '{databaseKey}' failed: {f.Detail}"),
        };
        BumpTombstoneEpoch(databaseKey);
        return recorded;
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
                int rows => OnLocalTombstoneCommitted(databaseKey, recorded, rows),
                SqliteUniqueViolation u => new StorageFailure(u.Detail),
                SqliteForeignKeyViolation fk => new StorageFailure(fk.Detail),
                SqliteConstraintViolation c => new StorageFailure(c.Detail),
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
    }

    private PeerCursorOutcome OnLocalTombstoneCommitted(string databaseKey, OpLogEntry recorded, int rows)
    {
        BumpDatabaseWriteEpoch(SystemDatabaseKey);
        if (_hot.Peek(SystemDatabaseKey) is { } systemSlot)
        {
            systemSlot.UpsertTombstone(databaseKey, recorded.Hlc, nodeId);
            systemSlot.UpdateOriginWatermark(nodeId, recorded.Seq, recorded.Hlc);
        }

        return RaiseLocalCommit(SystemDatabaseKey, [recorded], rows, 0L) switch
        {
            int => recorded.Hlc,
            SqliteUniqueViolation u => new StorageFailure(u.Detail),
            SqliteForeignKeyViolation fk => new StorageFailure(fk.Detail),
            SqliteConstraintViolation c => new StorageFailure(c.Detail),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }
    public long GetCachedTombstoneHlc(string databaseKey) =>
        _hot.Peek(SystemDatabaseKey)?.Tombstones is { } known && known.TryGetValue(databaseKey, out var tombstone) ? tombstone.Hlc : 0;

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
