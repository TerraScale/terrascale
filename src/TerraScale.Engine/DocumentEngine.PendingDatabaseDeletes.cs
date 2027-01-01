using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private const int PendingDeleteBatch = 64;

    private const string PendingDeleteColumns = "database_key, op_id, hlc, origin_node, attempts, first_attempt_at, seeded, next_attempt_at <= @now, reason";

    private const string UpsertNewerOpsLetterSql = """
        INSERT INTO _ts_dead_letters (letter_id, op_id, source_peer, source_seq, origin_node, hlc, kind, collection, doc_id, payload, created_at, reason_code, reason, attempts, first_attempt_at, last_attempt_at)
        VALUES (@letterId, @opId, '', 0, @origin, @hlc, @kind, @collection, NULL, @payload, @createdAt, @reasonCode, @reason, @attempts, @firstAt, @now)
        ON CONFLICT(letter_id) DO UPDATE SET
            op_id = excluded.op_id,
            origin_node = excluded.origin_node,
            hlc = excluded.hlc,
            payload = excluded.payload,
            created_at = excluded.created_at,
            reason = excluded.reason,
            attempts = _ts_dead_letters.attempts + excluded.attempts,
            last_attempt_at = excluded.last_attempt_at
        WHERE excluded.hlc >= _ts_dead_letters.hlc;
        """;

    private const string RemoteDeleteProbeSql = """
        SELECT MAX(COALESCE((SELECT MAX(hlc) FROM _ts_oplog), 0), COALESCE((SELECT MAX(hlc) FROM _ts_deferred_ops WHERE source_peer = ''), 0)),
               EXISTS (SELECT 1 FROM _ts_oplog WHERE hlc <= @tombstone AND superseded = 0),
               COALESCE((SELECT CAST(value AS INTEGER) FROM _ts_meta WHERE key = @restored), 0),
               COALESCE((SELECT CAST(value AS INTEGER) FROM _ts_meta WHERE key = @epoch), 0);
        """;

    private const string ForgetGivenUpDeleteSql = $"DELETE FROM _ts_dead_letters WHERE letter_id = '{DeadLetterReasons.DatabaseNewerOps}:' || @key AND hlc <= @hlc;";

    private const string GivenUpDeletePrefix = "Kept after a delete: ";

    private const string PostponedDeletesSql = $"reason_code = '{DeadLetterReasons.DatabaseNewerOps}' AND (reason LIKE '{GivenUpDeletePrefix}{DiskNearlyFull}.%' OR reason LIKE '{GivenUpDeletePrefix}{TookTooLongWord}.%' OR reason LIKE '{GivenUpDeletePrefix}{StorageFailedWord}.%')";

    private const string TryGivenUpDeletesAgainSql = $"""
        INSERT INTO _ts_pending_db_deletes (database_key, op_id, hlc, origin_node, reason, attempts, first_attempt_at, last_attempt_at, next_attempt_at, seeded)
        SELECT SUBSTR(letter_id, LENGTH(reason_code) + 2), op_id, hlc, COALESCE(origin_node, ''), reason, 0, first_attempt_at, last_attempt_at, '', 0
        FROM _ts_dead_letters WHERE {PostponedDeletesSql}
        ON CONFLICT(database_key) DO NOTHING;
        DELETE FROM _ts_dead_letters WHERE {PostponedDeletesSql};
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

    private readonly record struct RemoteDeleteCut(long LastSeq);

    private readonly record struct RemoteDeleteRefused(string Word, string Reason);

    private readonly union RemoteDeleteVerdict(RemoteDeleteApplied, RemoteDeleteShellRemoved, RemoteDeleteSettled, RemoteDeleteBusy, RemoteDeleteNewer, RemoteDeleteCut, RemoteDeleteRefused, StorageFailure);

    private readonly record struct PendingDeleteClear;

    private readonly record struct PendingDeleteBlocks(string Reason);

    private readonly union PendingDeleteGateOutcome(PendingDeleteClear, PendingDeleteBlocks, StorageFailure);

    private readonly record struct PendingSettled(PendingDatabaseDeletesRetried Totals, string? StillPendingReason);

    private readonly union PendingSettleOutcome(PendingSettled, StorageFailure);

    public ValueTask<RetryPendingDatabaseDeletesOutcome> RetryPendingDatabaseDeletesAsync(CancellationToken cancellationToken = default) =>
        RunPendingDatabaseDeletePassAsync(cancellationToken, waitForRunningPass: true);

    private void TrackAppliedDatabaseDelete(OpLogEntry entry)
    {
        if (string.Equals(entry.Kind, OpLogKinds.DatabaseDelete, StringComparison.Ordinal)
            && EngineJson.ParseDatabaseDelete(entry.Payload ?? string.Empty) is DatabaseDeletePayload payload
            && !IsPlatformDatabaseKey(payload.DatabaseKey))
        {
            _pendingRemoteDeletes.AddOrUpdate(payload.DatabaseKey, entry.Hlc, (_, known) => Math.Max(known, entry.Hlc));
            WakePendingDatabaseDeletes();
        }
    }

    private void ForgetPendingRemoteDelete(PendingDatabaseDeleteInfo pending)
    {
        while (_pendingRemoteDeletes.TryGetValue(pending.DatabaseKey, out var known)
            && known <= pending.Hlc
            && !_pendingRemoteDeletes.TryRemove(KeyValuePair.Create(pending.DatabaseKey, known)))
        {
        }
    }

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

        if (!rows[0].Due)
        {
            return new PendingDeleteBlocks(
                $"The remote delete of '{databaseKey}' at HLC {rows[0].Hlc} must be applied before newer ops and waits for its next attempt: {rows[0].Reason}");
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

    private async ValueTask<RetryPendingDatabaseDeletesOutcome> RunPendingDatabaseDeletePassAsync(CancellationToken cancellationToken, bool waitForRunningPass = false)
    {
        var totals = new PendingDatabaseDeletesRetried(0, 0, 0, 0, 0);
        if (!DatabaseExists(SystemDatabaseKey))
        {
            return totals;
        }

        if (!await _pendingDeletesGate.WaitAsync(waitForRunningPass ? Timeout.Infinite : 0, cancellationToken).ConfigureAwait(false))
        {
            WakePendingDatabaseDeletes();
            return totals;
        }

        var settledAll = false;
        try
        {
            var outcome = await ProcessDuePendingDeletesAsync(totals, cancellationToken).ConfigureAwait(false);
            settledAll = outcome is PendingDatabaseDeletesRetried { StillPending: 0, Attempted: < PendingDeleteBatch };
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
            if (!settledAll && !waitForRunningPass)
            {
                WakePendingDatabaseDeletes();
            }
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
        if (verdict is RemoteDeleteCut)
        {
            RequestParkedDrain(pending.DatabaseKey);
        }

        if (verdict is RemoteDeleteRefused refused)
        {
            if (await DeadLetterPendingDeleteAsync(pending, refused, now, cancellationToken).ConfigureAwait(false) is { } letterFailure)
            {
                return letterFailure;
            }

            ForgetPendingRemoteDelete(pending);
        }

        var stillPending = verdict switch
        {
            RemoteDeleteBusy busy => $"Database has {busy.ActiveReaders} active reader(s).",
            StorageFailure failure => failure.Detail,
            RemoteDeleteNewer => "The database holds newer changes.",
            RemoteDeleteRefused => null,
            RemoteDeleteCut => null,
            RemoteDeleteApplied => null,
            RemoteDeleteShellRemoved => null,
            RemoteDeleteSettled => null,
        };
        var written = stillPending is { } reason
            ? await ReschedulePendingDeleteAsync(pending, reason, now, cancellationToken).ConfigureAwait(false)
            : verdict is RemoteDeleteRefused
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
                RemoteDeleteCut => attempted with { Deleted = attempted.Deleted + 1 },
                RemoteDeleteRefused => attempted with { DeadLettered = attempted.DeadLettered + 1 },
                RemoteDeleteNewer => attempted,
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
            if (pending.MadeHere)
            {
                verdict = await RemoveOwnDeletedLockedAsync(pending, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var local = await EnsureLocalForRemoteDeleteLockedAsync(pending.DatabaseKey, pending.Seeded, cancellationToken).ConfigureAwait(false);
                verdict = local switch
                {
                    LocalReady => await DecideRemoteDeleteLockedAsync(pending.DatabaseKey, pending.Hlc, pending.Seeded, cancellationToken).ConfigureAwait(false),
                    NothingLocal => pending.Seeded ? new RemoteDeleteSettled() : new RemoteDeleteApplied(),
                    StorageFailure failure => failure,
                };
            }

            if (verdict is RemoteDeleteApplied or RemoteDeleteShellRemoved or RemoteDeleteSettled or RemoteDeleteCut)
            {
                BumpTombstoneEpoch(pending.DatabaseKey);
            }

            if (verdict is RemoteDeleteCut cut)
            {
                RaiseDatabaseDeleted(new DatabaseDeletedEvent(pending.DatabaseKey, pending.Hlc, Remote: true));
                RaiseDatabaseRestored(new DatabaseRestoredEvent(pending.DatabaseKey, 0, cut.LastSeq));
            }

            if (verdict is RemoteDeleteApplied)
            {
                RaiseDatabaseDeleted(new DatabaseDeletedEvent(pending.DatabaseKey, pending.Hlc, Remote: !pending.MadeHere));
            }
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
        if (preview is not (RemoteDeleteApplied or RemoteDeleteShellRemoved or RemoteDeleteNewer))
        {
            return preview;
        }

        var exclusive = await BeginExclusiveAsync(databaseKey, cancellationToken, discard: true).ConfigureAwait(false);
        if (!exclusive.Acquired)
        {
            return new RemoteDeleteBusy(exclusive.ActiveReaders);
        }

        var removed = false;
        try
        {
            var path = exclusive.Slot?.Path ?? DatabasePath(databaseKey);
            var probe = await ProbeForRemoteDeleteAsync(path, tombstoneHlc, cancellationToken).ConfigureAwait(false);
            var verdict = JudgeRemoteDelete(probe, tombstoneHlc, seeded);
            if (verdict is RemoteDeleteApplied or RemoteDeleteShellRemoved)
            {
                RemoveLocalDatabaseFiles(databaseKey, HotState.Unknown);
                ForgetReplicationBacklog(databaseKey);
                removed = true;
            }

            if (verdict is RemoteDeleteNewer)
            {
                verdict = await CutAtDeletionAsync(databaseKey, path, tombstoneHlc, cancellationToken).ConfigureAwait(false) switch
                {
                    CutMade made => new RemoteDeleteCut(made.LastSeq),
                    CutNotSafe refused => new RemoteDeleteRefused(refused.Word, refused.Reason),
                    StorageFailure failure => failure,
                };
                if (verdict is RemoteDeleteCut)
                {
                    ForgetReplicationBacklog(databaseKey);
                    removed = true;
                }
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
            SqliteAdapter.SkipCheckpointOnClose(SqliteRaw.GetHandle(conn));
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
                $"{DeletePendingRowSql} {ForgetGivenUpDeleteSql}",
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

    private async ValueTask<StorageFailure?> DeadLetterPendingDeleteAsync(PendingDatabaseDeleteInfo pending, RemoteDeleteRefused refused, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var at = QueryCompiler.FormatTimestamp(now);
        var parameters = new List<(string Name, object? Value)>
        {
            ("@letterId", $"{DeadLetterReasons.DatabaseNewerOps}:{pending.DatabaseKey}"),
            ("@opId", pending.OpId),
            ("@origin", pending.OriginNode),
            ("@hlc", pending.Hlc),
            ("@kind", OpLogKinds.DatabaseDelete),
            ("@collection", OpLogKinds.DatabaseDeleteCollection),
            ("@payload", EngineJson.SerializeDatabaseDelete(new DatabaseDeletePayload(pending.DatabaseKey))),
            ("@createdAt", pending.FirstAttemptAt),
            ("@reasonCode", DeadLetterReasons.DatabaseNewerOps),
            ("@reason", $"{GivenUpDeletePrefix}{refused.Word}. {refused.Reason}"),
            ("@attempts", pending.Attempts + 1),
            ("@firstAt", pending.FirstAttemptAt),
            ("@now", at),
        };
        return await WithSystemConnectionAsync(conn => StoreNewerOpsLetterAsync(conn, pending, parameters, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<StorageFailure?> TryGivenUpDeletesAgainAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        if (!SqliteAdapter.TryBeginImmediate(conn, out var tx, out var refused))
        {
            return refused;
        }

        await using (tx)
        {
            var written = MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(conn, tx, TryGivenUpDeletesAgainSql, [], cancellationToken).ConfigureAwait(false));
            if (written is { } failure)
            {
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                return failure;
            }

            return MapReplicationWriteFailure(await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false));
        }
    }

    private static async ValueTask<StorageFailure?> StoreNewerOpsLetterAsync(
        SqliteConnection conn,
        PendingDatabaseDeleteInfo pending,
        List<(string Name, object? Value)> parameters,
        CancellationToken cancellationToken)
    {
        await using var tx = conn.BeginTransaction();
        var written = MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(conn, tx, UpsertNewerOpsLetterSql, parameters, cancellationToken).ConfigureAwait(false))
            ?? MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(conn, tx, DeletePendingRowSql, [("@key", pending.DatabaseKey), ("@hlc", pending.Hlc)], cancellationToken).ConfigureAwait(false));
        if (written is { } failure)
        {
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return failure;
        }

        return MapReplicationWriteFailure(await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false));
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
                ? ($"SELECT {PendingDeleteColumns} FROM _ts_pending_db_deletes WHERE database_key = @key;", (IReadOnlyList<(string Name, object? Value)>)[("@key", key), ("@now", QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow()))])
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
                    reader.GetInt64(6) > 0,
                    reader.GetInt64(7) != 0,
                    reader.GetString(8),
                    reader.GetInt64(6) == MadeHereMark),
                cancellationToken).ConfigureAwait(false);
        }
    }
}
