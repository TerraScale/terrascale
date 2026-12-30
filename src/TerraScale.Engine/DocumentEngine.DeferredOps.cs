using Microsoft.Data.Sqlite;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private const int MaxParkedOps = 10_000;

    private const int RetryChunk = 64;

    private const int BatchStartRetryOps = 64;

    private const int HoldRetryOps = 512;

    private static readonly TimeSpan HoldRetryBudget = TimeSpan.FromMilliseconds(200);

    private const int WaitKeyLookupChunk = 400;

    private const int MaxListedDeferredOps = 1000;

    private static readonly TimeSpan ParkBaseBackoff = TimeSpan.FromSeconds(1);

    private static readonly TimeSpan ParkMaxBackoff = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan LongParkMaxBackoff = TimeSpan.FromHours(1);

    private static readonly TimeSpan LongParkAge = TimeSpan.FromHours(24);

    private const int RollbackSafeParkAttempts = -1_000_000_000;

    private const string ParkDeferredSql = """
        INSERT INTO _ts_deferred_ops (op_id, source_peer, source_seq, origin_node, hlc, kind, collection, doc_id, payload, created_at, attempts, reason, first_deferred_at, last_attempt_at, next_attempt_at, wait_key, retries, epoch_hlc, epoch_origin)
        SELECT @opId, @sourcePeer, @sourceSeq, @origin, @hlc, @kind, @collection, @docId, @payload, @createdAt, @attempts, @reason, @now, @now, @next, @waitKey, 0, @epochHlc, @epochOrigin
        WHERE (SELECT COUNT(*) FROM _ts_deferred_ops) < @max OR EXISTS (SELECT 1 FROM _ts_deferred_ops WHERE op_id = @opId)
        ON CONFLICT(op_id) DO UPDATE SET retries = retries + 1, reason = excluded.reason, last_attempt_at = excluded.last_attempt_at,
            next_attempt_at = excluded.next_attempt_at, wait_key = excluded.wait_key,
            epoch_origin = CASE WHEN epoch_hlc IS NULL THEN excluded.epoch_origin ELSE epoch_origin END,
            epoch_hlc = COALESCE(epoch_hlc, excluded.epoch_hlc);
        """;

    private const string RescheduleParkedSql = """
        UPDATE _ts_deferred_ops SET retries = retries + 1, reason = @reason, last_attempt_at = @now, next_attempt_at = @next, wait_key = @waitKey
        WHERE op_id = @opId;
        """;

    private const string ParkedColumns = "source_seq, op_id, origin_node, hlc, kind, collection, doc_id, payload, created_at, retries, source_peer, first_deferred_at, epoch_hlc, epoch_origin";

    private const string WaitKeyDdl = "ddl";

    private const string RetryBacklogSql = """
        SELECT EXISTS (SELECT 1 FROM _ts_deferred_ops),
               EXISTS (SELECT 1 FROM _ts_deferred_ops WHERE wait_key > ''),
               EXISTS (SELECT 1 FROM _ts_dead_letters WHERE reason_code = @invalid);
        """;

    private readonly record struct ParkedOp(OpLogEntry Entry, string SourcePeer, int Retries, string FirstDeferredAt);

    private readonly record struct Reschedule(string OpId, string Reason, string Next, string WaitKey);

    private readonly record struct RetryBacklog(bool Parked, bool Waiting, bool InvalidLetters);

    private readonly union RetryBacklogOutcome(RetryBacklog, StorageFailure);

    private sealed class RetryPass
    {
        public List<string> Settled { get; } = [];

        public List<PendingDeadLetter> Invalid { get; } = [];

        public List<Reschedule> Reschedules { get; } = [];

        public List<OpLogEntry> Applied { get; } = [];

        public SchemaCache Schemas { get; } = new();

        public StorageFailure? Failure { get; set; }
    }

    private readonly union WaitKeyOutcome(string, StorageFailure);

    public async ValueTask<ListDeferredOpsOutcome> ListDeferredOpsAsync(string databaseKey, int limit, CancellationToken cancellationToken = default)
    {
        if (!Identifiers.IsValidDatabaseKey(databaseKey))
        {
            return Array.Empty<DeferredOpInfo>();
        }

        var opened = await OpenLocalAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            DatabaseNotLocal => Array.Empty<DeferredOpInfo>(),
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
                SELECT op_id, origin_node, hlc, kind, collection, doc_id, retries, reason, first_deferred_at, last_attempt_at, next_attempt_at, wait_key, payload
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
                    reader.GetString(11),
                    reader.GetString(12)),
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
                ("@attempts", RollbackSafeParkAttempts),
                ("@reason", reason),
                ("@now", QueryCompiler.FormatTimestamp(now)),
                ("@next", QueryCompiler.FormatTimestamp(now + ParkBaseBackoff)),
                ("@waitKey", waitKey),
                ("@max", MaxParkedOps),
                ("@epochHlc", entry.Epoch?.Hlc),
                ("@epochOrigin", entry.Epoch?.OriginNode),
            ],
            cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<StorageFailure?> RaiseEpochFloorAsync(SqliteConnection conn, long tombstoneHlc, CancellationToken cancellationToken)
    {
        var raised = await SqliteAdapter.ExecuteAsync(
            conn,
            null,
            OpLogApplier.RaiseEpochFloorSql,
            [("@floor", tombstoneHlc), ("@now", QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow()))],
            cancellationToken).ConfigureAwait(false);
        return MapReplicationWriteFailure(raised);
    }

    private async ValueTask<PeerCursorOutcome> RecordForgottenDeleteAsync(SqliteConnection conn, string databaseKey, long tombstoneHlc, CancellationToken cancellationToken)
    {
        if (IsPlatformDatabaseKey(databaseKey))
        {
            return tombstoneHlc;
        }

        var read = await SqliteAdapter.QueryAsync(
            conn,
            null,
            OpLogApplier.ForgottenDeleteSql,
            [],
            static reader => new CollectionEpoch(reader.GetInt64(0), reader.GetString(1)),
            cancellationToken).ConfigureAwait(false);
        if (read is not IReadOnlyList<CollectionEpoch> found)
        {
            return read switch
            {
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
                IReadOnlyList<CollectionEpoch> => tombstoneHlc,
            };
        }

        if (found.Count == 0 || found[0].Hlc <= tombstoneHlc)
        {
            return tombstoneHlc;
        }

        var forgotten = found[0];
        var recorded = await WithSystemConnectionAsync(
            async system => MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(
                system,
                transaction: null,
                ReplicationSchema.UpsertTombstoneSql,
                [("@key", databaseKey), ("@hlc", forgotten.Hlc), ("@origin", forgotten.OriginNode), ("@at", QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow()))],
                cancellationToken).ConfigureAwait(false)),
            cancellationToken).ConfigureAwait(false);
        if (recorded is { } failure)
        {
            return failure;
        }

        _hot.Peek(SystemDatabaseKey)?.UpsertTombstone(databaseKey, forgotten.Hlc, forgotten.OriginNode);
        BumpTombstoneEpoch(databaseKey);
        return forgotten.Hlc;
    }

    private async ValueTask<RetryBacklog> DrainRetryBacklogAsync(
        SqliteConnection conn,
        string databaseKey,
        RemoteBatchTally tally,
        long tombstoneHlc,
        int maxOps,
        CancellationToken cancellationToken)
    {
        if (tombstoneHlc > 0 && await RaiseEpochFloorAsync(conn, tombstoneHlc, cancellationToken).ConfigureAwait(false) is { } floorFailure)
        {
            tally.NoteRetryFailure(floorFailure);
        }

        var read = await SqliteAdapter.QueryAsync(
            conn,
            null,
            RetryBacklogSql,
            [("@invalid", DeadLetterReasons.Invalid)],
            static reader => new RetryBacklog(reader.GetInt64(0) != 0, reader.GetInt64(1) != 0, reader.GetInt64(2) != 0),
            cancellationToken).ConfigureAwait(false);
        RetryBacklogOutcome outcome = read switch
        {
            IReadOnlyList<RetryBacklog> rows when rows.Count > 0 => rows[0],
            IReadOnlyList<RetryBacklog> => new RetryBacklog(false, false, false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
        if (outcome is StorageFailure readFailure)
        {
            tally.NoteRetryFailure(readFailure);
        }

        var backlog = outcome switch
        {
            RetryBacklog found => found,
            StorageFailure => new RetryBacklog(false, false, false),
        };
        tally.Waiters = backlog.Waiting;
        var redriven = backlog.InvalidLetters
            ? await RedriveInvalidLettersAsync(conn, databaseKey, tally, tombstoneHlc, cancellationToken).ConfigureAwait(false)
            : [];
        if (redriven.Count > 0)
        {
            RefreshHotSlotForRemoteOps(databaseKey, redriven);
        }

        var wake = WakeKeys(redriven);
        if (backlog.Parked || wake.Count > 0)
        {
            tally.MoreDue |= await RetryParkedOpsAsync(conn, databaseKey, tally, wake, maxOps, tombstoneHlc, cancellationToken).ConfigureAwait(false);
        }

        return backlog;
    }

    private async ValueTask<bool> RetryParkedOpsAsync(
        SqliteConnection conn,
        string databaseKey,
        RemoteBatchTally tally,
        List<string> wake,
        int maxOps,
        long tombstoneHlc,
        CancellationToken cancellationToken)
    {
        var started = timeProvider.GetTimestamp();
        var done = 0;
        while (true)
        {
            if (wake.Count > 0 && tally.Waiters && await WakeWaitersAsync(conn, wake, cancellationToken).ConfigureAwait(false) is { } wakeFailure)
            {
                tally.NoteRetryFailure(wakeFailure);
                return false;
            }

            if (done >= maxOps || timeProvider.GetElapsedTime(started) >= HoldRetryBudget)
            {
                return true;
            }

            var loaded = await SqliteAdapter.QueryAsync(
                conn,
                null,
                $"SELECT {ParkedColumns} FROM _ts_deferred_ops WHERE next_attempt_at <= @now ORDER BY hlc ASC, origin_node ASC LIMIT @limit;",
                [("@now", QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow())), ("@limit", Math.Min(RetryChunk, maxOps - done))],
                ReadParkedOp,
                cancellationToken).ConfigureAwait(false);
            if (loaded is not IReadOnlyList<ParkedOp> candidates)
            {
                tally.NoteRetryFailure(loaded switch
                {
                    SqliteBusy b => new StorageFailure(b.Detail),
                    SqliteStorageFailure f => new StorageFailure(f.Detail),
                    IReadOnlyList<ParkedOp> => new StorageFailure("Parked ops could not be read."),
                });
                return false;
            }

            if (candidates.Count == 0)
            {
                return false;
            }

            var round = new RetryPass();
            var tried = 0;
            while (tried < candidates.Count && (tried == 0 || timeProvider.GetElapsedTime(started) < HoldRetryBudget))
            {
                tally.AnnounceIfDue();
                await RetryCandidateAsync(conn, databaseKey, tally, round, candidates[tried], tombstoneHlc, cancellationToken).ConfigureAwait(false);
                tried++;
            }

            await CommitRetryPassAsync(conn, tally, round, cancellationToken).ConfigureAwait(false);
            if (round.Failure is { } failure)
            {
                tally.NoteRetryFailure(failure);
                return false;
            }

            done += tried < candidates.Count ? maxOps : tried;
            wake = WakeKeys(round.Applied);
        }
    }

    private async ValueTask<StorageFailure?> WakeWaitersAsync(SqliteConnection conn, List<string> wake, CancellationToken cancellationToken)
    {
        var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
        for (var start = 0; start < wake.Count; start += WaitKeyLookupChunk)
        {
            var (names, parameters) = InList(wake, start, "@k");
            parameters.Add(("@now", now));
            var woken = await SqliteAdapter.ExecuteAsync(
                conn,
                null,
                $"UPDATE _ts_deferred_ops SET wait_key = '', next_attempt_at = @now WHERE wait_key IN ({names});",
                parameters,
                cancellationToken).ConfigureAwait(false);
            if (MapReplicationWriteFailure(woken) is { } failure)
            {
                return failure;
            }
        }

        return null;
    }

    private async ValueTask RetryCandidateAsync(
        SqliteConnection conn,
        string databaseKey,
        RemoteBatchTally tally,
        RetryPass round,
        ParkedOp op,
        long tombstoneHlc,
        CancellationToken cancellationToken)
    {
        var outcome = tombstoneHlc > 0 && op.Entry.Hlc <= tombstoneHlc
            ? new RemoteOpSuperseded(op.Entry.OpId, 0, tombstoneHlc, OpLogKinds.DatabaseDelete)
            : await ApplyRemoteEntryAsync(conn, tally.DatabaseKey, op.Entry, cancellationToken).ConfigureAwait(false);
        switch (outcome)
        {
            case RemoteOpApplied applied:
                tally.RecordRetried(op.Entry, applied);
                round.Applied.Add(op.Entry);
                round.Settled.Add(op.Entry.OpId);
                if (!IsDocumentKind(op.Entry.Kind))
                {
                    round.Schemas.Loaded = null;
                }

                break;
            case RemoteOpDuplicate:
                round.Settled.Add(op.Entry.OpId);
                break;
            case RemoteOpSuperseded superseded:
                tally.NoteSuperseded(op.Entry, superseded);
                round.Settled.Add(op.Entry.OpId);
                break;
            case RemoteOpInvalid invalid:
                round.Invalid.Add(new PendingDeadLetter(op.Entry, op.SourcePeer, DeadLetterReasons.Invalid, invalid.Reason, 1, op.FirstDeferredAt));
                break;
            case RemoteOpDeferred deferred:
                await RescheduleAsync(conn, round, op, deferred, cancellationToken).ConfigureAwait(false);
                break;
            case StorageFailure failure:
                round.Failure ??= failure;
                round.Reschedules.Add(new Reschedule(op.Entry.OpId, failure.Detail, NextParkAttempt(op), string.Empty));
                break;
        }
    }

    private async ValueTask RescheduleAsync(SqliteConnection conn, RetryPass round, ParkedOp op, RemoteOpDeferred deferred, CancellationToken cancellationToken)
    {
        var waitKey = await ResolveWaitKeyAsync(conn, round.Schemas, op.Entry, deferred, cancellationToken).ConfigureAwait(false);
        if (waitKey is StorageFailure failure)
        {
            round.Failure ??= failure;
        }

        var key = waitKey switch
        {
            string found => found,
            StorageFailure => string.Empty,
        };
        round.Reschedules.Add(new Reschedule(op.Entry.OpId, deferred.Reason, NextParkAttempt(op), key));
    }

    private string NextParkAttempt(ParkedOp op)
    {
        var now = timeProvider.GetUtcNow();
        return QueryCompiler.FormatTimestamp(now + ParkBackoff(now - QueryCompiler.ParseTimestamp(op.FirstDeferredAt)));
    }

    private async ValueTask CommitRetryPassAsync(SqliteConnection conn, RemoteBatchTally tally, RetryPass round, CancellationToken cancellationToken)
    {
        if (round.Settled.Count == 0 && round.Invalid.Count == 0 && round.Reschedules.Count == 0)
        {
            return;
        }

        if (round.Invalid.Count > 0)
        {
            await KeepOverflowParkedAsync(conn, tally, round, cancellationToken).ConfigureAwait(false);
        }

        var invalidIds = new List<string>(round.Invalid.Count);
        for (var i = 0; i < round.Invalid.Count; i++)
        {
            invalidIds.Add(round.Invalid[i].Entry.OpId);
        }

        var now = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow());
        await using var tx = conn.BeginTransaction();
        var written = await DeleteByIdsAsync(conn, tx, "_ts_deferred_ops", "op_id", round.Settled, cancellationToken).ConfigureAwait(false)
            ?? await DeleteByIdsAsync(conn, tx, "_ts_deferred_ops", "op_id", invalidIds, cancellationToken).ConfigureAwait(false)
            ?? await WriteDeadLettersAsync(conn, tx, round.Invalid, now, cancellationToken).ConfigureAwait(false);
        for (var i = 0; written is null && i < round.Reschedules.Count; i++)
        {
            var reschedule = round.Reschedules[i];
            written = MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(
                conn,
                tx,
                RescheduleParkedSql,
                [("@opId", reschedule.OpId), ("@reason", reschedule.Reason), ("@now", now), ("@next", reschedule.Next), ("@waitKey", reschedule.WaitKey)],
                cancellationToken).ConfigureAwait(false));
            tally.Waiters |= reschedule.WaitKey.Length > 0;
        }

        if (written is { } failure)
        {
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            round.Failure ??= failure;
            return;
        }

        if (MapReplicationWriteFailure(await SqliteAdapter.CommitAsync(tx, cancellationToken).ConfigureAwait(false)) is { } commitFailure)
        {
            round.Failure ??= commitFailure;
        }
    }

    private async ValueTask KeepOverflowParkedAsync(SqliteConnection conn, RemoteBatchTally tally, RetryPass round, CancellationToken cancellationToken)
    {
        var room = await DeadLetterRoomAsync(conn, tally.DeadLetters.Count, cancellationToken).ConfigureAwait(false);
        if (room is StorageFailure failure)
        {
            round.Failure ??= failure;
        }

        var keep = room switch
        {
            int free => Math.Max(0, free),
            StorageFailure => 0,
        };
        if (keep >= round.Invalid.Count)
        {
            return;
        }

        var next = QueryCompiler.FormatTimestamp(timeProvider.GetUtcNow() + ParkMaxBackoff);
        for (var i = keep; i < round.Invalid.Count; i++)
        {
            var letter = round.Invalid[i];
            round.Reschedules.Add(new Reschedule(
                letter.Entry.OpId,
                $"Invalid ({letter.Reason}), and the dead-letter table is full ({MaxDeadLetters} letters), so the op stays parked.",
                next,
                string.Empty));
        }

        round.Invalid.RemoveRange(keep, round.Invalid.Count - keep);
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

    private static bool IsDocumentKind(string? kind) =>
        kind is OpLogKinds.DocumentInsert or OpLogKinds.DocumentUpdate or OpLogKinds.DocumentUpsert or OpLogKinds.DocumentDelete;

    private static List<string> WakeKeys(IReadOnlyList<OpLogEntry> applied)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < applied.Count; i++)
        {
            var entry = applied[i];
            if (string.Equals(entry.Kind, OpLogKinds.Queue, StringComparison.Ordinal))
            {
                keys.Add(QueueWaitKey(entry.Payload));
            }
            else if (IsDocumentKind(entry.Kind))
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

    private static string QueueWaitKey(string? payload)
    {
        if (string.IsNullOrEmpty(payload)) { return "queue:ts_queues"; }
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(payload);
            if (doc.RootElement.TryGetProperty("settings", out var settings)
                && settings.TryGetProperty("name", out var nameEl)
                && nameEl.ValueKind == System.Text.Json.JsonValueKind.String
                && nameEl.GetString() is { Length: > 0 } name)
            {
                return $"queue:{name}";
            }
        }
        catch (System.Text.Json.JsonException)
        {
        }
        return "queue:ts_queues";
    }

    private static async ValueTask<WaitKeyOutcome> ResolveWaitKeyAsync(SqliteConnection conn, SchemaCache cache, OpLogEntry entry, RemoteOpDeferred deferred, CancellationToken cancellationToken)
    {
        if (deferred.WaitsOnDrop)
        {
            return OpLogWriter.DropWaitKey(entry.Collection);
        }

        if (string.Equals(entry.Kind, OpLogKinds.Queue, StringComparison.Ordinal))
        {
            return QueueWaitKey(entry.Payload);
        }

        if (!IsDocumentKind(entry.Kind))
        {
            return WaitKeyDdl;
        }

        if (cache.Loaded is null)
        {
            var loaded = await LoadSchemasAsync(conn, null, cancellationToken).ConfigureAwait(false);
            if (loaded is StorageFailure schemaFailure)
            {
                return schemaFailure;
            }

            cache.Loaded = loaded switch
            {
                Dictionary<string, CollectionDefinition> found => found,
                StorageFailure => [],
            };
        }

        if (!cache.Loaded.TryGetValue(entry.Collection, out var schema))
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
        new(ReadEntry(reader, 0, 12), reader.GetString(10), reader.GetInt32(9), reader.GetString(11));

    private static OpLogEntry ReadEntry(SqliteDataReader reader, int offset, int epochOffset) =>
        new(
            reader.GetInt64(offset),
            reader.GetString(offset + 1),
            NullableString(reader, offset + 2)!,
            reader.GetInt64(offset + 3),
            NullableString(reader, offset + 4)!,
            NullableString(reader, offset + 5)!,
            NullableString(reader, offset + 6),
            NullableString(reader, offset + 7)!,
            NullableString(reader, offset + 8)!)
        {
            Epoch = OpLogApplier.ReadEpochColumns(reader, epochOffset),
        };
}
