using Microsoft.Data.Sqlite;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private const int PendingDeleteBatch = 64;

    private const int MaxListedPendingDeletes = 1000;

    private const string PendingDeleteColumns = "database_key, op_id, hlc, origin_node, reason, attempts, first_attempt_at, last_attempt_at, next_attempt_at";

    private const string HlcSpanSql = "SELECT COALESCE(MIN(CASE WHEN superseded = 0 THEN hlc END), 9223372036854775807), COALESCE(MAX(hlc), 0) FROM _ts_oplog;";

    private readonly SemaphoreSlim _pendingDeletesGate = new(1, 1);

    private readonly record struct HlcSpan(long MinLive, long Max);

    private readonly union HlcSpanOutcome(HlcSpan, StorageFailure);

    private readonly record struct RemoteDeleteApplied;

    private readonly record struct RemoteDeleteSettled;

    private readonly record struct RemoteDeleteBusy(int ActiveReaders);

    private readonly record struct RemoteDeleteNewer(long MinLiveHlc, long MaxHlc);

    private readonly union RemoteDeleteVerdict(RemoteDeleteApplied, RemoteDeleteSettled, RemoteDeleteBusy, RemoteDeleteNewer, StorageFailure);

    public async ValueTask<ListPendingDatabaseDeletesOutcome> ListPendingDatabaseDeletesAsync(int limit, CancellationToken cancellationToken = default)
    {
        if (!DatabaseExists(SystemDatabaseKey))
        {
            return Array.Empty<PendingDatabaseDeleteInfo>();
        }

        var loaded = await LoadPendingDeletesAsync(null, dueOnly: false, null, Math.Clamp(limit, 1, MaxListedPendingDeletes), cancellationToken).ConfigureAwait(false);
        return loaded switch
        {
            IReadOnlyList<PendingDatabaseDeleteInfo> rows => (ListPendingDatabaseDeletesOutcome)rows,
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public ValueTask<RetryPendingDatabaseDeletesOutcome> RetryPendingDatabaseDeletesAsync(CancellationToken cancellationToken = default) =>
        ProcessPendingDatabaseDeletesAsync(null, dueOnly: false, cancellationToken);

    private async ValueTask<RetryPendingDatabaseDeletesOutcome> ProcessPendingDatabaseDeletesAsync(string? databaseKey, bool dueOnly, CancellationToken cancellationToken)
    {
        var totals = new PendingDatabaseDeletesRetried(0, 0, 0, 0, 0);
        if (!DatabaseExists(SystemDatabaseKey))
        {
            return totals;
        }

        var waitForGate = databaseKey is null && !dueOnly;
        if (waitForGate)
        {
            await _pendingDeletesGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        else if (!await _pendingDeletesGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return totals;
        }

        try
        {
            string? after = null;
            while (true)
            {
                var loaded = await LoadPendingDeletesAsync(databaseKey, dueOnly, after, PendingDeleteBatch, cancellationToken).ConfigureAwait(false);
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
                        case PendingDatabaseDeletesRetried next:
                            totals = next;
                            break;
                        case StorageFailure failure:
                            return failure;
                    }
                }

                if (databaseKey is not null || dueOnly || rows.Count < PendingDeleteBatch)
                {
                    return totals;
                }

                after = rows[^1].DatabaseKey;
            }
        }
        finally
        {
            _pendingDeletesGate.Release();
        }
    }

    private async ValueTask<RetryPendingDatabaseDeletesOutcome> SettlePendingDeleteAsync(
        PendingDatabaseDeleteInfo pending,
        PendingDatabaseDeletesRetried totals,
        CancellationToken cancellationToken)
    {
        var verdict = await DeleteDatabaseUpToAsync(pending.DatabaseKey, pending.Hlc, cancellationToken).ConfigureAwait(false);
        var now = timeProvider.GetUtcNow();
        var attempted = totals with { Attempted = totals.Attempted + 1 };
        var written = verdict switch
        {
            RemoteDeleteApplied => await RemovePendingDeleteAsync(pending, cancellationToken).ConfigureAwait(false),
            RemoteDeleteSettled => await RemovePendingDeleteAsync(pending, cancellationToken).ConfigureAwait(false),
            RemoteDeleteBusy busy => await ReschedulePendingDeleteAsync(pending, $"Database has {busy.ActiveReaders} active reader(s).", now, cancellationToken).ConfigureAwait(false),
            StorageFailure failure => await ReschedulePendingDeleteAsync(pending, failure.Detail, now, cancellationToken).ConfigureAwait(false),
            RemoteDeleteNewer newer => await DeadLetterPendingDeleteAsync(pending, newer, now, cancellationToken).ConfigureAwait(false),
        };
        if (written is { } writeFailure)
        {
            return writeFailure;
        }

        return verdict switch
        {
            RemoteDeleteApplied => attempted with { Deleted = attempted.Deleted + 1 },
            RemoteDeleteSettled => attempted with { Resolved = attempted.Resolved + 1 },
            RemoteDeleteBusy => attempted with { StillPending = attempted.StillPending + 1 },
            StorageFailure => attempted with { StillPending = attempted.StillPending + 1 },
            RemoteDeleteNewer => attempted with { DeadLettered = attempted.DeadLettered + 1 },
        };
    }

    private async ValueTask<RemoteDeleteVerdict> DeleteDatabaseUpToAsync(string databaseKey, long tombstoneHlc, CancellationToken cancellationToken)
    {
        RemoteDeleteVerdict verdict;
        await using (await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false))
        {
            HlcSpanOutcome span = DatabaseExists(databaseKey)
                ? await ReadHlcSpanLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false)
                : new HlcSpan(long.MaxValue, 0);
            verdict = span switch
            {
                HlcSpan s when s.Max <= tombstoneHlc => await RemoveForRemoteDeleteLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false),
                HlcSpan s when s.MinLive > tombstoneHlc => new RemoteDeleteSettled(),
                HlcSpan s => new RemoteDeleteNewer(s.MinLive, s.Max),
                StorageFailure failure => failure,
            };
        }

        if (verdict is RemoteDeleteApplied)
        {
            RaiseDatabaseDeleted(new DatabaseDeletedEvent(databaseKey, tombstoneHlc, Remote: true));
        }

        return verdict;
    }

    private async ValueTask<RemoteDeleteVerdict> RemoveForRemoteDeleteLockedAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var exclusive = await BeginExclusiveAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        if (!exclusive.Acquired)
        {
            return new RemoteDeleteBusy(exclusive.ActiveReaders);
        }

        var removed = false;
        try
        {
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

        return new RemoteDeleteApplied();
    }

    private async ValueTask<HlcSpanOutcome> ReadHlcSpanLockedAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var opened = await OpenAndBootstrapLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        if (opened is not SqliteConnection conn)
        {
            return opened switch
            {
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
                SqliteConnection => new StorageFailure("Database could not be opened."),
            };
        }

        await using (conn)
        {
            var rows = await SqliteAdapter.QueryAsync(conn, transaction: null, HlcSpanSql, [], static reader => new HlcSpan(reader.GetInt64(0), reader.GetInt64(1)), cancellationToken).ConfigureAwait(false);
            return rows switch
            {
                IReadOnlyList<HlcSpan> found when found.Count > 0 => found[0],
                IReadOnlyList<HlcSpan> => new HlcSpan(long.MaxValue, 0),
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
    }

    private ValueTask<StorageFailure?> RemovePendingDeleteAsync(PendingDatabaseDeleteInfo pending, CancellationToken cancellationToken) =>
        WithSystemConnectionAsync(
            async conn => MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(
                conn,
                transaction: null,
                "DELETE FROM _ts_pending_db_deletes WHERE database_key = @key AND hlc = @hlc;",
                [("@key", pending.DatabaseKey), ("@hlc", pending.Hlc)],
                cancellationToken).ConfigureAwait(false)),
            cancellationToken);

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
                    ("@next", QueryCompiler.FormatTimestamp(now + ParkBackoff(pending.Attempts + 1))),
                ],
                cancellationToken).ConfigureAwait(false)),
            cancellationToken);

    private ValueTask<StorageFailure?> DeadLetterPendingDeleteAsync(PendingDatabaseDeleteInfo pending, RemoteDeleteNewer newer, DateTimeOffset now, CancellationToken cancellationToken)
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
            $"Database '{pending.DatabaseKey}' holds live ops from HLC {newer.MinLiveHlc} to {newer.MaxHlc}; the delete at HLC {pending.Hlc} covers only part of them, so it was not applied.",
            pending.Attempts + 1,
            pending.FirstAttemptAt)
        {
            LetterId = string.IsNullOrEmpty(pending.OpId) ? $"{OpLogKinds.DatabaseDelete}:{pending.DatabaseKey}" : pending.OpId,
        };
        return WithSystemConnectionAsync(
            async conn =>
            {
                await using var tx = conn.BeginTransaction();
                var written = await WriteDeadLettersAsync(conn, tx, [letter], QueryCompiler.FormatTimestamp(now), cancellationToken).ConfigureAwait(false)
                    ?? MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(
                        conn,
                        tx,
                        "DELETE FROM _ts_pending_db_deletes WHERE database_key = @key AND hlc = @hlc;",
                        [("@key", pending.DatabaseKey), ("@hlc", pending.Hlc)],
                        cancellationToken).ConfigureAwait(false));
                if (written is { } failure)
                {
                    await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                    return failure;
                }

                return MapReplicationWriteFailure(await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false));
            },
            cancellationToken);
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

    private async ValueTask<SqliteQueryOutcome<PendingDatabaseDeleteInfo>> LoadPendingDeletesAsync(
        string? databaseKey,
        bool dueOnly,
        string? after,
        int limit,
        CancellationToken cancellationToken)
    {
        await using var lease = await _gates.AcquireAsync(SystemDatabaseKey, cancellationToken).ConfigureAwait(false);
        var opened = await OpenAndBootstrapLockedAsync(SystemDatabaseKey, cancellationToken).ConfigureAwait(false);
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
            var (sql, parameters) = (databaseKey, dueOnly) switch
            {
                ({ } key, true) => (
                    $"SELECT {PendingDeleteColumns} FROM _ts_pending_db_deletes WHERE database_key = @key AND next_attempt_at <= @now;",
                    (IReadOnlyList<(string Name, object? Value)>)[("@key", key), ("@now", QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow()))]),
                ({ } key, false) => (
                    $"SELECT {PendingDeleteColumns} FROM _ts_pending_db_deletes WHERE database_key = @key;",
                    [("@key", key)]),
                (null, true) => (
                    $"SELECT {PendingDeleteColumns} FROM _ts_pending_db_deletes WHERE next_attempt_at <= @now ORDER BY next_attempt_at ASC LIMIT @limit;",
                    [("@now", QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow())), ("@limit", limit)]),
                (null, false) => (
                    $"SELECT {PendingDeleteColumns} FROM _ts_pending_db_deletes WHERE database_key > @after ORDER BY database_key ASC LIMIT @limit;",
                    [("@after", after ?? string.Empty), ("@limit", limit)]),
            };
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
                    reader.GetString(4),
                    reader.GetInt32(5),
                    reader.GetString(6),
                    reader.GetString(7),
                    reader.GetString(8)),
                cancellationToken).ConfigureAwait(false);
        }
    }
}
