using Microsoft.Data.Sqlite;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private const int MaxListedDeadLetters = 1000;

    private const int RedriveChunk = 256;

    private const int ResolvedLookupChunk = 400;

    private const int MaxDeadLetters = 10_000;

    private const string DeadLettersDroppedMetaKey = "dead_letters_dropped";

    private const string UpsertDeadLetterSql = """
        INSERT INTO _ts_dead_letters (letter_id, op_id, source_peer, source_seq, origin_node, hlc, kind, collection, doc_id, payload, created_at, reason_code, reason, attempts, first_attempt_at, last_attempt_at, wait_key)
        SELECT @letterId, @opId, @sourcePeer, @sourceSeq, @origin, @hlc, @kind, @collection, @docId, @payload, @createdAt, @reasonCode, @reason, @attempts, @firstAt, @now, @waitKey
        WHERE (SELECT COUNT(*) FROM _ts_dead_letters) < @max OR EXISTS (SELECT 1 FROM _ts_dead_letters WHERE letter_id = @letterId)
        ON CONFLICT(letter_id) DO UPDATE SET
            attempts = _ts_dead_letters.attempts + excluded.attempts,
            reason_code = excluded.reason_code,
            reason = excluded.reason,
            last_attempt_at = excluded.last_attempt_at,
            wait_key = excluded.wait_key;
        """;

    private const string CountDroppedDeadLetterSql = """
        INSERT INTO _ts_meta (key, value) VALUES (@key, '1')
        ON CONFLICT(key) DO UPDATE SET value = CAST(CAST(value AS INTEGER) + 1 AS TEXT);
        """;

    private const string DeadLetterColumns = "letter_id, source_seq, op_id, origin_node, hlc, kind, collection, doc_id, payload, created_at, source_peer, reason_code, reason, attempts, first_attempt_at, last_attempt_at";

    private const string BacklogSql = """
        SELECT 0, '', COUNT(*), MIN(first_deferred_at) FROM _ts_deferred_ops
        UNION ALL
        SELECT 1, reason_code, COUNT(*), MIN(first_attempt_at) FROM _ts_dead_letters GROUP BY reason_code
        UNION ALL
        SELECT 2, '', COUNT(*), MIN(first_attempt_at) FROM _ts_pending_db_deletes
        UNION ALL
        SELECT 3, '', COALESCE((SELECT CAST(value AS INTEGER) FROM _ts_meta WHERE key = @dropped), 0), NULL;
        """;

    private readonly record struct BacklogRow(int Source, string ReasonCode, long Count, string? OldestAt);

    private readonly record struct RedriveCounts(int Attempted, int Applied, int Resolved, int Parked, int Remaining)
    {
        public RedriveCounts Add(RedriveCounts other) =>
            new(Attempted + other.Attempted, Applied + other.Applied, Resolved + other.Resolved, Parked + other.Parked, Remaining + other.Remaining);
    }

    private sealed record RedriveChunkResult(RedriveCounts Counts, IReadOnlyList<OpLogEntry> Applied, DeadLetterInfo? Last, int Loaded, bool RequeuedDatabaseDeletes);

    private readonly union RedriveChunkOutcome(RedriveChunkResult, StorageFailure);

    private readonly union RedriveStepOutcome(RedriveCounts, StorageFailure);

    public async ValueTask<ListDeadLettersOutcome> ListDeadLettersAsync(string databaseKey, int limit, CancellationToken cancellationToken = default)
    {
        if (!DatabaseExists(databaseKey))
        {
            return Array.Empty<DeadLetterInfo>();
        }

        var opened = await OpenAndBootstrapAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            SqliteConnection conn => await ReadDeadLettersAsync(conn, Math.Clamp(limit, 1, MaxListedDeadLetters), cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public async ValueTask<RedriveDeadLettersOutcome> RedriveDeadLettersAsync(string databaseKey, string? letterId, CancellationToken cancellationToken = default)
    {
        if (!DatabaseExists(databaseKey))
        {
            return letterId is { } missing ? new DeadLetterNotFound(databaseKey, missing) : new DeadLettersRedriven(databaseKey, 0, 0, 0, 0, 0);
        }

        var totals = new RedriveCounts(0, 0, 0, 0, 0);
        DeadLetterInfo? after = null;
        var requeued = false;
        while (true)
        {
            var chunk = await RedriveChunkGatedAsync(databaseKey, letterId, after, cancellationToken).ConfigureAwait(false);
            if (chunk is StorageFailure failure)
            {
                return failure;
            }

            var result = chunk switch
            {
                RedriveChunkResult found => found,
                StorageFailure => new RedriveChunkResult(totals, [], null, 0, false),
            };
            totals = totals.Add(result.Counts);
            requeued |= result.RequeuedDatabaseDeletes;
            RaiseRemoteApplied(databaseKey, result.Applied, System.Collections.Frozen.FrozenSet<long>.Empty);
            if (letterId is { } single && result.Loaded == 0)
            {
                return new DeadLetterNotFound(databaseKey, single);
            }

            if (letterId is not null || result.Loaded < RedriveChunk || result.Last is not { } last)
            {
                break;
            }

            after = last;
        }

        if (requeued && await ProcessPendingDatabaseDeletesAsync(dueOnly: false, cancellationToken).ConfigureAwait(false) is StorageFailure pendingFailure)
        {
            return pendingFailure;
        }

        return new DeadLettersRedriven(databaseKey, totals.Attempted, totals.Applied, totals.Resolved, totals.Parked, totals.Remaining);
    }

    private async ValueTask<RedriveChunkOutcome> RedriveChunkGatedAsync(string databaseKey, string? letterId, DeadLetterInfo? after, CancellationToken cancellationToken)
    {
        var isSystem = string.Equals(databaseKey, SystemDatabaseKey, StringComparison.Ordinal);
        PeerCursorOutcome tombstoneRead = isSystem ? 0L : await ReadTombstoneHlcAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        if (tombstoneRead is StorageFailure tombstoneFailure)
        {
            return tombstoneFailure;
        }

        var tombstoneHlc = tombstoneRead switch
        {
            long hlc => hlc,
            StorageFailure => 0L,
        };
        await using var lease = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        var opened = await OpenAndBootstrapLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            SqliteConnection conn => await RunRedriveChunkAsync(conn, isSystem, letterId, after, tombstoneHlc, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private async ValueTask<RedriveChunkOutcome> RunRedriveChunkAsync(
        SqliteConnection conn,
        bool isSystem,
        string? letterId,
        DeadLetterInfo? after,
        long tombstoneHlc,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var loaded = await LoadDeadLettersAsync(conn, letterId, after, cancellationToken).ConfigureAwait(false);
            var letters = loaded switch
            {
                IReadOnlyList<DeadLetterInfo> rows => rows,
                SqliteBusy => null,
                SqliteStorageFailure => null,
            };
            if (letters is null)
            {
                return loaded switch
                {
                    SqliteBusy b => new StorageFailure(b.Detail),
                    SqliteStorageFailure f => new StorageFailure(f.Detail),
                    IReadOnlyList<DeadLetterInfo> => new StorageFailure("Dead letters could not be read."),
                };
            }

            var tally = new RemoteBatchTally(null);
            var counts = new RedriveCounts(0, 0, 0, 0, 0);
            var requeued = false;
            for (var i = 0; i < letters.Count; i++)
            {
                var letter = letters[i];
                var requeue = isSystem && string.Equals(letter.ReasonCode, DeadLetterReasons.DatabaseNewerOps, StringComparison.Ordinal);
                var step = await RedriveLetterAsync(conn, tally, letter, requeue, tombstoneHlc, cancellationToken).ConfigureAwait(false);
                if (step is StorageFailure failure)
                {
                    return failure;
                }

                counts = counts.Add(step switch
                {
                    RedriveCounts c => c,
                    StorageFailure => new RedriveCounts(0, 0, 0, 0, 0),
                });
                requeued |= requeue;
            }

            if (counts.Applied > 0 && await RetryParkedOpsAsync(conn, tally, [.. tally.AppliedEntries], tombstoneHlc, cancellationToken).ConfigureAwait(false) is { } retryFailure)
            {
                return retryFailure;
            }

            var cleared = await ClearResolvedDeadLettersAsync(conn, null, tally.ResolvedOpIds, cancellationToken).ConfigureAwait(false);
            if (cleared is { } clearFailure)
            {
                return clearFailure;
            }

            return new RedriveChunkResult(counts, tally.AppliedEntries, letters.Count > 0 ? letters[^1] : null, letters.Count, requeued);
        }
    }

    private async ValueTask<RedriveStepOutcome> RedriveLetterAsync(
        SqliteConnection conn,
        RemoteBatchTally tally,
        DeadLetterInfo letter,
        bool requeueDatabaseDelete,
        long tombstoneHlc,
        CancellationToken cancellationToken)
    {
        var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
        if (requeueDatabaseDelete)
        {
            return await RemoveLetterAsync(conn, letter, requeueDatabaseDelete, now, static () => { }, new RedriveCounts(1, 0, 0, 1, 0), cancellationToken).ConfigureAwait(false);
        }

        var outcome = tombstoneHlc > 0 && letter.Op.Hlc <= tombstoneHlc
            ? new RemoteOpSuperseded(letter.Op.OpId, 0, tombstoneHlc, OpLogKinds.DatabaseDelete)
            : await ApplyRemoteEntryAsync(conn, letter.Op, cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            RemoteOpApplied applied => await RemoveLetterAsync(conn, letter, false, now, () => tally.RecordRetried(letter.Op, applied), new RedriveCounts(1, 1, 0, 0, 0), cancellationToken).ConfigureAwait(false),
            RemoteOpDuplicate => await RemoveLetterAsync(conn, letter, false, now, static () => { }, new RedriveCounts(1, 0, 1, 0, 0), cancellationToken).ConfigureAwait(false),
            RemoteOpSuperseded => await RemoveLetterAsync(conn, letter, false, now, static () => { }, new RedriveCounts(1, 0, 1, 0, 0), cancellationToken).ConfigureAwait(false),
            RemoteOpDeferred deferred => await ParkLetterAsync(conn, letter, deferred.Reason, now, cancellationToken).ConfigureAwait(false),
            RemoteOpInvalid invalid => await KeepLetterAsync(conn, letter, DeadLetterReasons.Invalid, invalid.Reason, now, string.Empty, cancellationToken).ConfigureAwait(false),
            StorageFailure failure => failure,
        };
    }

    private static async ValueTask<RedriveStepOutcome> RemoveLetterAsync(
        SqliteConnection conn,
        DeadLetterInfo letter,
        bool requeueDatabaseDelete,
        string now,
        Action record,
        RedriveCounts counts,
        CancellationToken cancellationToken)
    {
        await using var tx = conn.BeginTransaction();
        var removed = MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(conn, tx, "DELETE FROM _ts_dead_letters WHERE letter_id = @id;", [("@id", letter.LetterId)], cancellationToken).ConfigureAwait(false));
        if (removed is null && requeueDatabaseDelete && EngineJson.ParseDatabaseDelete(letter.Op.Payload ?? string.Empty) is DatabaseDeletePayload payload)
        {
            removed = MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(
                conn,
                tx,
                ReplicationSchema.UpsertPendingDatabaseDeleteSql,
                [
                    ("@key", payload.DatabaseKey),
                    ("@opId", letter.Op.OpId),
                    ("@hlc", letter.Op.Hlc),
                    ("@origin", letter.Op.OriginNode),
                    ("@reason", "Re-driven from the dead-letter table."),
                    ("@attempts", letter.Attempts),
                    ("@at", now),
                ],
                cancellationToken).ConfigureAwait(false));
        }

        if (removed is { } failure)
        {
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return failure;
        }

        if (MapReplicationWriteFailure(await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false)) is { } commitFailure)
        {
            return commitFailure;
        }

        record();
        return counts;
    }

    private async ValueTask<RedriveStepOutcome> ParkLetterAsync(SqliteConnection conn, DeadLetterInfo letter, string reason, string now, CancellationToken cancellationToken)
    {
        var resolved = await ResolveWaitKeyAsync(conn, letter.Op, cancellationToken).ConfigureAwait(false);
        if (resolved is StorageFailure keyFailure)
        {
            return keyFailure;
        }

        var waitKey = resolved switch
        {
            string found => found,
            StorageFailure => string.Empty,
        };
        await using var tx = conn.BeginTransaction();
        var parked = await ParkDeferredAsync(conn, tx, letter.Op, letter.SourcePeer, reason, waitKey, cancellationToken).ConfigureAwait(false);
        var outcome = parked switch
        {
            int rows when rows > 0 => MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(conn, tx, "DELETE FROM _ts_dead_letters WHERE letter_id = @id;", [("@id", letter.LetterId)], cancellationToken).ConfigureAwait(false)),
            int => null,
            SqliteUniqueViolation u => new StorageFailure(u.Detail),
            SqliteForeignKeyViolation fk => new StorageFailure(fk.Detail),
            SqliteConstraintViolation c => new StorageFailure(c.Detail),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => (StorageFailure?)new StorageFailure(f.Detail),
        };
        if (outcome is { } failure)
        {
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return failure;
        }

        if (MapReplicationWriteFailure(await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false)) is { } commitFailure)
        {
            return commitFailure;
        }

        return parked is int count && count > 0
            ? new RedriveCounts(1, 0, 0, 1, 0)
            : await KeepLetterAsync(conn, letter, DeadLetterReasons.ParkCapacity, ParkCapacityReason(reason), now, waitKey, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<RedriveStepOutcome> KeepLetterAsync(SqliteConnection conn, DeadLetterInfo letter, string reasonCode, string reason, string now, string waitKey, CancellationToken cancellationToken)
    {
        var updated = await SqliteAdapter.ExecuteAsync(
            conn,
            transaction: null,
            "UPDATE _ts_dead_letters SET attempts = attempts + 1, reason_code = @code, reason = @reason, last_attempt_at = @now, wait_key = @waitKey WHERE letter_id = @id;",
            [("@id", letter.LetterId), ("@code", reasonCode), ("@reason", reason), ("@now", now), ("@waitKey", waitKey)],
            cancellationToken).ConfigureAwait(false);
        return MapReplicationWriteFailure(updated) is { } failure ? failure : new RedriveCounts(1, 0, 0, 0, 1);
    }

    private static async ValueTask<StorageFailure?> WriteDeadLettersAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        IReadOnlyList<PendingDeadLetter> letters,
        string now,
        CancellationToken cancellationToken)
    {
        for (var i = 0; i < letters.Count; i++)
        {
            var letter = letters[i];
            var entry = letter.Entry;
            var written = await SqliteAdapter.ExecuteAsync(
                conn,
                tx,
                UpsertDeadLetterSql,
                [
                    ("@letterId", letter.LetterId ?? DeadLetterId(entry, letter.SourcePeer)),
                    ("@opId", entry.OpId ?? string.Empty),
                    ("@sourcePeer", letter.SourcePeer),
                    ("@sourceSeq", entry.Seq),
                    ("@origin", entry.OriginNode),
                    ("@hlc", entry.Hlc),
                    ("@kind", entry.Kind),
                    ("@collection", entry.Collection),
                    ("@docId", entry.DocId),
                    ("@payload", entry.Payload),
                    ("@createdAt", entry.CreatedAt),
                    ("@reasonCode", letter.ReasonCode),
                    ("@reason", letter.Reason ?? string.Empty),
                    ("@attempts", letter.Attempts),
                    ("@firstAt", letter.FirstAttemptAt ?? now),
                    ("@now", now),
                    ("@waitKey", letter.WaitKey),
                    ("@max", MaxDeadLetters),
                ],
                cancellationToken).ConfigureAwait(false);
            if (written is int stored && stored == 0)
            {
                written = await SqliteAdapter.ExecuteAsync(conn, tx, CountDroppedDeadLetterSql, [("@key", DeadLettersDroppedMetaKey)], cancellationToken).ConfigureAwait(false);
            }

            if (MapReplicationWriteFailure(written) is { } failure)
            {
                return failure;
            }
        }

        return null;
    }

    private static string DeadLetterId(OpLogEntry entry, string sourcePeer) =>
        string.IsNullOrWhiteSpace(entry.OpId) ? $"{sourcePeer}#{entry.Seq}#{entry.Hlc}" : entry.OpId;

    private static async ValueTask<StorageFailure?> ClearResolvedDeadLettersAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        List<string> opIds,
        CancellationToken cancellationToken)
    {
        if (opIds.Count == 0)
        {
            return null;
        }

        var any = await SqliteAdapter.ScalarAsync(conn, tx, "SELECT EXISTS (SELECT 1 FROM _ts_dead_letters);", [], cancellationToken).ConfigureAwait(false);
        var present = any switch
        {
            SqliteScalarValue { Value: long flag } => (bool?)(flag != 0),
            SqliteScalarValue => false,
            SqliteUniqueViolation => null,
            SqliteForeignKeyViolation => null,
            SqliteConstraintViolation => null,
            SqliteBusy => null,
            SqliteStorageFailure => null,
        };
        if (present is not { } exists)
        {
            return any switch
            {
                SqliteUniqueViolation u => new StorageFailure(u.Detail),
                SqliteForeignKeyViolation fk => new StorageFailure(fk.Detail),
                SqliteConstraintViolation c => new StorageFailure(c.Detail),
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
                SqliteScalarValue => null,
            };
        }

        for (var start = 0; exists && start < opIds.Count; start += ResolvedLookupChunk)
        {
            var count = Math.Min(ResolvedLookupChunk, opIds.Count - start);
            var parameters = new List<(string Name, object? Value)>(count);
            var names = new string[count];
            for (var i = 0; i < count; i++)
            {
                names[i] = $"@id{i}";
                parameters.Add((names[i], opIds[start + i]));
            }

            var deleted = await SqliteAdapter.ExecuteAsync(conn, tx, $"DELETE FROM _ts_dead_letters WHERE letter_id IN ({string.Join(", ", names)});", parameters, cancellationToken).ConfigureAwait(false);
            if (MapReplicationWriteFailure(deleted) is { } failure)
            {
                return failure;
            }
        }

        return null;
    }

    private static async ValueTask<ListDeadLettersOutcome> ReadDeadLettersAsync(SqliteConnection conn, int limit, CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var rows = await SqliteAdapter.QueryAsync(
                conn,
                transaction: null,
                $"SELECT {DeadLetterColumns} FROM _ts_dead_letters ORDER BY hlc ASC, letter_id ASC LIMIT @limit;",
                [("@limit", limit)],
                ReadDeadLetter,
                cancellationToken).ConfigureAwait(false);
            return rows switch
            {
                IReadOnlyList<DeadLetterInfo> found => (ListDeadLettersOutcome)found,
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
    }

    private static ValueTask<SqliteQueryOutcome<DeadLetterInfo>> LoadDeadLettersAsync(SqliteConnection conn, string? letterId, DeadLetterInfo? after, CancellationToken cancellationToken) =>
        (letterId, after) switch
        {
            ({ } id, _) => SqliteAdapter.QueryAsync(
                conn,
                transaction: null,
                $"SELECT {DeadLetterColumns} FROM _ts_dead_letters WHERE letter_id = @id;",
                [("@id", id)],
                ReadDeadLetter,
                cancellationToken),
            (null, { } last) => SqliteAdapter.QueryAsync(
                conn,
                transaction: null,
                $"""
                SELECT {DeadLetterColumns} FROM _ts_dead_letters
                WHERE (hlc, letter_id) > (@hlc, @id)
                ORDER BY hlc ASC, letter_id ASC LIMIT @limit;
                """,
                [("@hlc", last.Op.Hlc), ("@id", last.LetterId), ("@limit", RedriveChunk)],
                ReadDeadLetter,
                cancellationToken),
            (null, null) => SqliteAdapter.QueryAsync(
                conn,
                transaction: null,
                $"SELECT {DeadLetterColumns} FROM _ts_dead_letters ORDER BY hlc ASC, letter_id ASC LIMIT @limit;",
                [("@limit", RedriveChunk)],
                ReadDeadLetter,
                cancellationToken),
        };

    private static DeadLetterInfo ReadDeadLetter(SqliteDataReader reader) =>
        new(
            reader.GetString(0),
            new OpLogEntry(
                reader.GetInt64(1),
                reader.GetString(2),
                NullableString(reader, 3)!,
                reader.GetInt64(4),
                NullableString(reader, 5)!,
                NullableString(reader, 6)!,
                NullableString(reader, 7),
                NullableString(reader, 8)!,
                NullableString(reader, 9)!),
            reader.GetString(10),
            reader.GetString(11),
            reader.GetString(12),
            reader.GetInt32(13),
            reader.GetString(14),
            reader.GetString(15));

    private static string? NullableString(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    public async ValueTask<ReplicationBacklogOutcome> GetReplicationBacklogAsync(string databaseKey, CancellationToken cancellationToken = default)
    {
        if (!DatabaseExists(databaseKey))
        {
            return ReplicationBacklog.Empty;
        }

        var opened = await OpenAndBootstrapAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            SqliteConnection conn => await ReadBacklogAndCloseAsync(conn, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<ReplicationBacklogOutcome> ReadBacklogAndCloseAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        await using (conn)
        {
            return await ReadBacklogAsync(conn, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async ValueTask<ReplicationBacklogOutcome> ReadBacklogAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        var rows = await SqliteAdapter.QueryAsync(
            conn,
            transaction: null,
            BacklogSql,
            [("@dropped", DeadLettersDroppedMetaKey)],
            static reader => new BacklogRow(reader.GetInt32(0), reader.GetString(1), reader.GetInt64(2), reader.IsDBNull(3) ? null : reader.GetString(3)),
            cancellationToken).ConfigureAwait(false);
        return rows switch
        {
            IReadOnlyList<BacklogRow> found => ToBacklog(found),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static ReplicationBacklog ToBacklog(IReadOnlyList<BacklogRow> rows)
    {
        var parked = 0;
        string? oldestParked = null;
        var deadLettered = 0;
        var byReason = new List<DeadLetterReasonCount>();
        var pendingDeletes = 0;
        string? oldestPendingDelete = null;
        long dropped = 0;
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            switch (row.Source)
            {
                case 0:
                    parked = (int)row.Count;
                    oldestParked = row.OldestAt;
                    break;
                case 1:
                    deadLettered += (int)row.Count;
                    byReason.Add(new DeadLetterReasonCount(row.ReasonCode, (int)row.Count, row.OldestAt ?? string.Empty));
                    break;
                case 2:
                    pendingDeletes = (int)row.Count;
                    oldestPendingDelete = row.OldestAt;
                    break;
                default:
                    dropped = row.Count;
                    break;
            }
        }

        return parked == 0 && deadLettered == 0 && pendingDeletes == 0 && dropped == 0
            ? ReplicationBacklog.Empty
            : new ReplicationBacklog(parked, oldestParked, deadLettered, byReason, pendingDeletes, oldestPendingDelete, dropped);
    }
}
