using Microsoft.Data.Sqlite;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private const int MaxParkedOps = 10_000;

    private const int WokenRetryBatch = 256;

    private const int DueRetryBatch = 64;

    private const int ParkedRetryPasses = 8;

    private const int CapacityRefillBatch = 64;

    private const int WaitKeyLookupChunk = 400;

    private const int MaxListedDeferredOps = 1000;

    private static readonly TimeSpan ParkBaseBackoff = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan ParkMaxBackoff = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan LongParkMaxBackoff = TimeSpan.FromHours(1);

    private static readonly TimeSpan LongParkAge = TimeSpan.FromHours(24);

    private const string ParkDeferredSql = """
        INSERT INTO _ts_deferred_ops (op_id, source_peer, source_seq, origin_node, hlc, kind, collection, doc_id, payload, created_at, attempts, reason, first_deferred_at, last_attempt_at, next_attempt_at, wait_key, retries)
        SELECT @opId, @sourcePeer, @sourceSeq, @origin, @hlc, @kind, @collection, @docId, @payload, @createdAt, 0, @reason, @now, @now, @next, @waitKey, 0
        WHERE (SELECT COUNT(*) FROM _ts_deferred_ops) < @max OR EXISTS (SELECT 1 FROM _ts_deferred_ops WHERE op_id = @opId)
        ON CONFLICT(op_id) DO UPDATE SET retries = retries + 1, reason = excluded.reason, last_attempt_at = excluded.last_attempt_at,
            next_attempt_at = excluded.next_attempt_at, wait_key = excluded.wait_key;
        """;

    private const string RescheduleParkedSql = """
        UPDATE _ts_deferred_ops SET retries = retries + 1, reason = @reason, last_attempt_at = @now, next_attempt_at = @next, wait_key = @waitKey
        WHERE op_id = @opId;
        """;

    private const string RescheduleLetterSql = """
        UPDATE _ts_dead_letters SET attempts = attempts + 1, reason = @reason, last_attempt_at = @now, wait_key = @waitKey
        WHERE letter_id = @opId;
        """;

    private const string ParkedColumns = "source_seq, op_id, origin_node, hlc, kind, collection, doc_id, payload, created_at, retries, source_peer, first_deferred_at";

    private const string LetterAsParkedColumns = "source_seq, op_id, origin_node, hlc, kind, collection, doc_id, payload, created_at, attempts, source_peer, first_attempt_at, letter_id, reason";

    private const string WaitKeyDdl = "ddl";

    private const string AnyRetryBacklogSql =
        "SELECT EXISTS (SELECT 1 FROM _ts_deferred_ops) OR EXISTS (SELECT 1 FROM _ts_dead_letters WHERE reason_code = @code);";

    private readonly record struct ParkedOp(OpLogEntry Entry, string SourcePeer, int Retries, string FirstDeferredAt)
    {
        public string? LetterId { get; init; }

        public string Reason { get; init; } = string.Empty;
    }

    private readonly record struct Reschedule(string Id, string Reason, string Next, string WaitKey, bool Letter);

    private sealed class RetryPass
    {
        public List<string> SettledParked { get; } = [];

        public List<string> SettledLetters { get; } = [];

        public List<PendingDeadLetter> Invalid { get; } = [];

        public List<string> InvalidParked { get; } = [];

        public List<Reschedule> Reschedules { get; } = [];

        public List<OpLogEntry> Applied { get; } = [];
    }

    private readonly union WaitKeyOutcome(string, StorageFailure);

    public async ValueTask<ListDeferredOpsOutcome> ListDeferredOpsAsync(string databaseKey, int limit, CancellationToken cancellationToken = default)
    {
        if (!DatabaseExists(databaseKey))
        {
            return Array.Empty<DeferredOpInfo>();
        }

        var opened = await OpenAndBootstrapAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            SqliteConnection conn => await ReadDeferredOpsAsync(conn, Math.Clamp(limit, 1, MaxListedDeferredOps), cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<ListDeferredOpsOutcome> ReadDeferredOpsAsync(SqliteConnection conn, int limit, CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var rows = await SqliteAdapter.QueryAsync(
                conn,
                transaction: null,
                """
                SELECT op_id, origin_node, hlc, kind, collection, doc_id, retries, reason, first_deferred_at, last_attempt_at, next_attempt_at, wait_key
                FROM _ts_deferred_ops ORDER BY hlc ASC, origin_node ASC LIMIT @limit;
                """,
                [("@limit", limit)],
                static reader => new DeferredOpInfo(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetInt64(2),
                    reader.GetString(3),
                    reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.GetInt32(6),
                    reader.GetString(7),
                    reader.GetString(8),
                    reader.GetString(9),
                    reader.GetString(10),
                    reader.GetString(11)),
                cancellationToken).ConfigureAwait(false);
            return rows switch
            {
                IReadOnlyList<DeferredOpInfo> found => (ListDeferredOpsOutcome)found,
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
        }
    }

    private async ValueTask<SqliteWriteOutcome> ParkDeferredAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        OpLogEntry entry,
        string? sourcePeerNode,
        string reason,
        string waitKey,
        CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        return await SqliteAdapter.ExecuteAsync(
            conn,
            tx,
            ParkDeferredSql,
            [
                ("@opId", entry.OpId),
                ("@sourcePeer", sourcePeerNode ?? string.Empty),
                ("@sourceSeq", entry.Seq),
                ("@origin", entry.OriginNode),
                ("@hlc", entry.Hlc),
                ("@kind", entry.Kind),
                ("@collection", entry.Collection),
                ("@docId", entry.DocId),
                ("@payload", entry.Payload),
                ("@createdAt", entry.CreatedAt),
                ("@reason", reason),
                ("@now", QueryCompiler.FormatTimestamp(now)),
                ("@next", QueryCompiler.FormatTimestamp(now + ParkBaseBackoff)),
                ("@waitKey", waitKey),
                ("@max", MaxParkedOps),
            ],
            cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<StorageFailure?> RetryParkedOpsAsync(
        SqliteConnection conn,
        RemoteBatchTally tally,
        IReadOnlyList<OpLogEntry> appliedInBatch,
        long tombstoneHlc,
        CancellationToken cancellationToken)
    {
        var backlog = await SqliteAdapter.ScalarAsync(conn, null, AnyRetryBacklogSql, [("@code", DeadLetterReasons.ParkCapacity)], cancellationToken).ConfigureAwait(false);
        if (MapScalarFailure(backlog) is { } backlogFailure)
        {
            return backlogFailure;
        }

        if (backlog is SqliteScalarValue { Value: long any } && any == 0)
        {
            return null;
        }

        var wake = WakeKeys(appliedInBatch);
        var freed = 0;
        for (var pass = 0; pass < ParkedRetryPasses; pass++)
        {
            var loaded = await LoadRetryCandidatesAsync(conn, wake, includeDue: pass == 0, cancellationToken).ConfigureAwait(false);
            if (loaded is StorageFailure loadFailure)
            {
                return loadFailure;
            }

            var (candidates, saturated) = loaded switch
            {
                RetryCandidates found => found,
                StorageFailure => new RetryCandidates([], false),
            };
            if (candidates.Count == 0)
            {
                break;
            }

            var round = new RetryPass();
            for (var i = 0; i < candidates.Count; i++)
            {
                tally.AnnounceIfDue();
                if (await RetryCandidateAsync(conn, tally, round, candidates[i], tombstoneHlc, cancellationToken).ConfigureAwait(false) is { } retryFailure)
                {
                    return retryFailure;
                }
            }

            if (await CommitRetryPassAsync(conn, round, cancellationToken).ConfigureAwait(false) is { } commitFailure)
            {
                return commitFailure;
            }

            for (var i = 0; i < round.InvalidParked.Count; i++)
            {
                tally.RecordMovedToDeadLetters();
            }

            var progressed = round.SettledParked.Count + round.SettledLetters.Count + round.Invalid.Count;
            freed += round.SettledParked.Count + round.InvalidParked.Count;
            wake = saturated && progressed > 0 ? [.. wake.Union(WakeKeys(round.Applied), StringComparer.Ordinal)] : WakeKeys(round.Applied);
            if (wake.Count == 0)
            {
                break;
            }
        }

        return freed > 0 ? await RefillFromCapacityLettersAsync(conn, cancellationToken).ConfigureAwait(false) : null;
    }

    private async ValueTask<StorageFailure?> RetryCandidateAsync(
        SqliteConnection conn,
        RemoteBatchTally tally,
        RetryPass round,
        ParkedOp op,
        long tombstoneHlc,
        CancellationToken cancellationToken)
    {
        var outcome = tombstoneHlc > 0 && op.Entry.Hlc <= tombstoneHlc
            ? new RemoteOpSuperseded(op.Entry.OpId, 0, tombstoneHlc, OpLogKinds.DatabaseDelete)
            : await ApplyRemoteEntryAsync(conn, op.Entry, cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            RemoteOpApplied applied => RetriedApplied(tally, round, op, applied),
            RemoteOpDuplicate => Settle(round, op),
            RemoteOpSuperseded => Settle(round, op),
            RemoteOpInvalid invalid => RetriedInvalid(round, op, invalid),
            RemoteOpDeferred deferred => await RescheduleAsync(conn, round, op, deferred.Reason, cancellationToken).ConfigureAwait(false),
            StorageFailure failure => failure,
        };
    }

    private static StorageFailure? RetriedApplied(RemoteBatchTally tally, RetryPass round, ParkedOp op, RemoteOpApplied applied)
    {
        tally.RecordRetried(op.Entry, applied);
        round.Applied.Add(op.Entry);
        return Settle(round, op);
    }

    private static StorageFailure? RetriedInvalid(RetryPass round, ParkedOp op, RemoteOpInvalid invalid)
    {
        round.Invalid.Add(new PendingDeadLetter(op.Entry, op.SourcePeer, DeadLetterReasons.Invalid, invalid.Reason, 1, op.FirstDeferredAt) { LetterId = op.LetterId });
        if (op.LetterId is null)
        {
            round.InvalidParked.Add(op.Entry.OpId);
        }

        return null;
    }

    private static StorageFailure? Settle(RetryPass round, ParkedOp op)
    {
        if (op.LetterId is { } letterId)
        {
            round.SettledLetters.Add(letterId);
        }
        else
        {
            round.SettledParked.Add(op.Entry.OpId);
        }

        return null;
    }

    private async ValueTask<StorageFailure?> RescheduleAsync(SqliteConnection conn, RetryPass round, ParkedOp op, string reason, CancellationToken cancellationToken)
    {
        var waitKey = await ResolveWaitKeyAsync(conn, op.Entry, cancellationToken).ConfigureAwait(false);
        if (waitKey is StorageFailure failure)
        {
            return failure;
        }

        var key = waitKey switch
        {
            string found => found,
            StorageFailure => string.Empty,
        };
        var now = timeProvider.GetUtcNow();
        var next = QueryCompiler.FormatTimestamp(now + ParkBackoff(now - QueryCompiler.ParseTimestamp(op.FirstDeferredAt)));
        round.Reschedules.Add(op.LetterId is { } letterId
            ? new Reschedule(letterId, ParkCapacityReason(reason), next, key, Letter: true)
            : new Reschedule(op.Entry.OpId, reason, next, key, Letter: false));
        return null;
    }

    private async ValueTask<StorageFailure?> CommitRetryPassAsync(SqliteConnection conn, RetryPass round, CancellationToken cancellationToken)
    {
        if (round.SettledParked.Count == 0 && round.SettledLetters.Count == 0 && round.Invalid.Count == 0 && round.Reschedules.Count == 0)
        {
            return null;
        }

        var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
        await using var tx = conn.BeginTransaction();
        var written = await DeleteByIdsAsync(conn, tx, "_ts_deferred_ops", "op_id", round.SettledParked, cancellationToken).ConfigureAwait(false)
            ?? await DeleteByIdsAsync(conn, tx, "_ts_deferred_ops", "op_id", round.InvalidParked, cancellationToken).ConfigureAwait(false)
            ?? await DeleteByIdsAsync(conn, tx, "_ts_dead_letters", "letter_id", round.SettledLetters, cancellationToken).ConfigureAwait(false)
            ?? await WriteDeadLettersAsync(conn, tx, round.Invalid, now, cancellationToken).ConfigureAwait(false);
        for (var i = 0; written is null && i < round.Reschedules.Count; i++)
        {
            var reschedule = round.Reschedules[i];
            written = MapReplicationWriteFailure(reschedule.Letter
                ? await SqliteAdapter.ExecuteAsync(
                    conn,
                    tx,
                    RescheduleLetterSql,
                    [("@opId", reschedule.Id), ("@reason", reschedule.Reason), ("@now", now), ("@waitKey", reschedule.WaitKey)],
                    cancellationToken).ConfigureAwait(false)
                : await SqliteAdapter.ExecuteAsync(
                    conn,
                    tx,
                    RescheduleParkedSql,
                    [("@opId", reschedule.Id), ("@reason", reschedule.Reason), ("@now", now), ("@next", reschedule.Next), ("@waitKey", reschedule.WaitKey)],
                    cancellationToken).ConfigureAwait(false));
        }

        if (written is { } failure)
        {
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return failure;
        }

        return MapReplicationWriteFailure(await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false));
    }

    private static async ValueTask<StorageFailure?> DeleteByIdsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string table,
        string column,
        List<string> ids,
        CancellationToken cancellationToken)
    {
        for (var start = 0; start < ids.Count; start += WaitKeyLookupChunk)
        {
            var (names, parameters) = InList(ids, start, "@id");
            var deleted = await SqliteAdapter.ExecuteAsync(conn, tx, $"DELETE FROM {table} WHERE {column} IN ({names});", parameters, cancellationToken).ConfigureAwait(false);
            if (MapReplicationWriteFailure(deleted) is { } failure)
            {
                return failure;
            }
        }

        return null;
    }

    private static (string Names, List<(string Name, object? Value)> Parameters) InList(List<string> values, int start, string prefix)
    {
        var count = Math.Min(WaitKeyLookupChunk, values.Count - start);
        var parameters = new List<(string Name, object? Value)>(count + 2);
        var names = new string[count];
        for (var i = 0; i < count; i++)
        {
            names[i] = $"{prefix}{i}";
            parameters.Add((names[i], values[start + i]));
        }

        return (string.Join(", ", names), parameters);
    }

    private sealed record RetryCandidates(List<ParkedOp> Ops, bool Saturated);

    private readonly union RetryCandidatesOutcome(RetryCandidates, StorageFailure);

    private async ValueTask<RetryCandidatesOutcome> LoadRetryCandidatesAsync(SqliteConnection conn, List<string> wake, bool includeDue, CancellationToken cancellationToken)
    {
        var candidates = new List<ParkedOp>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var start = 0; start < wake.Count && candidates.Count < WokenRetryBatch; start += WaitKeyLookupChunk)
        {
            var (names, keys) = InList(wake, start, "@k");
            var parked = await SqliteAdapter.QueryAsync(
                conn,
                null,
                $"SELECT {ParkedColumns} FROM _ts_deferred_ops WHERE wait_key IN ({names}) LIMIT @limit;",
                [.. keys, ("@limit", WokenRetryBatch - candidates.Count)],
                ReadParkedOp,
                cancellationToken).ConfigureAwait(false);
            if (Collect(candidates, seen, parked) is { } parkedFailure)
            {
                return parkedFailure;
            }

            var letters = await SqliteAdapter.QueryAsync(
                conn,
                null,
                $"SELECT {LetterAsParkedColumns} FROM _ts_dead_letters WHERE wait_key IN ({names}) AND reason_code = @code LIMIT @limit;",
                [.. keys, ("@code", DeadLetterReasons.ParkCapacity), ("@limit", Math.Max(0, WokenRetryBatch - candidates.Count))],
                ReadLetterAsParkedOp,
                cancellationToken).ConfigureAwait(false);
            if (Collect(candidates, seen, letters) is { } lettersFailure)
            {
                return lettersFailure;
            }
        }

        var saturated = candidates.Count >= WokenRetryBatch;
        if (includeDue)
        {
            var due = await SqliteAdapter.QueryAsync(
                conn,
                null,
                $"SELECT {ParkedColumns} FROM _ts_deferred_ops WHERE next_attempt_at <= @now ORDER BY next_attempt_at ASC LIMIT @limit;",
                [("@now", QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow())), ("@limit", DueRetryBatch)],
                ReadParkedOp,
                cancellationToken).ConfigureAwait(false);
            if (Collect(candidates, seen, due) is { } dueFailure)
            {
                return dueFailure;
            }
        }

        candidates.Sort(static (a, b) => a.Entry.Hlc != b.Entry.Hlc ? a.Entry.Hlc.CompareTo(b.Entry.Hlc) : string.CompareOrdinal(a.Entry.OriginNode, b.Entry.OriginNode));
        return new RetryCandidates(candidates, saturated);
    }

    private static StorageFailure? Collect(List<ParkedOp> candidates, HashSet<string> seen, SqliteQueryOutcome<ParkedOp> loaded) => loaded switch
    {
        IReadOnlyList<ParkedOp> rows => AddUnseen(candidates, seen, rows),
        SqliteBusy b => new StorageFailure(b.Detail),
        SqliteStorageFailure f => new StorageFailure(f.Detail),
    };

    private static StorageFailure? AddUnseen(List<ParkedOp> candidates, HashSet<string> seen, IReadOnlyList<ParkedOp> rows)
    {
        for (var i = 0; i < rows.Count; i++)
        {
            if (seen.Add(rows[i].LetterId ?? rows[i].Entry.OpId))
            {
                candidates.Add(rows[i]);
            }
        }

        return null;
    }

    private async ValueTask<StorageFailure?> RefillFromCapacityLettersAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        var count = await SqliteAdapter.ScalarAsync(conn, null, "SELECT COUNT(*) FROM _ts_deferred_ops;", [], cancellationToken).ConfigureAwait(false);
        if (MapScalarFailure(count) is { } countFailure)
        {
            return countFailure;
        }

        var room = count switch
        {
            SqliteScalarValue { Value: long parked } => (int)Math.Min(CapacityRefillBatch, MaxParkedOps - parked),
            SqliteScalarValue => 0,
            SqliteUniqueViolation => 0,
            SqliteForeignKeyViolation => 0,
            SqliteConstraintViolation => 0,
            SqliteBusy => 0,
            SqliteStorageFailure => 0,
        };
        if (room <= 0)
        {
            return null;
        }

        var loaded = await SqliteAdapter.QueryAsync(
            conn,
            null,
            $"SELECT {LetterAsParkedColumns} FROM _ts_dead_letters WHERE reason_code = @code ORDER BY reason_code, first_attempt_at LIMIT @limit;",
            [("@code", DeadLetterReasons.ParkCapacity), ("@limit", room)],
            ReadLetterAsParkedOp,
            cancellationToken).ConfigureAwait(false);
        var letters = new List<ParkedOp>();
        if (Collect(letters, new HashSet<string>(StringComparer.Ordinal), loaded) is { } loadFailure)
        {
            return loadFailure;
        }

        return letters.Count == 0 ? null : await MoveLettersToParkedAsync(conn, letters, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<StorageFailure?> MoveLettersToParkedAsync(SqliteConnection conn, List<ParkedOp> letters, CancellationToken cancellationToken)
    {
        await using var tx = conn.BeginTransaction();
        for (var i = 0; i < letters.Count; i++)
        {
            var letter = letters[i];
            var key = await ResolveWaitKeyAsync(conn, letter.Entry, cancellationToken).ConfigureAwait(false);
            var waitKey = key switch
            {
                string found => found,
                StorageFailure => string.Empty,
            };
            var parked = key is StorageFailure keyFailure
                ? keyFailure
                : await ParkDeferredAsync(conn, tx, letter.Entry, letter.SourcePeer, letter.Reason, waitKey, cancellationToken).ConfigureAwait(false) switch
                {
                    int rows when rows > 0 => MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(conn, tx, "DELETE FROM _ts_dead_letters WHERE letter_id = @id;", [("@id", letter.LetterId)], cancellationToken).ConfigureAwait(false)),
                    int => null,
                    SqliteUniqueViolation u => new StorageFailure(u.Detail),
                    SqliteForeignKeyViolation fk => new StorageFailure(fk.Detail),
                    SqliteConstraintViolation c => new StorageFailure(c.Detail),
                    SqliteBusy b => new StorageFailure(b.Detail),
                    SqliteStorageFailure f => (StorageFailure?)new StorageFailure(f.Detail),
                };
            if (parked is { } failure)
            {
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                return failure;
            }
        }

        return MapReplicationWriteFailure(await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false));
    }

    private static bool IsDocumentKind(string? kind) =>
        kind is OpLogKinds.DocumentInsert or OpLogKinds.DocumentUpdate or OpLogKinds.DocumentUpsert or OpLogKinds.DocumentDelete;

    private static List<string> WakeKeys(IReadOnlyList<OpLogEntry> applied)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < applied.Count; i++)
        {
            var entry = applied[i];
            if (IsDocumentKind(entry.Kind))
            {
                if (entry.DocId is { Length: > 0 } docId)
                {
                    keys.Add(DocumentWaitKey(entry.Collection, docId));
                }
            }
            else if (!string.Equals(entry.Kind, OpLogKinds.DatabaseDelete, StringComparison.Ordinal))
            {
                keys.Add(WaitKeyDdl);
                keys.Add(CollectionWaitKey(entry.Collection));
            }
        }

        return [.. keys];
    }

    private static string DocumentWaitKey(string collection, string docId) => $"doc:{collection}/{docId}";

    private static string CollectionWaitKey(string collection) => $"col:{collection}";

    private static async ValueTask<WaitKeyOutcome> ResolveWaitKeyAsync(SqliteConnection conn, OpLogEntry entry, CancellationToken cancellationToken)
    {
        if (!IsDocumentKind(entry.Kind))
        {
            return WaitKeyDdl;
        }

        var loaded = await LoadSchemasAsync(conn, null, cancellationToken).ConfigureAwait(false);
        if (loaded is StorageFailure schemaFailure)
        {
            return schemaFailure;
        }

        var schemas = loaded switch
        {
            Dictionary<string, CollectionDefinition> found => found,
            StorageFailure => [],
        };
        if (!schemas.TryGetValue(entry.Collection, out var schema))
        {
            return CollectionWaitKey(entry.Collection);
        }

        if (string.Equals(entry.Kind, OpLogKinds.DocumentDelete, StringComparison.Ordinal)
            || EngineJson.ParseDocumentSnapshot(entry.Payload ?? string.Empty) is not DocumentSnapshotPayload snapshot)
        {
            return string.Empty;
        }

        return await MissingParentKeyAsync(conn, schema, snapshot, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask<WaitKeyOutcome> MissingParentKeyAsync(
        SqliteConnection conn,
        CollectionDefinition schema,
        DocumentSnapshotPayload snapshot,
        CancellationToken cancellationToken)
    {
        for (var i = 0; i < schema.Fields.Count; i++)
        {
            var field = schema.Fields[i];
            if (field is not { Type: FieldType.Ref, RefCollection: { } target }
                || !snapshot.Data.TryGetValue(field.Name, out var value)
                || value.ValueKind != System.Text.Json.JsonValueKind.String
                || value.GetString() is not { Length: > 0 } parentId)
            {
                continue;
            }

            var live = await SqliteAdapter.ScalarAsync(
                conn,
                null,
                "SELECT EXISTS (SELECT 1 FROM _ts_doc_versions WHERE collection = @collection AND doc_id = @id AND deleted = 0);",
                [("@collection", target), ("@id", parentId)],
                cancellationToken).ConfigureAwait(false);
            if (MapScalarFailure(live) is { } failure)
            {
                return failure;
            }

            if (live is SqliteScalarValue { Value: long flag } && flag == 0)
            {
                return DocumentWaitKey(target, parentId);
            }
        }

        return string.Empty;
    }

    private static TimeSpan ParkBackoff(TimeSpan age)
    {
        var cap = age >= LongParkAge ? LongParkMaxBackoff : ParkMaxBackoff;
        return age < ParkBaseBackoff ? ParkBaseBackoff : age > cap ? cap : age;
    }

    private static TimeSpan RetryBackoff(int attempts)
    {
        var exponent = Math.Clamp(attempts - 1, 0, 20);
        var delay = ParkBaseBackoff * (1L << exponent);
        return delay < ParkMaxBackoff ? delay : ParkMaxBackoff;
    }

    private static ParkedOp ReadParkedOp(SqliteDataReader reader) =>
        new(ReadEntry(reader), reader.GetString(10), reader.GetInt32(9), reader.GetString(11));

    private static ParkedOp ReadLetterAsParkedOp(SqliteDataReader reader) =>
        new(ReadEntry(reader), reader.GetString(10), reader.GetInt32(9), reader.GetString(11))
        {
            LetterId = reader.GetString(12),
            Reason = reader.GetString(13),
        };

    private static OpLogEntry ReadEntry(SqliteDataReader reader) =>
        new(
            reader.GetInt64(0),
            reader.GetString(1),
            NullableString(reader, 2)!,
            reader.GetInt64(3),
            NullableString(reader, 4)!,
            NullableString(reader, 5)!,
            NullableString(reader, 6),
            NullableString(reader, 7)!,
            NullableString(reader, 8)!);
}
