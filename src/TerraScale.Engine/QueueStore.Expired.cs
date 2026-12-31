using SQLitePCL;
using TerraScale.Engine.Replication;

namespace TerraScale.Engine;

internal readonly partial struct QueueStore
{
    private const int MaxDeadReasons = 50;
    private const int DropStep = 100;

    private const string DeadReasonsSql = """
        SELECT dead_reason,COUNT(*) FROM (
            SELECT COALESCE(dead_reason,'max_attempts') AS dead_reason FROM _ts_jobs WHERE queue=?1 AND dead=1
            UNION ALL
            SELECT 'max_attempts' FROM _ts_jobs j WHERE queue=?1 AND dead=0 AND lease IS NOT NULL AND due<=?2
                AND attempt>=COALESCE(attempt_limit,(SELECT attempts FROM _ts_queues WHERE name=?1))
        ) GROUP BY dead_reason ORDER BY COUNT(*) DESC,dead_reason LIMIT ?3
        """;

    private Dictionary<string, long> CountDeadReasons(string queue)
    {
        Span<byte> queueBuf = stackalloc byte[96];
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        Borrow(ReadSql(DeadReasonsSql), out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, EncodeAscii(queue, queueBuf));
            BindInt64(stmt, pStmt, 2, _now);
            BindInt64(stmt, pStmt, 3, MaxDeadReasons);
            while (true)
            {
                var rc = StepStmt(stmt, pStmt);
                if (rc == raw.SQLITE_DONE) { break; }
                if (rc != raw.SQLITE_ROW) { ThrowSqliteError(rc); }
                counts[ColString(stmt, pStmt, 0)] = ColInt64(stmt, pStmt, 1);
            }
            var resetRc = Reset(stmt, pStmt);
            if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
            healthy = wasReset = true;
            return counts;
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private void DropExpired(ReadOnlySpan<byte> queueUtf8, ref QueueMeta meta, List<PurgeRow> dropped, List<PendingOp>? pending)
    {
        var leased = 0L;
        for (var i = 0; i < dropped.Count; i++) { if (dropped[i].WasLeased) { leased++; } }
        List<string> removed = new(dropped.Count);
        DeleteJobsBySeq(dropped, removed);
        BumpQueueCountsNoRet(queueUtf8, -removed.Count, 0, -leased);
        meta = meta with { Version = meta.Version + 1, Jobs = Math.Max(0, meta.Jobs - removed.Count), Leased = Math.Max(0, meta.Leased - leased) };
        pending?.Add(new PendingOp(OpLogKinds.Queue, "ts_queues", null, string.Empty, 0, SerializeRemoveBatchDeltaFast(in meta, queueUtf8, _now, removed)));
        dropped.Clear();
    }
}
