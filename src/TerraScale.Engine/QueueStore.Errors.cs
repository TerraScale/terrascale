using SQLitePCL;

namespace TerraScale.Engine;

internal readonly partial struct QueueStore
{
    private const string BrowseNewestDeadSql = """
        SELECT seq,id,body,lane,attempt,created,due,lease,dead,last_error,dead_reason,attempt_limit,tenant FROM _ts_jobs
        WHERE queue=?1 AND (dead=1 OR (lease IS NOT NULL AND attempt>=COALESCE(attempt_limit,?3) AND due<=?2))
        ORDER BY due DESC,seq DESC LIMIT ?4
        """;

    internal QueueOutcome ReadNewestDeadLetters(string queue, int limit)
    {
        if (!ValidName(queue)) { return Invalid("Use a queue name of 1–96 letters, digits, underscores, colons or hyphens."); }
        if (!HasSchemaReadOnly() || !HasMetaDeletedColumnReadOnly()) { return QueueNotFound(queue); }
        Span<byte> queueBuf = stackalloc byte[96];
        var queueUtf8 = EncodeAscii(queue, queueBuf);
        var meta = LoadMeta(queueUtf8);
        if (meta.Version == 0 || meta.Deleted) { return QueueNotFound(queue); }
        var clamped = Math.Clamp(limit, 1, 1000);
        var messages = new List<QueueMessageInfo>(Math.Min(clamped, 100));
        Borrow(ReadSql(BrowseNewestDeadSql), out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            BindInt64(stmt, pStmt, 2, _now);
            BindInt64(stmt, pStmt, 3, meta.Attempts);
            BindInt64(stmt, pStmt, 4, clamped + 1);
            var hasMore = false;
            while (true)
            {
                var rc = StepStmt(stmt, pStmt);
                if (rc == raw.SQLITE_DONE) { break; }
                if (rc != raw.SQLITE_ROW) { ThrowSqliteError(rc); }
                if (messages.Count >= clamped)
                {
                    hasMore = true;
                    break;
                }
                messages.Add(ReadMessageInfo(stmt, pStmt, meta.Attempts));
            }
            var resetRc = Reset(stmt, pStmt);
            if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
            healthy = wasReset = true;
            return new QueueMessagesPage(messages, hasMore ? "truncated" : null);
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }
}
