using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private const int PendingDeleteBatch = 64;

    private const string PendingDeleteColumns = "database_key, op_id, hlc, origin_node, attempts, first_attempt_at, seeded";

    private const string RemoteDeleteProbeSql = """
        SELECT COALESCE((SELECT MAX(hlc) FROM _ts_oplog), 0),
               EXISTS (SELECT 1 FROM _ts_oplog WHERE hlc <= @tombstone AND superseded = 0),
               COALESCE((SELECT CAST(value AS INTEGER) FROM _ts_meta WHERE key = @restored), 0),
               COALESCE((SELECT CAST(value AS INTEGER) FROM _ts_meta WHERE key = @epoch), 0);
        """;

    private const string DeletePendingRowSql = "DELETE FROM _ts_pending_db_deletes WHERE database_key = @key AND hlc = @hlc;";

    private readonly SemaphoreSlim _pendingDeletesGate = new(1, 1);

    private readonly ConcurrentDictionary<string, long> _pendingRemoteDeletes = new(StringComparer.Ordinal);

    private string? _pendingPassFailure;

    private readonly record struct RemoteDeleteProbe(long MaxHlc, bool LiveAtOrBelow, long RestoredHlc, long RestoreEpoch);

    private readonly union RemoteDeleteProbeOutcome(RemoteDeleteProbe, StorageFailure);

    private readonly record struct LocalReady;

    private readonly record struct NothingLocal;

    private readonly union LocalForDeleteOutcome(LocalReady, NothingLocal, StorageFailure);

    private readonly record struct RemoteDeleteApplied;

    private readonly record struct RemoteDeleteShellRemoved;

    private readonly record struct RemoteDeleteSettled;

    private readonly record struct RemoteDeleteBusy(int ActiveReaders);

    private readonly record struct RemoteDeleteNewer(long MaxHlc);

    private readonly union RemoteDeleteVerdict(RemoteDeleteApplied, RemoteDeleteShellRemoved, RemoteDeleteSettled, RemoteDeleteBusy, RemoteDeleteNewer, StorageFailure);

    private readonly record struct PendingDeleteClear;

    private readonly record struct PendingDeleteBlocks(string Reason);

    private readonly union PendingDeleteGateOutcome(PendingDeleteClear, PendingDeleteBlocks, StorageFailure);

    private readonly record struct PendingSettled(PendingDatabaseDeletesRetried Totals, string? StillPendingReason);

    private readonly union PendingSettleOutcome(PendingSettled, StorageFailure);

    private readonly record struct LetterStored;

    private readonly record struct DeadLetterTableFull(string Reason);

    private readonly union LetterStoreOutcome(LetterStored, DeadLetterTableFull, StorageFailure);

    public ValueTask<RetryPendingDatabaseDeletesOutcome> RetryPendingDatabaseDeletesAsync(CancellationToken cancellationToken = default) =>
        RunPendingDatabaseDeletePassAsync(cancellationToken);

    private void TrackAppliedDatabaseDelete(OpLogEntry entry)
    {
        if (string.Equals(entry.Kind, OpLogKinds.DatabaseDelete, StringComparison.Ordinal)
            && EngineJson.ParseDatabaseDelete(entry.Payload ?? string.Empty) is DatabaseDeletePayload payload
            && !string.Equals(payload.DatabaseKey, SystemDatabaseKey, StringComparison.Ordinal))
        {
            _pendingRemoteDeletes.AddOrUpdate(payload.DatabaseKey, entry.Hlc, (_, known) => Math.Max(known, entry.Hlc));
        }
    }

    private void ForgetPendingRemoteDelete(PendingDatabaseDeleteInfo pending) =>
        _pendingRemoteDeletes.TryRemove(KeyValuePair.Create(pending.DatabaseKey, pending.Hlc));

    private async ValueTask<PendingDeleteGateOutcome> SettlePendingDeleteBeforeNewerOpsAsync(string databaseKey, CancellationToken cancellationToken)
    {
        if (!DatabaseExists(SystemDatabaseKey))
        {
            return new PendingDeleteClear();
        }

        var loaded = await LoadPendingDeletesAsync(databaseKey, 1, cancellationToken).ConfigureAwait(false);
        if (loaded is not IReadOnlyList<PendingDatabaseDeleteInfo> rows)
        {
            return loaded switch
            {
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
                IReadOnlyList<PendingDatabaseDeleteInfo> => new PendingDeleteClear(),
            };
        }

        if (rows.Count == 0)
        {
            return new PendingDeleteClear();
        }

        var settled = await SettlePendingDeleteAsync(rows[0], new PendingDatabaseDeletesRetried(0, 0, 0, 0, 0), cancellationToken).ConfigureAwait(false);
        return settled switch
        {
            PendingSettled { StillPendingReason: { } reason } => new PendingDeleteBlocks(
                $"The remote delete of '{databaseKey}' at HLC {rows[0].Hlc} must be applied before newer ops and is still pending: {reason}"),
            PendingSettled => new PendingDeleteClear(),
            StorageFailure failure => failure,
        };
    }

    private async ValueTask<RetryPendingDatabaseDeletesOutcome> RunPendingDatabaseDeletePassAsync(CancellationToken cancellationToken)
    {
        var totals = new PendingDatabaseDeletesRetried(0, 0, 0, 0, 0);
        if (!DatabaseExists(SystemDatabaseKey) || !await _pendingDeletesGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return totals;
        }

        try
        {
            var outcome = await ProcessDuePendingDeletesAsync(totals, cancellationToken).ConfigureAwait(false);
            Volatile.Write(ref _pendingPassFailure, outcome switch
            {
                PendingDatabaseDeletesRetried => null,
                StorageFailure failure => failure.Detail,
            });
            return outcome;
        }
        finally
        {
            _pendingDeletesGate.Release();
        }
    }

    private async ValueTask<RetryPendingDatabaseDeletesOutcome> ProcessDuePendingDeletesAsync(PendingDatabaseDeletesRetried totals, CancellationToken cancellationToken)
    {
        var loaded = await LoadPendingDeletesAsync(null, PendingDeleteBatch, cancellationToken).ConfigureAwait(false);
        if (loaded is not IReadOnlyList<PendingDatabaseDeleteInfo> rows)
        {
            return loaded switch
            {
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
                IReadOnlyList<PendingDatabaseDeleteInfo> => totals,
            };
        }

        for (var i = 0; i < rows.Count; i++)
        {
            var settled = await SettlePendingDeleteAsync(rows[i], totals, cancellationToken).ConfigureAwait(false);
            switch (settled)
            {
                case PendingSettled next:
                    totals = next.Totals;
                    break;
                case StorageFailure failure:
                    return failure;
            }
        }

        return totals;
    }

    private async ValueTask<PendingSettleOutcome> SettlePendingDeleteAsync(
        PendingDatabaseDeleteInfo pending,
        PendingDatabaseDeletesRetried totals,
        CancellationToken cancellationToken)
    {
        var verdict = await DeleteDatabaseUpToAsync(pending, cancellationToken).ConfigureAwait(false);
        var now = timeProvider.GetUtcNow();
        var attempted = totals with { Attempted = totals.Attempted + 1 };
        var stored = verdict is RemoteDeleteNewer newer
            ? await DeadLetterPendingDeleteAsync(pending, newer, now, cancellationToken).ConfigureAwait(false)
            : new LetterStored();
        if (stored is StorageFailure letterFailure)
        {
            return letterFailure;
        }

        var stillPending = verdict switch
        {
            RemoteDeleteBusy busy => $"Database has {busy.ActiveReaders} active reader(s).",
            StorageFailure failure => failure.Detail,
            RemoteDeleteNewer => stored switch
            {
                DeadLetterTableFull full => full.Reason,
                LetterStored => null,
                StorageFailure => null,
            },
            RemoteDeleteApplied => null,
            RemoteDeleteShellRemoved => null,
            RemoteDeleteSettled => null,
        };
        var written = stillPending is { } reason
            ? await ReschedulePendingDeleteAsync(pending, reason, now, cancellationToken).ConfigureAwait(false)
            : verdict is RemoteDeleteNewer
                ? null
                : await RemovePendingDeleteAsync(pending, cancellationToken).ConfigureAwait(false);
        if (written is { } writeFailure)
        {
            return writeFailure;
        }

        var next = stillPending is not null
            ? attempted with { StillPending = attempted.StillPending + 1 }
            : verdict switch
            {
                RemoteDeleteApplied => attempted with { Deleted = attempted.Deleted + 1 },
                RemoteDeleteShellRemoved => attempted with { Deleted = attempted.Deleted + 1 },
                RemoteDeleteSettled => attempted with { Resolved = attempted.Resolved + 1 },
                RemoteDeleteNewer => attempted with { DeadLettered = attempted.DeadLettered + 1 },
                RemoteDeleteBusy => attempted,
                StorageFailure => attempted,
            };
        return new PendingSettled(next, stillPending);
    }

    private async ValueTask<RemoteDeleteVerdict> DeleteDatabaseUpToAsync(PendingDatabaseDeleteInfo pending, CancellationToken cancellationToken)
    {
        RemoteDeleteVerdict verdict;
        await using (await _gates.AcquireAsync(pending.DatabaseKey, cancellationToken).ConfigureAwait(false))
        {
            var local = await EnsureLocalForRemoteDeleteLockedAsync(pending.DatabaseKey, pending.Seeded, cancellationToken).ConfigureAwait(false);
            verdict = local switch
            {
                LocalReady => await DecideRemoteDeleteLockedAsync(pending.DatabaseKey, pending.Hlc, pending.Seeded, cancellationToken).ConfigureAwait(false),
                NothingLocal => pending.Seeded ? new RemoteDeleteSettled() : new RemoteDeleteApplied(),
                StorageFailure failure => failure,
            };
        }

        if (verdict is RemoteDeleteApplied)
        {
            RaiseDatabaseDeleted(new DatabaseDeletedEvent(pending.DatabaseKey, pending.Hlc, Remote: true));
        }

        return verdict;
    }

    private async ValueTask<LocalForDeleteOutcome> EnsureLocalForRemoteDeleteLockedAsync(string databaseKey, bool seeded, CancellationToken cancellationToken)
    {
        if (_hot.IsHot(databaseKey))
        {
            return new LocalReady();
        }

        var path = DatabasePath(databaseKey);
        var hydrated = false;
        if (!File.Exists(path))
        {
            if (seeded || Volatile.Read(ref _coldHydrator) is not { } hydrator)
            {
                return new NothingLocal();
            }

            var outcome = await HydrateLockedAsync(databaseKey, path, hydrator, cancellationToken).ConfigureAwait(false);
            if (outcome is not DbHydrated)
            {
                return outcome switch
                {
                    DbNotInColdStore => new NothingLocal(),
                    StorageFailure failure => new StorageFailure($"The cold copy of '{databaseKey}' could not be checked against the remote delete: {failure.Detail}"),
                    DbHydrated => new LocalReady(),
                };
            }

            hydrated = true;
        }

        var opened = await OpenAndBootstrapLockedAsync(databaseKey, cancellationToken, hydratedHint: hydrated).ConfigureAwait(false);
        return opened switch
        {
            SqliteConnection conn => await DisposeAsLocalReadyAsync(conn).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<LocalForDeleteOutcome> DisposeAsLocalReadyAsync(SqliteConnection conn)
    {
        await conn.DisposeAsync().ConfigureAwait(false);
        return new LocalReady();
    }

    private async ValueTask<RemoteDeleteVerdict> DecideRemoteDeleteLockedAsync(string databaseKey, long tombstoneHlc, bool seeded, CancellationToken cancellationToken)
    {
        var preview = JudgeRemoteDelete(await ProbeForRemoteDeleteAsync(DatabasePath(databaseKey), tombstoneHlc, cancellationToken).ConfigureAwait(false), tombstoneHlc, seeded);
        if (preview is not (RemoteDeleteApplied or RemoteDeleteShellRemoved))
        {
            return preview;
        }

        var exclusive = await BeginExclusiveAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        if (!exclusive.Acquired)
        {
            return new RemoteDeleteBusy(exclusive.ActiveReaders);
        }

        var removed = false;
        try
        {
            var probe = await ProbeForRemoteDeleteAsync(exclusive.Slot?.Path ?? DatabasePath(databaseKey), tombstoneHlc, cancellationToken).ConfigureAwait(false);
            var verdict = JudgeRemoteDelete(probe, tombstoneHlc, seeded);
            if (verdict is RemoteDeleteApplied or RemoteDeleteShellRemoved)
            {
                RemoveLocalDatabaseFiles(databaseKey, HotState.Unknown);
                removed = true;
            }

            return verdict;
        }
        finally
        {
            if (!removed)
            {
                EndExclusive(exclusive);
            }
        }
    }

    private static RemoteDeleteVerdict JudgeRemoteDelete(RemoteDeleteProbeOutcome probe, long tombstoneHlc, bool seeded) => probe switch
    {
        RemoteDeleteProbe p when p.RestoredHlc > tombstoneHlc => new RemoteDeleteSettled(),
        RemoteDeleteProbe p when seeded && p.RestoreEpoch > 0 => new RemoteDeleteSettled(),
        RemoteDeleteProbe p when p.MaxHlc == 0 => new RemoteDeleteShellRemoved(),
        RemoteDeleteProbe p when p.MaxHlc <= tombstoneHlc => new RemoteDeleteApplied(),
        RemoteDeleteProbe p when !p.LiveAtOrBelow => new RemoteDeleteSettled(),
        RemoteDeleteProbe p => new RemoteDeleteNewer(p.MaxHlc),
        StorageFailure failure => failure,
    };

    private static async ValueTask<RemoteDeleteProbeOutcome> ProbeForRemoteDeleteAsync(string path, long tombstoneHlc, CancellationToken cancellationToken)
    {
        var opened = await SqliteAdapter.OpenDirectAsync(path, cancellationToken).ConfigureAwait(false);
        if (opened is not SqliteConnection conn)
        {
            return opened switch
            {
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
                SqliteConnection => new StorageFailure("The database could not be opened."),
            };
        }

        await using (conn)
        {
            var rows = await SqliteAdapter.QueryAsync(
                conn,
                transaction: null,
                RemoteDeleteProbeSql,
                [("@tombstone", tombstoneHlc), ("@restored", RestoredHlcMetaKey), ("@epoch", RestoreEpochMetaKey)],
                static reader => new RemoteDeleteProbe(reader.GetInt64(0), reader.GetInt64(1) != 0, reader.GetInt64(2), reader.GetInt64(3)),
                cancellationToken).ConfigureAwait(false);
            return rows switch
            {
                IReadOnlyList<RemoteDeleteProbe> found when found.Count > 0 => found[0],
                IReadOnlyList<RemoteDeleteProbe> => new StorageFailure("The op log probe returned no row."),
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
    }

    private async ValueTask<StorageFailure?> RemovePendingDeleteAsync(PendingDatabaseDeleteInfo pending, CancellationToken cancellationToken)
    {
        var removed = await WithSystemConnectionAsync(
            async conn => MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(
                conn,
                transaction: null,
                DeletePendingRowSql,
                [("@key", pending.DatabaseKey), ("@hlc", pending.Hlc)],
                cancellationToken).ConfigureAwait(false)),
            cancellationToken).ConfigureAwait(false);
        if (removed is null)
        {
            ForgetPendingRemoteDelete(pending);
        }

        return removed;
    }

    private ValueTask<StorageFailure?> ReschedulePendingDeleteAsync(PendingDatabaseDeleteInfo pending, string reason, DateTimeOffset now, CancellationToken cancellationToken) =>
        WithSystemConnectionAsync(
            async conn => MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(
                conn,
                transaction: null,
                """
                UPDATE _ts_pending_db_deletes SET attempts = attempts + 1, reason = @reason, last_attempt_at = @now, next_attempt_at = @next
                WHERE database_key = @key AND hlc = @hlc;
                """,
                [
                    ("@key", pending.DatabaseKey),
                    ("@hlc", pending.Hlc),
                    ("@reason", reason),
                    ("@now", QueryCompiler.FormatTimestamp(now)),
                    ("@next", QueryCompiler.FormatTimestamp(now + RetryBackoff(pending.Attempts + 1))),
                ],
                cancellationToken).ConfigureAwait(false)),
            cancellationToken);

    private async ValueTask<LetterStoreOutcome> DeadLetterPendingDeleteAsync(PendingDatabaseDeleteInfo pending, RemoteDeleteNewer newer, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var entry = new OpLogEntry(
            0,
            pending.OpId,
            pending.OriginNode,
            pending.Hlc,
            OpLogKinds.DatabaseDelete,
            OpLogKinds.DatabaseDeleteCollection,
            null,
            EngineJson.SerializeDatabaseDelete(new DatabaseDeletePayload(pending.DatabaseKey)),
            pending.FirstAttemptAt);
        var letter = new PendingDeadLetter(
            entry,
            string.Empty,
            DeadLetterReasons.DatabaseNewerOps,
            $"Database '{pending.DatabaseKey}' holds live ops at or below HLC {pending.Hlc} and ops up to HLC {newer.MaxHlc}; the delete covers only part of them, so it was not applied.",
            pending.Attempts + 1,
            pending.FirstAttemptAt)
        {
            LetterId = string.IsNullOrEmpty(pending.OpId) ? $"{OpLogKinds.DatabaseDelete}:{pending.DatabaseKey}" : pending.OpId,
        };
        await using var lease = await _gates.AcquireAsync(SystemDatabaseKey, cancellationToken).ConfigureAwait(false);
        var opened = await OpenAndBootstrapLockedAsync(SystemDatabaseKey, cancellationToken).ConfigureAwait(false);
        if (opened is not SqliteConnection conn)
        {
            return opened switch
            {
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
                SqliteConnection => new StorageFailure("The system database could not be opened."),
            };
        }

        await using (conn)
        {
            var room = await DeadLetterRoomAsync(conn, 0, cancellationToken).ConfigureAwait(false);
            if (room is not int free || free <= 0)
            {
                return room switch
                {
                    StorageFailure roomFailure => roomFailure,
                    int => new DeadLetterTableFull(
                        $"The verdict is to keep newer ops, but the dead-letter table is full ({MaxDeadLetters} letters), so the delete stays pending."),
                };
            }

            await using var tx = conn.BeginTransaction();
            var written = await WriteDeadLettersAsync(conn, tx, [letter], QueryCompiler.FormatTimestamp(now), cancellationToken).ConfigureAwait(false)
                ?? MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(conn, tx, DeletePendingRowSql, [("@key", pending.DatabaseKey), ("@hlc", pending.Hlc)], cancellationToken).ConfigureAwait(false));
            if (written is { } failure)
            {
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                return failure;
            }

            if (MapReplicationWriteFailure(await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false)) is { } commitFailure)
            {
                return commitFailure;
            }

            ForgetPendingRemoteDelete(pending);
            return new LetterStored();
        }
    }

    private async ValueTask<StorageFailure?> WithSystemConnectionAsync(Func<SqliteConnection, ValueTask<StorageFailure?>> work, CancellationToken cancellationToken)
    {
        await using var lease = await _gates.AcquireAsync(SystemDatabaseKey, cancellationToken).ConfigureAwait(false);
        var opened = await OpenAndBootstrapLockedAsync(SystemDatabaseKey, cancellationToken).ConfigureAwait(false);
        if (opened is not SqliteConnection conn)
        {
            return opened switch
            {
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
                SqliteConnection => new StorageFailure("The system database could not be opened."),
            };
        }

        await using (conn)
        {
            return await work(conn).ConfigureAwait(false);
        }
    }

    private async ValueTask<SqliteQueryOutcome<PendingDatabaseDeleteInfo>> LoadPendingDeletesAsync(string? databaseKey, int limit, CancellationToken cancellationToken)
    {
        var opened = await OpenAndBootstrapAsync(SystemDatabaseKey, cancellationToken).ConfigureAwait(false);
        if (opened is not SqliteConnection conn)
        {
            return opened switch
            {
                SqliteBusy b => b,
                SqliteStorageFailure f => f,
                SqliteConnection => new SqliteStorageFailure("The system database could not be opened."),
            };
        }

        await using (conn)
        {
            var (sql, parameters) = databaseKey is { } key
                ? ($"SELECT {PendingDeleteColumns} FROM _ts_pending_db_deletes WHERE database_key = @key;", (IReadOnlyList<(string Name, object? Value)>)[("@key", key)])
                : (
                    $"SELECT {PendingDeleteColumns} FROM _ts_pending_db_deletes WHERE next_attempt_at <= @now ORDER BY next_attempt_at ASC LIMIT @limit;",
                    [("@now", QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow())), ("@limit", limit)]);
            return await SqliteAdapter.QueryAsync(
                conn,
                transaction: null,
                sql,
                parameters,
                static reader => new PendingDatabaseDeleteInfo(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetInt64(2),
                    reader.GetString(3),
                    reader.GetInt32(4),
                    reader.GetString(5),
                    reader.GetInt64(6) != 0),
                cancellationToken).ConfigureAwait(false);
        }
    }
}
