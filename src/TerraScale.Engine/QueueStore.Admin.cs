using System.Buffers.Text;
using System.Text;
using SQLitePCL;
using TerraScale.Engine.Replication;

namespace TerraScale.Engine;

internal readonly partial struct QueueStore
{
    private const string HasAnyJobSql = "SELECT 1 FROM _ts_jobs WHERE queue=?1 LIMIT 1";
    private const string MaxJobSeqSql = "SELECT COALESCE((SELECT seq FROM sqlite_sequence WHERE name='_ts_jobs'), (SELECT MAX(seq) FROM _ts_jobs), 0)";
    private const string DeleteJobChunkSql = "SELECT id,dead,lease IS NOT NULL FROM _ts_jobs WHERE queue=?1 LIMIT ?2";

    private const string BrowseReadySql = """
        SELECT seq,id,body,lane,attempt,created,due,lease,dead,last_error,dead_reason,attempt_limit,tenant FROM _ts_jobs
        WHERE queue=?1 AND dead=0 AND due<=?2 AND (lease IS NULL OR attempt<COALESCE(attempt_limit,?3))
        ORDER BY due,seq LIMIT ?4
        """;

    private const string BrowseReadyPagedSql = """
        SELECT seq,id,body,lane,attempt,created,due,lease,dead,last_error,dead_reason,attempt_limit,tenant FROM _ts_jobs
        WHERE queue=?1 AND dead=0 AND due<=?2 AND (lease IS NULL OR attempt<COALESCE(attempt_limit,?3)) AND (due>?5 OR (due=?5 AND seq>?6))
        ORDER BY due,seq LIMIT ?4
        """;

    private const string BrowseDelayedSql = """
        SELECT seq,id,body,lane,attempt,created,due,lease,dead,last_error,dead_reason,attempt_limit,tenant FROM _ts_jobs
        WHERE queue=?1 AND dead=0 AND due>?2 AND lease IS NULL
        ORDER BY due,seq LIMIT ?4
        """;

    private const string BrowseDelayedPagedSql = """
        SELECT seq,id,body,lane,attempt,created,due,lease,dead,last_error,dead_reason,attempt_limit,tenant FROM _ts_jobs
        WHERE queue=?1 AND dead=0 AND due>?2 AND lease IS NULL AND (due>?5 OR (due=?5 AND seq>?6))
        ORDER BY due,seq LIMIT ?4
        """;

    private const string BrowseInFlightSql = """
        SELECT seq,id,body,lane,attempt,created,due,lease,dead,last_error,dead_reason,attempt_limit,tenant FROM _ts_jobs
        WHERE queue=?1 AND dead=0 AND due>?2 AND lease IS NOT NULL
        ORDER BY due,seq LIMIT ?4
        """;

    private const string BrowseInFlightPagedSql = """
        SELECT seq,id,body,lane,attempt,created,due,lease,dead,last_error,dead_reason,attempt_limit,tenant FROM _ts_jobs
        WHERE queue=?1 AND dead=0 AND due>?2 AND lease IS NOT NULL AND (due>?5 OR (due=?5 AND seq>?6))
        ORDER BY due,seq LIMIT ?4
        """;

    private const string ExplicitDeadRows = """
        SELECT seq,id,body,lane,attempt,created,due,lease,dead,last_error,dead_reason,attempt_limit,tenant FROM _ts_jobs
        WHERE queue=?1 AND dead=1
        """;

    private const string ExpiredDeadRows = """
        SELECT seq,id,body,lane,attempt,created,due,lease,dead,last_error,dead_reason,attempt_limit,tenant FROM _ts_jobs
        WHERE queue=?1 AND dead=0 AND lease IS NOT NULL AND due<=?2 AND attempt>=COALESCE(attempt_limit,?3)
        """;

    private const string BrowseDeadSql = $"{ExplicitDeadRows} UNION ALL {ExpiredDeadRows} ORDER BY due,seq LIMIT ?4";

    private const string BrowseDeadPagedSql = $"""
        {ExplicitDeadRows} AND (due,seq)>(?5,?6)
        UNION ALL
        {ExpiredDeadRows} AND (due,seq)>(?5,?6)
        ORDER BY due,seq LIMIT ?4
        """;

    private const string GetMessageByIdSql = """
        SELECT seq,id,body,lane,attempt,created,due,lease,dead,last_error,dead_reason,attempt_limit,tenant FROM _ts_jobs
        WHERE queue=?1 AND id=?2
        """;

    private const string ReplayAllSelectSql = """
        SELECT seq,id FROM _ts_jobs
        WHERE queue=?1 AND seq<=?4 AND (dead=1 OR (lease IS NOT NULL AND due<=?2 AND attempt>=COALESCE(attempt_limit,?3)))
        ORDER BY due,seq LIMIT ?5
        """;

    private const string PurgeReadySelectSql = """
        SELECT seq,id FROM _ts_jobs
        WHERE queue=?1 AND seq<=?4 AND dead=0 AND due<=?2 AND (lease IS NULL OR attempt<COALESCE(attempt_limit,?3))
        ORDER BY due,seq LIMIT ?5
        """;

    private const string PurgeDelayedSelectSql = """
        SELECT seq,id FROM _ts_jobs
        WHERE queue=?1 AND seq<=?4 AND dead=0 AND due>?2 AND lease IS NULL
        ORDER BY seq LIMIT ?5
        """;

    private const string PurgeDeadSelectSql = """
        SELECT seq,id FROM _ts_jobs
        WHERE queue=?1 AND seq<=?4 AND (dead=1 OR (lease IS NOT NULL AND attempt>=COALESCE(attempt_limit,?3) AND due<=?2))
        ORDER BY seq LIMIT ?5
        """;

    private const string DeleteJobBySeqSql = "DELETE FROM _ts_jobs WHERE seq=?1";

    internal static bool IsValidMessageState(string? state) =>
        state is "ready" or "delayed" or "in_flight" or "dead";

    internal static bool IsValidPurgeState(string? state) =>
        state is "ready" or "delayed" or "dead";

    private static QueueFailure QueueNotFound(string name) =>
        new(404, "queue_not_found", $"Queue '{name}' was not found.");

    private static string? TruncateError(string? error)
    {
        if (string.IsNullOrEmpty(error)) { return null; }
        if (error.Length <= MaxErrorLength) { return error; }
        var cut = MaxErrorLength;
        if (char.IsHighSurrogate(error[cut - 1])) { cut--; }
        return error[..cut];
    }

    private static string ComputeMessageState(long due, bool hasLease, int attempt, bool dead, int maxAttempts, long now)
    {
        if (dead || (hasLease && attempt >= maxAttempts && due <= now)) { return "dead"; }
        if (due > now) { return hasLease ? "in_flight" : "delayed"; }
        return "ready";
    }

    private static string EncodeMessageCursor(string queue, string state, long due, long seq)
    {
        var rawBytes = Encoding.UTF8.GetBytes($"{queue}\n{state}\n{due}:{seq}");
        return Base64Url.EncodeToString(rawBytes);
    }

    private static bool TryDecodeMessageCursor(string cursor, string expectedQueue, string expectedState, out long due, out long seq)
    {
        due = 0;
        seq = 0;
        if (string.IsNullOrEmpty(cursor) || cursor.Length > 256) { return false; }
        byte[] decoded;
        try { decoded = Base64Url.DecodeFromChars(cursor); }
        catch (FormatException) { return false; }
        var text = Encoding.UTF8.GetString(decoded);
        var nl1 = text.IndexOf('\n');
        if (nl1 <= 0) { return false; }
        var nl2 = text.IndexOf('\n', nl1 + 1);
        if (nl2 <= nl1 + 1) { return false; }
        var queue = text[..nl1];
        var state = text[(nl1 + 1)..nl2];
        if (!string.Equals(queue, expectedQueue, StringComparison.Ordinal) || !string.Equals(state, expectedState, StringComparison.Ordinal))
        {
            return false;
        }
        var pair = text.AsSpan(nl2 + 1);
        var sep = pair.IndexOf(':');
        if (sep <= 0 || sep >= pair.Length - 1) { return false; }
        return long.TryParse(pair[..sep], System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out due)
            && long.TryParse(pair[(sep + 1)..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out seq)
            && seq >= 0;
    }

    private QueueOutcome ListQueuesPaged(ListQueues cmd)
    {
        if (cmd.Limit is < 1 or > 100) { return Invalid("limit must be an integer between 1 and 100."); }
        var hasCursor = !string.IsNullOrEmpty(cmd.Cursor);
        Borrow(ReadSql(hasCursor ? StatsPageSql : StatsAllSql), out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindInt64(stmt, pStmt, 1, _now);
            BindInt64(stmt, pStmt, 2, cmd.Limit + 1);
            if (hasCursor) { BindText(stmt, pStmt, 3, cmd.Cursor!); }
            List<QueueStats> list = [];
            while (true)
            {
                var rc = StepStmt(stmt, pStmt);
                if (rc == raw.SQLITE_DONE) { break; }
                if (rc != raw.SQLITE_ROW) { ThrowSqliteError(rc); }
                list.Add(ReadStatsRow(stmt, pStmt));
            }
            var resetRc = Reset(stmt, pStmt);
            if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
            healthy = wasReset = true;
            string? nextCursor = null;
            if (list.Count > cmd.Limit)
            {
                list.RemoveAt(list.Count - 1);
                nextCursor = list[^1].Name;
            }
            return new QueueList(list.ConvertAll(WithOptions), nextCursor);
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private QueueOutcome GetQueue(GetQueueCommand cmd)
    {
        var list = Stats(cmd.Queue);
        if (list.Queues.Count == 0) { return QueueNotFound(cmd.Queue); }
        var stats = WithOptions(list.Queues[0]);
        return cmd.DeadReasons ? stats with { DeadReasons = CountDeadReasons(cmd.Queue) } : stats;
    }

    private QueueOutcome BrowseMessages(BrowseQueueMessagesCommand cmd)
    {
        if (cmd.Limit is < 1 or > 100) { return Invalid("limit must be an integer between 1 and 100."); }
        if (!IsValidMessageState(cmd.State)) { return Invalid("state must be one of ready, delayed, in_flight or dead."); }
        long cursorDue = 0;
        long cursorSeq = 0;
        var hasCursor = !string.IsNullOrEmpty(cmd.Cursor);
        if (hasCursor && !TryDecodeMessageCursor(cmd.Cursor!, cmd.Queue, cmd.State, out cursorDue, out cursorSeq))
        {
            return Invalid("Invalid cursor.");
        }

        Span<byte> queueBuf = stackalloc byte[96];
        var queueUtf8 = EncodeAscii(cmd.Queue, queueBuf);
        var meta = LoadMeta(queueUtf8);
        if (meta.Version == 0 || meta.Deleted) { return QueueNotFound(cmd.Queue); }

        if (cmd.State is "ready" or "delayed")
        {
            var (ungroupedSql, groupedSql) = (cmd.State, hasCursor) switch
            {
                ("ready", false) => (BrowseReadyUngroupedSql, BrowseReadyGroupedSql),
                ("ready", true) => (BrowseReadyUngroupedPagedSql, BrowseReadyGroupedPagedSql),
                ("delayed", false) => (BrowseDelayedUngroupedSql, BrowseDelayedGroupedSql),
                _ => (BrowseDelayedUngroupedPagedSql, BrowseDelayedGroupedPagedSql),
            };
            return BrowseSplitByLane(cmd.Queue, cmd.State, queueUtf8, meta.Attempts, cmd.Limit, hasCursor, cursorDue, cursorSeq, ungroupedSql, groupedSql);
        }

        var sql = (cmd.State, hasCursor) switch
        {
            ("ready", false) => BrowseReadySql,
            ("ready", true) => BrowseReadyPagedSql,
            ("delayed", false) => BrowseDelayedSql,
            ("delayed", true) => BrowseDelayedPagedSql,
            ("in_flight", false) => BrowseInFlightSql,
            ("in_flight", true) => BrowseInFlightPagedSql,
            ("dead", false) => BrowseDeadSql,
            ("dead", true) => BrowseDeadPagedSql,
            _ => BrowseReadySql,
        };

        Borrow(ReadSql(sql), out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            BindInt64(stmt, pStmt, 2, _now);
            BindInt64(stmt, pStmt, 3, meta.Attempts);
            BindInt64(stmt, pStmt, 4, cmd.Limit + 1);
            if (hasCursor)
            {
                BindInt64(stmt, pStmt, 5, cursorDue);
                BindInt64(stmt, pStmt, 6, cursorSeq);
            }
            List<QueueMessageInfo> messages = [];
            long lastDue = 0;
            long lastSeq = 0;
            var hasMore = false;
            while (true)
            {
                var rc = StepStmt(stmt, pStmt);
                if (rc == raw.SQLITE_DONE) { break; }
                if (rc != raw.SQLITE_ROW) { ThrowSqliteError(rc); }
                if (messages.Count == cmd.Limit)
                {
                    hasMore = true;
                    break;
                }
                lastSeq = ColInt64(stmt, pStmt, 0);
                lastDue = ColInt64(stmt, pStmt, 6);
                messages.Add(ReadMessageInfo(stmt, pStmt, meta.Attempts));
            }
            var resetRc = Reset(stmt, pStmt);
            if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
            healthy = wasReset = true;
            var nextCursor = hasMore ? EncodeMessageCursor(cmd.Queue, cmd.State, lastDue, lastSeq) : null;
            return new QueueMessagesPage(messages, nextCursor);
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private QueueOutcome GetMessage(GetQueueMessageCommand cmd)
    {
        Span<byte> queueBuf = stackalloc byte[96];
        Span<byte> idBuf = stackalloc byte[64];
        var queueUtf8 = EncodeAscii(cmd.Queue, queueBuf);
        var meta = LoadMeta(queueUtf8);
        if (meta.Version == 0 || meta.Deleted) { return QueueNotFound(cmd.Queue); }

        Borrow(ReadSql(GetMessageByIdSql), out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            if (TryEncodeAscii(cmd.Id, idBuf, out var idUtf8)) { BindUtf8Static(stmt, pStmt, 2, idUtf8); }
            else { BindText(stmt, pStmt, 2, cmd.Id); }
            var rc = StepStmt(stmt, pStmt);
            if (rc == raw.SQLITE_DONE)
            {
                var doneReset = Reset(stmt, pStmt);
                if (doneReset != raw.SQLITE_OK) { ThrowSqliteError(doneReset); }
                healthy = wasReset = true;
                return new QueueFailure(404, "message_not_found", $"Message '{cmd.Id}' was not found.");
            }
            if (rc != raw.SQLITE_ROW) { ThrowSqliteError(rc); }
            var info = ReadMessageInfo(stmt, pStmt, meta.Attempts);
            var resetRc = Reset(stmt, pStmt);
            if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
            healthy = wasReset = true;
            return info;
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private QueueMessageInfo ReadMessageInfo(sqlite3_stmt stmt, nint pStmt, int maxAttempts)
    {
        var id = ColString(stmt, pStmt, 1);
        var body = ParseBody(ReadBodySpan(stmt, pStmt, 2));
        var group = ColType(stmt, pStmt, 3) == raw.SQLITE_NULL ? null : ColString(stmt, pStmt, 3);
        var attempt = (int)ColInt64(stmt, pStmt, 4);
        var created = ColInt64(stmt, pStmt, 5);
        var due = ColInt64(stmt, pStmt, 6);
        var hasLease = ColType(stmt, pStmt, 7) != raw.SQLITE_NULL;
        var dead = ColInt64(stmt, pStmt, 8) != 0;
        var lastError = ColType(stmt, pStmt, 9) == raw.SQLITE_NULL ? null : ColString(stmt, pStmt, 9);
        var deadReason = ColType(stmt, pStmt, 10) == raw.SQLITE_NULL ? null : ColString(stmt, pStmt, 10);
        var tenant = ColString(stmt, pStmt, 12);
        if (ColType(stmt, pStmt, 11) != raw.SQLITE_NULL) { maxAttempts = (int)ColInt64(stmt, pStmt, 11); }
        var state = ComputeMessageState(due, hasLease, attempt, dead, maxAttempts, _now);
        if (state == "dead" && deadReason is null) { deadReason = DeadReasonMaxAttempts; }
        DateTimeOffset? expiresAt = state == "in_flight" ? At(due) : null;
        return new QueueMessageInfo(id, body, state, GroupName(tenant, group), attempt, At(created), At(due), expiresAt, lastError, deadReason) { Tenant = tenant.Length == 0 ? null : tenant, MaxAttempts = maxAttempts };
    }

    private QueueOutcome DeleteQueue(DeleteQueueCommand cmd, List<PendingOp>? pending, out bool mutated)
    {
        mutated = false;
        var limit = Math.Clamp(cmd.Limit, 1, MaxAdminChunkSize);
        Span<byte> queueBuf = stackalloc byte[96];
        var queueUtf8 = EncodeAscii(cmd.Queue, queueBuf);
        var meta = LoadMeta(queueUtf8);
        if (meta.Version == 0 || meta.Deleted) { return QueueNotFound(cmd.Queue); }

        if (!cmd.Force)
        {
            if (HasAnyJob(queueUtf8))
            {
                return new QueueFailure(409, "queue_not_empty", $"Queue '{cmd.Queue}' still contains messages. Pass force=true to delete it.");
            }
            ClearOptions(queueUtf8);
            DeleteKeysForQueue(queueUtf8);
            var deletedMeta = new QueueMeta(meta.Version + 1, 5, 30, 0, 0, Deleted: true);
            UpsertQueueMeta(queueUtf8, in deletedMeta);
            mutated = true;
            if (pending is not null)
            {
                pending.Add(new PendingOp(OpLogKinds.Queue, "ts_queues", null, string.Empty, 0,
                    SerializeEmptyDeltaFast(in deletedMeta, queueUtf8, _now)));
            }
            return new QueueDeleted(cmd.Queue, 0, Done: true);
        }

        var selectedRows = SelectDeleteChunk(queueUtf8, limit);
        var ids = new List<string>(selectedRows.Count);
        long delDead = 0, delLeased = 0;
        for (var i = 0; i < selectedRows.Count; i++)
        {
            ids.Add(selectedRows[i].Id);
            if (selectedRows[i].WasDead) { delDead++; }
            else if (selectedRows[i].WasLeased) { delLeased++; }
        }
        if (ids.Count > 0)
        {
            DeleteJobsByIds(queueUtf8, ids);
        }
        var done = ids.Count < limit;
        if (done)
        {
            DeleteKeysForQueue(queueUtf8);
            var deletedMeta = new QueueMeta(meta.Version + 1, 5, 30, 0, 0, Deleted: true, Jobs: 0, Dead: 0, Leased: 0);
            UpsertQueueMeta(queueUtf8, in deletedMeta);
            mutated = true;
            if (pending is not null)
            {
                pending.Add(new PendingOp(OpLogKinds.Queue, "ts_queues", null, string.Empty, 0,
                    SerializeRemoveBatchDeltaFast(in deletedMeta, queueUtf8, _now, ids)));
            }
            return new QueueDeleted(cmd.Queue, ids.Count, Done: true);
        }

        BumpQueueCountsNoRet(queueUtf8, -ids.Count, -delDead, -delLeased);
        meta = meta with
        {
            Version = meta.Version + 1,
            Jobs = Math.Max(0, meta.Jobs - ids.Count),
            Dead = Math.Max(0, meta.Dead - delDead),
            Leased = Math.Max(0, meta.Leased - delLeased),
        };
        mutated = true;
        if (pending is not null)
        {
            pending.Add(new PendingOp(OpLogKinds.Queue, "ts_queues", null, string.Empty, 0,
                SerializeRemoveBatchDeltaFast(in meta, queueUtf8, _now, ids)));
        }
        return new QueueDeleted(cmd.Queue, ids.Count, Done: false);
    }

    private QueueOutcome Replay(ReplayQueueCommand cmd, List<PendingOp>? pending, out bool mutated)
    {
        mutated = false;
        var modeCount = (string.IsNullOrEmpty(cmd.Id) ? 0 : 1) + (cmd.Ids is not null ? 1 : 0) + (cmd.All ? 1 : 0);
        if (modeCount != 1)
        {
            return Invalid("Supply exactly one of id, ids or all: true.");
        }
        if (cmd.Ids is { Count: 0 or > MaxReplayIds })
        {
            return Invalid($"ids must contain 1 to {MaxReplayIds} message IDs.");
        }

        Span<byte> queueBuf = stackalloc byte[96];
        var queueUtf8 = EncodeAscii(cmd.Queue, queueBuf);
        var meta = LoadMeta(queueUtf8);
        if (meta.Version == 0 || meta.Deleted) { return QueueNotFound(cmd.Queue); }

        if (cmd.All)
        {
            var limit = Math.Clamp(cmd.Limit, 1, MaxAdminChunkSize);
            var maxSeq = cmd.MaxSeq ?? ReadMaxJobSeq(queueUtf8);
            if (maxSeq == 0) { return new QueueReplayed(0, [], Done: true, MaxSeq: 0); }

            var selected = SelectDeadMerged(queueUtf8, meta.Attempts, maxSeq, limit);
            if (selected.Count == 0)
            {
                return new QueueReplayed(0, [], Done: true, MaxSeq: maxSeq);
            }

            List<string> replayedIds = new(selected.Count);
            long repDead = 0, repLeased = 0;
            for (var i = 0; i < selected.Count; i++)
            {
                if (selected[i].ExplicitDead) { repDead++; }
                else { repLeased++; }
                ReplaySingleJobBySeq(selected[i].Seq, _now);
                replayedIds.Add(selected[i].Id);
            }
            BumpQueueCountsNoRet(queueUtf8, 0, -repDead, -repLeased);
            meta = meta with
            {
                Version = meta.Version + 1,
                Dead = Math.Max(0, meta.Dead - repDead),
                Leased = Math.Max(0, meta.Leased - repLeased),
            };
            MaybePruneKeys(_now, insertedKeys: false);
            mutated = true;
            if (pending is not null)
            {
                pending.Add(new PendingOp(OpLogKinds.Queue, "ts_queues", null, string.Empty, 0,
                    SerializeReplayBatchDeltaWriter(in meta, queueUtf8, _now, replayedIds)));
            }
            return new QueueReplayed(replayedIds.Count, [], Done: selected.Count < limit, MaxSeq: maxSeq);
        }

        List<string> targets = [];
        if (cmd.Id is { Length: > 0 } singleId)
        {
            targets.Add(singleId);
        }
        else if (cmd.Ids is { } rawIds)
        {
            HashSet<string> seen = new(StringComparer.Ordinal);
            for (var i = 0; i < rawIds.Count; i++)
            {
                var id = rawIds[i];
                if (string.IsNullOrEmpty(id)) { return Invalid("ids must not contain empty values."); }
                if (seen.Add(id)) { targets.Add(id); }
            }
        }

        List<string> foundIds = [];
        List<long> foundSeqs = [];
        List<string> notFound = [];
        long foundDead = 0, foundLeased = 0;
        for (var i = 0; i < targets.Count; i++)
        {
            var id = targets[i];
            if (TryFindDeadLetter(queueUtf8, id, meta.Attempts, out var seq))
            {
                if (TryInspectJobState(queueUtf8, id, out var wasDead, out var wasLeased))
                {
                    if (wasDead) { foundDead++; }
                    else if (wasLeased) { foundLeased++; }
                }
                foundIds.Add(id);
                foundSeqs.Add(seq);
            }
            else
            {
                notFound.Add(id);
            }
        }

        if (foundIds.Count == 0)
        {
            return new QueueReplayed(0, notFound);
        }

        BumpQueueCountsNoRet(queueUtf8, cmd.DeleteSelected ? -foundIds.Count : 0, -foundDead, -foundLeased);
        meta = meta with
        {
            Version = meta.Version + 1,
            Dead = Math.Max(0, meta.Dead - foundDead),
            Leased = Math.Max(0, meta.Leased - foundLeased),
        };
        if (cmd.DeleteSelected)
        {
            DeleteJobsByIds(queueUtf8, foundIds);
            mutated = true;
            pending?.Add(new PendingOp(OpLogKinds.Queue, "ts_queues", null, string.Empty, 0,
                SerializeRemoveBatchDeltaWriter(in meta, queueUtf8, _now, foundIds)));
            return new QueueReplayed(foundIds.Count, notFound);
        }
        for (var i = 0; i < foundSeqs.Count; i++)
        {
            ReplaySingleJobBySeq(foundSeqs[i], _now);
        }
        MaybePruneKeys(_now, insertedKeys: false);
        mutated = true;
        if (pending is not null)
        {
            pending.Add(new PendingOp(OpLogKinds.Queue, "ts_queues", null, string.Empty, 0,
                SerializeReplayBatchDeltaWriter(in meta, queueUtf8, _now, foundIds)));
        }
        return new QueueReplayed(foundIds.Count, notFound);
    }

    private QueueOutcome Purge(PurgeQueueCommand cmd, List<PendingOp>? pending, out bool mutated)
    {
        mutated = false;
        if (!IsValidPurgeState(cmd.State))
        {
            return Invalid("state is required and must be one of ready, delayed or dead.");
        }
        if (cmd.OlderThanSeconds is < 0 or > PurgeQueueCommand.MaxOlderThanSeconds || (cmd.OlderThanSeconds > 0 && cmd.State != "dead"))
        {
            return Invalid($"olderThanSeconds must be between 1 and {PurgeQueueCommand.MaxOlderThanSeconds} and needs the state dead.");
        }
        var limit = Math.Clamp(cmd.Limit, 1, MaxAdminChunkSize);
        Span<byte> queueBuf = stackalloc byte[96];
        var queueUtf8 = EncodeAscii(cmd.Queue, queueBuf);
        var meta = LoadMeta(queueUtf8);
        if (meta.Version == 0 || meta.Deleted) { return QueueNotFound(cmd.Queue); }

        var maxSeq = cmd.MaxSeq ?? ReadMaxJobSeq(queueUtf8);
        if (maxSeq == 0) { return new QueuePurged(0, Done: true, MaxSeq: 0); }

        List<PurgeRow> selected;
        if (cmd.RemovedTenant is { Length: > 0 } tenant)
        {
            selected = QueryPurgeRows("SELECT seq,id,due,dead,lease IS NOT NULL FROM _ts_jobs WHERE queue=?1 AND tenant=?6 AND seq<=?4 LIMIT ?5",
                queueUtf8, meta.Attempts, maxSeq, limit, tenant);
        }
        else if (cmd.State == "dead")
        {
            var deadRows = SelectDeadMerged(queueUtf8, meta.Attempts, maxSeq, limit, cmd.OlderThanSeconds > 0 ? _now - cmd.OlderThanSeconds * 1000L : long.MaxValue);
            selected = new List<PurgeRow>(deadRows.Count);
            for (var i = 0; i < deadRows.Count; i++)
            {
                selected.Add(new PurgeRow(deadRows[i].Seq, deadRows[i].Id, deadRows[i].Due, deadRows[i].ExplicitDead, !deadRows[i].ExplicitDead));
            }
        }
        else if (cmd.State == "ready")
        {
            selected = SelectPurgeMerged(PurgeReadyUngroupedSql, PurgeReadyGroupedSql, queueUtf8, meta.Attempts, maxSeq, limit);
        }
        else
        {
            selected = SelectPurgeMerged(PurgeDelayedUngroupedSql, PurgeDelayedGroupedSql, queueUtf8, meta.Attempts, maxSeq, limit);
        }

        if (selected.Count == 0)
        {
            return new QueuePurged(0, Done: true, MaxSeq: maxSeq);
        }

        List<string> removedIds = new(selected.Count);
        long purgedDead = 0, purgedLeased = 0;
        for (var i = 0; i < selected.Count; i++)
        {
            if (selected[i].WasDead) { purgedDead++; }
            else if (selected[i].WasLeased) { purgedLeased++; }
        }
        DeleteJobsBySeq(selected, removedIds);
        BumpQueueCountsNoRet(queueUtf8, -removedIds.Count, -purgedDead, -purgedLeased);
        meta = meta with
        {
            Version = meta.Version + 1,
            Jobs = Math.Max(0, meta.Jobs - removedIds.Count),
            Dead = Math.Max(0, meta.Dead - purgedDead),
            Leased = Math.Max(0, meta.Leased - purgedLeased),
        };
        MaybePruneKeys(_now, insertedKeys: false);
        mutated = true;
        if (pending is not null)
        {
            pending.Add(new PendingOp(OpLogKinds.Queue, "ts_queues", null, string.Empty, 0,
                SerializeRemoveBatchDeltaFast(in meta, queueUtf8, _now, removedIds)));
        }
        return new QueuePurged(removedIds.Count, Done: selected.Count < limit, MaxSeq: maxSeq);
    }

    private bool HasAnyJob(ReadOnlySpan<byte> queueUtf8)
    {
        Borrow(HasAnyJobSql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            var rc = StepStmt(stmt, pStmt);
            if (rc != raw.SQLITE_ROW && rc != raw.SQLITE_DONE) { ThrowSqliteError(rc); }
            var found = rc == raw.SQLITE_ROW;
            var resetRc = Reset(stmt, pStmt);
            if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
            healthy = wasReset = true;
            return found;
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    internal QueueNamesPageOutcome ListQueueNames(int limit, string? cursor)
    {
        if (limit is < 1 or > 100) { return Invalid("limit must be an integer between 1 and 100."); }
        if (!HasSchemaReadOnly() || !HasMetaDeletedColumnReadOnly()) { return new QueueNamesPage([], null); }
        var hasCursor = !string.IsNullOrEmpty(cursor);
        Borrow(hasCursor ? ListNamesPageSql : ListNamesSql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindInt64(stmt, pStmt, 1, limit + 1);
            if (hasCursor) { BindText(stmt, pStmt, 2, cursor!); }
            List<string> names = [];
            while (true)
            {
                var rc = StepStmt(stmt, pStmt);
                if (rc == raw.SQLITE_DONE) { break; }
                if (rc != raw.SQLITE_ROW) { ThrowSqliteError(rc); }
                names.Add(ColString(stmt, pStmt, 0));
            }
            var resetRc = Reset(stmt, pStmt);
            if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
            healthy = wasReset = true;
            string? nextCursor = null;
            if (names.Count > limit)
            {
                names.RemoveAt(names.Count - 1);
                nextCursor = names[^1];
            }
            return new QueueNamesPage(names, nextCursor);
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private long ReadMaxJobSeq(ReadOnlySpan<byte> queueUtf8)
    {
        _ = queueUtf8;
        Borrow(MaxJobSeqSql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            var rc = StepStmt(stmt, pStmt);
            long maxSeq = 0;
            if (rc == raw.SQLITE_ROW && ColType(stmt, pStmt, 0) != raw.SQLITE_NULL) { maxSeq = ColInt64(stmt, pStmt, 0); }
            else if (rc != raw.SQLITE_ROW && rc != raw.SQLITE_DONE) { ThrowSqliteError(rc); }
            var resetRc = Reset(stmt, pStmt);
            if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
            healthy = wasReset = true;
            return maxSeq;
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private List<(string Id, bool WasDead, bool WasLeased)> SelectDeleteChunk(ReadOnlySpan<byte> queueUtf8, int limit)
    {
        Borrow(DeleteJobChunkSql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            BindInt64(stmt, pStmt, 2, limit);
            List<(string Id, bool WasDead, bool WasLeased)> rows = [];
            while (true)
            {
                var rc = StepStmt(stmt, pStmt);
                if (rc == raw.SQLITE_DONE) { break; }
                if (rc != raw.SQLITE_ROW) { ThrowSqliteError(rc); }
                rows.Add((ColString(stmt, pStmt, 0), ColInt64(stmt, pStmt, 1) != 0, ColInt64(stmt, pStmt, 2) != 0));
            }
            var resetRc = Reset(stmt, pStmt);
            if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
            healthy = wasReset = true;
            return rows;
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private void DeleteJobsByIds(ReadOnlySpan<byte> queueUtf8, List<string> ids)
    {
        Borrow(DeleteJobSql, out var lease);
        var healthy = false;
        var wasReset = false;
        Span<byte> idBuf = stackalloc byte[64];
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            for (var i = 0; i < ids.Count; i++)
            {
                healthy = wasReset = false;
                var id = ids[i];
                if (TryEncodeAscii(id, idBuf, out var idUtf8)) { BindUtf8Static(stmt, pStmt, 2, idUtf8); }
                else { BindText(stmt, pStmt, 2, id); }
                StepDoneAndReset(stmt, pStmt, ref healthy, ref wasReset);
            }
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private void DeleteJobsBySeq(List<PurgeRow> rows, List<string> removedIds)
    {
        Borrow(DeleteJobBySeqSql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            for (var i = 0; i < rows.Count; i++)
            {
                healthy = wasReset = false;
                BindInt64(stmt, pStmt, 1, rows[i].Seq);
                StepDoneAndReset(stmt, pStmt, ref healthy, ref wasReset);
                removedIds.Add(rows[i].Id);
            }
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private void DeleteKeysForQueue(ReadOnlySpan<byte> queueUtf8)
    {
        Borrow(DeleteKeysForQueueSql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            StepDoneAndReset(stmt, pStmt, ref healthy, ref wasReset);
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private static QueueStats ReadStatsRow(sqlite3_stmt stmt, nint pStmt) =>
        new(
            ColString(stmt, pStmt, 0),
            ColInt64(stmt, pStmt, 5),
            ColInt64(stmt, pStmt, 6),
            ColInt64(stmt, pStmt, 7),
            ColInt64(stmt, pStmt, 8),
            ColInt64(stmt, pStmt, 9),
            ColType(stmt, pStmt, 10) == raw.SQLITE_NULL ? null : At(ColInt64(stmt, pStmt, 10)),
            ColType(stmt, pStmt, 11) == raw.SQLITE_NULL ? null : At(ColInt64(stmt, pStmt, 11)),
            null,
            (int)ColInt64(stmt, pStmt, 1),
            (int)ColInt64(stmt, pStmt, 2),
            ColInt64(stmt, pStmt, 3),
            ColInt64(stmt, pStmt, 4));
}
