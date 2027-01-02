using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private const int MaxDeadLetters = 10_000;

    private const int RedriveChunk = 256;

    private const int ResolvedLookupChunk = 400;

    private const string UpsertDeadLetterSql = """
        INSERT INTO _ts_dead_letters (letter_id, op_id, source_peer, source_seq, origin_node, hlc, kind, collection, doc_id, payload, created_at, reason_code, reason, attempts, first_attempt_at, last_attempt_at, epoch_hlc, epoch_origin)
        SELECT @letterId, @opId, @sourcePeer, @sourceSeq, @origin, @hlc, @kind, @collection, @docId, @payload, @createdAt, @reasonCode, @reason, @attempts, @firstAt, @now, @epochHlc, @epochOrigin
        WHERE (SELECT COUNT(*) FROM _ts_dead_letters WHERE reason_code = @invalid) < @max OR EXISTS (SELECT 1 FROM _ts_dead_letters WHERE letter_id = @letterId)
        ON CONFLICT(letter_id) DO UPDATE SET
            attempts = _ts_dead_letters.attempts + excluded.attempts,
            reason_code = excluded.reason_code,
            reason = excluded.reason,
            last_attempt_at = excluded.last_attempt_at,
            epoch_origin = CASE WHEN _ts_dead_letters.epoch_hlc IS NULL THEN excluded.epoch_origin ELSE _ts_dead_letters.epoch_origin END,
            epoch_hlc = COALESCE(_ts_dead_letters.epoch_hlc, excluded.epoch_hlc);
        """;

    private const string RedriveLettersSql = """
        SELECT letter_id, source_seq, op_id, origin_node, hlc, kind, collection, doc_id, payload, created_at, source_peer, epoch_hlc, epoch_origin
        FROM _ts_dead_letters
        WHERE reason_code = @invalid AND (hlc, letter_id) > (@hlc, @id)
        ORDER BY hlc ASC, letter_id ASC LIMIT @limit;
        """;

    private const string BacklogCountsSql = """
        SELECT (SELECT COUNT(*) FROM _ts_deferred_ops), (SELECT COUNT(*) FROM _ts_dead_letters), (SELECT COUNT(*) FROM _ts_pending_db_deletes);
        """;

    private const string CustomerBacklogCountsSql = """
        SELECT (SELECT COUNT(*) FROM _ts_deferred_ops), (SELECT COUNT(*) FROM _ts_dead_letters), 0;
        """;

    private readonly ConcurrentDictionary<string, DatabaseBacklog> _databaseBacklogs = new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, RedriveProgress> _invalidRedrive = new(StringComparer.Ordinal);

    private readonly ConcurrentDictionary<string, byte> _stoppedStreams = new(StringComparer.Ordinal);

    public ReplicationBacklog LastReplicationBacklog { get; private set; } = ReplicationBacklog.Empty;

    private readonly record struct DatabaseBacklog(int Parked, int DeadLetters, string? RetryFailure);

    private sealed record RedriveProgress(long Hlc, string LetterId, bool Done);

    private sealed record RedriveLetter(string LetterId, OpLogEntry Op, string SourcePeer);

    private readonly record struct BacklogCounts(int Parked, int DeadLetters, int PendingDeletes);

    private readonly union BacklogCountsOutcome(BacklogCounts, StorageFailure);

    private readonly union LetterRoomOutcome(int, StorageFailure);

    public bool RecordReplicationStreamStopped(string databaseKey, string peerNode, ReplicationStreamDirection direction) =>
        _stoppedStreams.TryAdd(StreamKey(databaseKey, peerNode, direction), 0);

    public bool RecordReplicationStreamProgress(string databaseKey, string peerNode, ReplicationStreamDirection direction) =>
        !_stoppedStreams.IsEmpty && _stoppedStreams.TryRemove(StreamKey(databaseKey, peerNode, direction), out _);

    private static string StreamKey(string databaseKey, string peerNode, ReplicationStreamDirection direction) => $"{databaseKey}\n{peerNode}\n{direction}";

    public async ValueTask<ReplicationBacklogOutcome> GetReplicationBacklogAsync(CancellationToken cancellationToken = default)
    {
        var parked = 0;
        var letters = 0;
        var databases = 0;
        string? retryFailure = null;
        foreach (var (databaseKey, backlog) in _databaseBacklogs)
        {
            retryFailure ??= backlog.RetryFailure is { } detail ? $"{databaseKey}: {detail}" : null;
            if (!string.Equals(databaseKey, SystemDatabaseKey, StringComparison.Ordinal))
            {
                parked += backlog.Parked;
                letters += backlog.DeadLetters;
                databases++;
            }
        }

        foreach (var stream in _stoppedStreams.Keys)
        {
            if (!DatabaseExists(stream[..stream.IndexOf('\n', StringComparison.Ordinal)]))
            {
                _stoppedStreams.TryRemove(stream, out _);
            }
        }

        var system = DatabaseExists(SystemDatabaseKey)
            ? await ReadSystemBacklogAsync(cancellationToken).ConfigureAwait(false)
            : new BacklogCounts(0, 0, 0);
        ReplicationBacklogOutcome outcome = system switch
        {
            BacklogCounts counts => new ReplicationBacklog(
                parked + counts.Parked,
                letters + counts.DeadLetters,
                databases + (counts.Parked + counts.DeadLetters > 0 ? 1 : 0),
                counts.PendingDeletes,
                _stoppedStreams.Count,
                retryFailure,
                Volatile.Read(ref _pendingPassFailure)),
            StorageFailure failure => failure,
        };
        if (outcome is ReplicationBacklog current)
        {
            LastReplicationBacklog = current;
        }

        return outcome;
    }

    private async ValueTask<BacklogCountsOutcome> ReadSystemBacklogAsync(CancellationToken cancellationToken)
    {
        var opened = await OpenAndBootstrapAsync(SystemDatabaseKey, cancellationToken).ConfigureAwait(false);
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
            return await ReadBacklogCountsAsync(conn, isPlatform: true, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async ValueTask<BacklogCountsOutcome> ReadBacklogCountsAsync(SqliteConnection conn, bool isPlatform, CancellationToken cancellationToken)
    {
        var rows = await SqliteAdapter.QueryAsync(
            conn,
            transaction: null,
            isPlatform ? BacklogCountsSql : CustomerBacklogCountsSql,
            [],
            static reader => new BacklogCounts(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2)),
            cancellationToken).ConfigureAwait(false);
        return rows switch
        {
            IReadOnlyList<BacklogCounts> found when found.Count > 0 => found[0],
            IReadOnlyList<BacklogCounts> => new BacklogCounts(0, 0, 0),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private async ValueTask RefreshDatabaseBacklogAsync(
        SqliteConnection conn,
        string databaseKey,
        RemoteBatchTally tally,
        RetryBacklog before,
        CancellationToken cancellationToken)
    {
        if (!before.Parked && !before.InvalidLetters && tally.ParkedCount == 0 && tally.DeadLetters.Count == 0
            && tally.RetryFailure is null && !_databaseBacklogs.ContainsKey(databaseKey))
        {
            return;
        }

        if (await ReadBacklogCountsAsync(conn, IsPlatformDatabaseKey(databaseKey), cancellationToken).ConfigureAwait(false) is not BacklogCounts counts)
        {
            return;
        }

        if (counts.Parked == 0 && counts.DeadLetters == 0 && tally.RetryFailure is null)
        {
            _databaseBacklogs.TryRemove(databaseKey, out _);
            return;
        }

        _databaseBacklogs[databaseKey] = new DatabaseBacklog(counts.Parked, counts.DeadLetters, tally.RetryFailure?.Detail);
    }

    private void ForgetReplicationBacklog(string databaseKey)
    {
        _databaseBacklogs.TryRemove(databaseKey, out _);
        _invalidRedrive.TryRemove(databaseKey, out _);
        ForgetStaleIncarnations(databaseKey);
    }

    private async ValueTask<IReadOnlyList<OpLogEntry>> RedriveInvalidLettersAsync(
        SqliteConnection conn,
        string databaseKey,
        RemoteBatchTally tally,
        long tombstoneHlc,
        CancellationToken cancellationToken)
    {
        var progress = _invalidRedrive.TryGetValue(databaseKey, out var known) ? known : new RedriveProgress(long.MinValue, string.Empty, false);
        if (progress.Done)
        {
            return [];
        }

        var loaded = await SqliteAdapter.QueryAsync(
            conn,
            transaction: null,
            RedriveLettersSql,
            [("@invalid", DeadLetterReasons.Invalid), ("@hlc", progress.Hlc), ("@id", progress.LetterId), ("@limit", RedriveChunk)],
            static reader => new RedriveLetter(reader.GetString(0), ReadEntry(reader, 1, 11), reader.GetString(10)),
            cancellationToken).ConfigureAwait(false);
        if (loaded is not IReadOnlyList<RedriveLetter> letters)
        {
            tally.NoteRetryFailure(loaded switch
            {
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
                IReadOnlyList<RedriveLetter> => new StorageFailure("Dead letters could not be read."),
            });
            return [];
        }

        var applied = new List<OpLogEntry>();
        var stopped = false;
        for (var i = 0; i < letters.Count && !stopped; i++)
        {
            stopped = !await RedriveLetterAsync(conn, tally, letters[i], tombstoneHlc, applied, cancellationToken).ConfigureAwait(false);
            if (!stopped)
            {
                progress = new RedriveProgress(letters[i].Op.Hlc, letters[i].LetterId, false);
            }
        }

        _invalidRedrive[databaseKey] = progress with { Done = !stopped && letters.Count < RedriveChunk };
        tally.MoreDue |= !stopped && letters.Count == RedriveChunk;
        return applied;
    }

    private async ValueTask<bool> RedriveLetterAsync(
        SqliteConnection conn,
        RemoteBatchTally tally,
        RedriveLetter letter,
        long tombstoneHlc,
        List<OpLogEntry> applied,
        CancellationToken cancellationToken)
    {
        var outcome = tombstoneHlc > 0 && letter.Op.Hlc <= tombstoneHlc
            ? new RemoteOpSuperseded(letter.Op.OpId, 0, tombstoneHlc, OpLogKinds.DatabaseDelete)
            : await ApplyRemoteEntryAsync(conn, tally.DatabaseKey, letter.Op, cancellationToken).ConfigureAwait(false);
        switch (outcome)
        {
            case RemoteOpApplied done:
                tally.RecordRetried(letter.Op, done);
                tally.Resolve(letter.LetterId);
                TrackAppliedDatabaseDelete(letter.Op);
                applied.Add(letter.Op);
                return true;
            case RemoteOpDuplicate:
                tally.Resolve(letter.LetterId);
                return true;
            case RemoteOpSuperseded superseded:
                tally.NoteSuperseded(letter.Op, superseded);
                tally.Resolve(letter.LetterId);
                return true;
            case RemoteOpInvalid:
                return true;
            case RemoteOpDeferred deferred:
                return await ParkRedrivenLetterAsync(conn, tally, letter, deferred, cancellationToken).ConfigureAwait(false);
            case StorageFailure failure:
                tally.NoteRetryFailure(failure);
                return false;
        }

        return false;
    }

    private async ValueTask<bool> ParkRedrivenLetterAsync(SqliteConnection conn, RemoteBatchTally tally, RedriveLetter letter, RemoteOpDeferred deferred, CancellationToken cancellationToken)
    {
        var resolved = await ResolveWaitKeyAsync(conn, tally.Schemas, letter.Op, deferred, cancellationToken).ConfigureAwait(false);
        if (resolved is StorageFailure keyFailure)
        {
            tally.NoteRetryFailure(keyFailure);
            return false;
        }

        var waitKey = resolved switch
        {
            string found => found,
            StorageFailure => string.Empty,
        };
        await using var tx = conn.BeginTransaction();
        var parked = await ParkDeferredAsync(conn, tx, letter.Op, letter.SourcePeer, deferred.Reason, waitKey, cancellationToken).ConfigureAwait(false);
        var failure = parked switch
        {
            int rows when rows > 0 => MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(
                conn,
                tx,
                "DELETE FROM _ts_dead_letters WHERE letter_id = @id;",
                [("@id", letter.LetterId)],
                cancellationToken).ConfigureAwait(false)),
            int => null,
            SqliteUniqueViolation u => new StorageFailure(u.Detail),
            SqliteForeignKeyViolation fk => new StorageFailure(fk.Detail),
            SqliteConstraintViolation c => new StorageFailure(c.Detail),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => (StorageFailure?)new StorageFailure(f.Detail),
        };
        if (failure is not null || parked is not int count || count == 0)
        {
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            if (failure is { } stopped)
            {
                tally.NoteRetryFailure(stopped);
            }

            return false;
        }

        if (MapReplicationWriteFailure(await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false)) is { } commitFailure)
        {
            tally.NoteRetryFailure(commitFailure);
            return false;
        }

        tally.Waiters = true;
        return true;
    }

    private static async ValueTask<LetterRoomOutcome> DeadLetterRoomAsync(SqliteConnection conn, int reserved, CancellationToken cancellationToken)
    {
        var count = await SqliteAdapter.ScalarAsync(
            conn,
            null,
            "SELECT COUNT(*) FROM _ts_dead_letters WHERE reason_code = @invalid;",
            [("@invalid", DeadLetterReasons.Invalid)],
            cancellationToken).ConfigureAwait(false);
        return count switch
        {
            SqliteScalarValue { Value: long stored } => (int)Math.Max(0, MaxDeadLetters - stored - reserved),
            SqliteScalarValue => new StorageFailure("The dead-letter count is not an integer."),
            SqliteUniqueViolation u => new StorageFailure(u.Detail),
            SqliteForeignKeyViolation fk => new StorageFailure(fk.Detail),
            SqliteConstraintViolation c => new StorageFailure(c.Detail),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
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
            var letterId = letter.LetterId ?? DeadLetterId(entry, letter.SourcePeer);
            var written = await SqliteAdapter.ExecuteAsync(
                conn,
                tx,
                UpsertDeadLetterSql,
                [
                    ("@letterId", letterId),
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
                    ("@max", MaxDeadLetters),
                    ("@invalid", DeadLetterReasons.Invalid),
                    ("@epochHlc", entry.Epoch?.Hlc),
                    ("@epochOrigin", entry.Epoch?.OriginNode),
                ],
                cancellationToken).ConfigureAwait(false);
            var failure = written is int stored && stored == 0
                ? new StorageFailure($"The dead-letter table is full ({MaxDeadLetters} letters); letter '{letterId}' was not stored.")
                : MapReplicationWriteFailure(written);
            if (failure is { } stopped)
            {
                return stopped;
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
        if (MapScalarFailure(any) is { } readFailure)
        {
            return readFailure;
        }

        if (any is not SqliteScalarValue { Value: long flag } || flag == 0)
        {
            return null;
        }

        for (var start = 0; start < opIds.Count; start += ResolvedLookupChunk)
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

    private static string? NullableString(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
}
