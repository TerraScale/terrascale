using SQLitePCL;

namespace TerraScale.Engine;

internal readonly partial struct QueueStore
{
    private const string HasExpiredOutboxDeadSql = """
        SELECT 1 FROM _ts_jobs
        WHERE queue=?1 AND dead=0 AND broker_state=0 AND lease IS NOT NULL AND due<=?2 AND attempt>=?3
        LIMIT 1
        """;

    private const string MarkHandedOffSql = """
        UPDATE _ts_jobs SET broker_state=1,broker_seq=?4
        WHERE seq=?5 AND queue=?1 AND id=?2 AND dispatch_gen=?3 AND dead=0 AND broker_state=0
        """;

    private const string MarkHandedOffByIdSql = """
        UPDATE _ts_jobs SET broker_state=1,broker_seq=?4
        WHERE queue=?1 AND id=?2 AND dispatch_gen=?3 AND dead=0 AND broker_state=0
        """;

    internal QueueBrokerAckOutcome MarkOutboxHandedOff(string queue, IReadOnlyList<QueueOutboxAck> acks, out bool mutated)
    {
        mutated = false;
        if (!ValidName(queue)) { return Invalid("Use a queue name of 1–96 letters, digits, underscores, colons or hyphens."); }
        if (acks.Count == 0) { return new QueueBrokerAcked(0); }

        EnsureSchema();
        Span<byte> queueBuf = stackalloc byte[96];
        Span<byte> idBuf = stackalloc byte[64];
        var queueUtf8 = EncodeAscii(queue, queueBuf);
        var updated = 0;

        StmtLease seqLease = default, idLease = default;
        bool seqRented = false, idRented = false, seqHealthy = false, idHealthy = false, seqReset = false, idReset = false;
        try
        {
            for (var i = 0; i < acks.Count; i++)
            {
                var ack = acks[i];
                if (ack.JobSequence > 0)
                {
                    if (!seqRented) { Borrow(MarkHandedOffSql, out seqLease); seqRented = true; BindUtf8Static(seqLease.Stmt!, seqLease.StmtPtr, 1, queueUtf8); }
                    seqHealthy = seqReset = false;
                    var stmt = seqLease.Stmt!;
                    var pStmt = seqLease.StmtPtr;
                    if (TryEncodeAscii(ack.Id, idBuf, out var idUtf8)) { BindUtf8Static(stmt, pStmt, 2, idUtf8); }
                    else { BindText(stmt, pStmt, 2, ack.Id); }
                    BindInt64(stmt, pStmt, 3, ack.DispatchGen);
                    BindInt64(stmt, pStmt, 4, unchecked((long)ack.BrokerSeq));
                    BindInt64(stmt, pStmt, 5, ack.JobSequence);
                    StepDoneAndReset(stmt, pStmt, ref seqHealthy, ref seqReset);
                }
                else
                {
                    if (!idRented) { Borrow(MarkHandedOffByIdSql, out idLease); idRented = true; BindUtf8Static(idLease.Stmt!, idLease.StmtPtr, 1, queueUtf8); }
                    idHealthy = idReset = false;
                    var stmt = idLease.Stmt!;
                    var pStmt = idLease.StmtPtr;
                    if (TryEncodeAscii(ack.Id, idBuf, out var idUtf8)) { BindUtf8Static(stmt, pStmt, 2, idUtf8); }
                    else { BindText(stmt, pStmt, 2, ack.Id); }
                    BindInt64(stmt, pStmt, 3, ack.DispatchGen);
                    BindInt64(stmt, pStmt, 4, unchecked((long)ack.BrokerSeq));
                    StepDoneAndReset(stmt, pStmt, ref idHealthy, ref idReset);
                }
                updated += raw.sqlite3_changes(_db);
            }
        }
        finally
        {
            if (seqRented) { seqLease.Return(seqHealthy, alreadyReset: seqReset); }
            if (idRented) { idLease.Return(idHealthy, alreadyReset: idReset); }
        }

        mutated = updated > 0;
        return new QueueBrokerAcked(updated);
    }

    internal bool TryPrepareOutboxReadOnly(string queue, int limit, out QueueOutboxOutcome outcome)
    {
        if (!ValidName(queue))
        {
            outcome = Invalid("Use a queue name of 1–96 letters, digits, underscores, colons or hyphens.");
            return true;
        }
        if (limit is < 1 or > SendQueueCommand.MaxCommitMessages)
        {
            outcome = Invalid("Invalid outbox batch limit.");
            return true;
        }
        if (!HasSchemaReadOnly())
        {
            outcome = new QueueOutboxBatch(false, [], 5, 30, null, false);
            return true;
        }
        if (!HasBrokerSchemaReadOnly())
        {
            outcome = default;
            return false;
        }

        Span<byte> queueBuf = stackalloc byte[96];
        var queueUtf8 = EncodeAscii(queue, queueBuf);
        var meta = LoadMeta(queueUtf8);
        if (meta.Version == 0)
        {
            outcome = new QueueOutboxBatch(false, [], 5, 30, null, false);
            return true;
        }

        if (HasExpiredOutboxDeadRow(queueUtf8, meta.Attempts))
        {
            outcome = default;
            return false;
        }

        List<QueueOutboxItem> items = [];
        Borrow(OutboxReadySelectSql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            BindInt64(stmt, pStmt, 2, _now);
            BindInt64(stmt, pStmt, 3, meta.Attempts);
            BindInt64(stmt, pStmt, 4, limit);
            while (true)
            {
                var rc = StepStmt(stmt, pStmt);
                if (rc == raw.SQLITE_DONE) { break; }
                if (rc != raw.SQLITE_ROW) { ThrowSqliteError(rc); }
                items.Add(new QueueOutboxItem(
                    ColString(stmt, pStmt, 1),
                    ColInt64(stmt, pStmt, 2),
                    ColInt64(stmt, pStmt, 0)));
            }
            var resetRc = Reset(stmt, pStmt);
            if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
            healthy = wasReset = true;
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }

        var nextDueAt = ReadNextDue(queueUtf8, futureOnly: true);
        var hasReadyJobs = items.Count > 0 || HasReadyBrokerRow(queueUtf8);
        outcome = new QueueOutboxBatch(true, items, meta.Attempts, meta.Visibility, nextDueAt, hasReadyJobs);
        return true;
    }

    private bool HasExpiredOutboxDeadRow(ReadOnlySpan<byte> queueUtf8, int maxAttempts)
    {
        Borrow(HasExpiredOutboxDeadSql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            BindInt64(stmt, pStmt, 2, _now);
            BindInt64(stmt, pStmt, 3, maxAttempts);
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
}
