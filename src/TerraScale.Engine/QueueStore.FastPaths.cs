using SQLitePCL;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

internal readonly partial struct QueueStore
{
    private const string InspectJobStateSql = "SELECT dead, lease IS NOT NULL FROM _ts_jobs WHERE queue=?1 AND id=?2 LIMIT 1";
    private const string HasLaneJobSql = "SELECT 1 FROM _ts_jobs WHERE queue=?1 AND dead=0 AND lane IS NOT NULL LIMIT 1";
    private const string ReceiveUngroupedSql = "SELECT seq,id,body,lane,attempt,created,lease,due,tenant,attempt_limit,expires,traceparent,guest_key,last_error FROM _ts_jobs WHERE queue=?1 AND dead=0 AND lane IS NULL AND due<=?2 ORDER BY due,seq LIMIT ?3";
    private const string ReceiveRawSql = "SELECT seq,id,body,lane,attempt,created,lease,due,tenant,attempt_limit,expires FROM _ts_jobs WHERE queue=?1 AND dead=0 AND lane IS NULL AND due<=?2 ORDER BY due,seq LIMIT ?3";
    private static readonly string ReceiveNormalSql = ReceiveUngroupedSql.Replace("AND lane IS NULL", "AND lane IS NULL AND priority=0", StringComparison.Ordinal);
    private static readonly string ReceiveNormalRawSql = ReceiveRawSql.Replace("AND lane IS NULL", "AND lane IS NULL AND priority=0", StringComparison.Ordinal);
    private const string ReceiveUnlabeledSql = "SELECT seq,id,body,lane,attempt,created,lease,due,tenant,attempt_limit,expires,traceparent,guest_key,last_error FROM _ts_jobs WHERE queue=?1 AND dead=0 AND lane IS NULL AND tenant='' AND due<=?2 ORDER BY due,seq LIMIT ?3";
    private const string HasLabelSql = "SELECT 1 FROM _ts_jobs WHERE queue=?1 AND dead=0 AND tenant<>'' LIMIT 1";
    private const string ReceiveLaneHeadsSql = """
        WITH RECURSIVE lanes(lane,seq) AS (
            SELECT lane,seq FROM (SELECT lane,seq FROM _ts_jobs WHERE queue=?1 AND dead=0 AND lane IS NOT NULL ORDER BY lane,seq LIMIT 1)
            UNION ALL
            SELECT j.lane,j.seq FROM lanes l
            JOIN _ts_jobs j ON j.seq=(SELECT n.seq FROM _ts_jobs n WHERE n.queue=?1 AND n.dead=0 AND n.lane>l.lane ORDER BY n.lane,n.seq LIMIT 1)
        )
        SELECT j.seq,j.id,j.body,j.lane,j.attempt,j.created,j.lease,j.due,j.tenant,j.attempt_limit,j.expires,j.traceparent,j.guest_key,j.last_error
        FROM lanes l JOIN _ts_jobs j ON j.seq=l.seq
        WHERE j.due<=?2
        ORDER BY j.due,j.seq LIMIT ?3
        """;
    private const string NextDueUngroupedSql = "SELECT due FROM _ts_jobs WHERE queue=?1 AND dead=0 AND lane IS NULL ORDER BY due ASC LIMIT 1";
    private const string MaxDueUngroupedSql = "SELECT due FROM _ts_jobs WHERE queue=?1 AND dead=0 AND lane IS NULL ORDER BY due DESC LIMIT 1";
    private const string NextFutureDueUngroupedSql = "SELECT due FROM _ts_jobs WHERE queue=?1 AND dead=0 AND lane IS NULL AND due>?2 ORDER BY due ASC LIMIT 1";
    private const string CountFutureUngroupedSql = "SELECT COUNT(*) FROM _ts_jobs WHERE queue=?1 AND dead=0 AND lane IS NULL AND due>?2";
    private const string NextDueLaneHeadsSql = """
        WITH RECURSIVE lanes(lane,seq) AS (
            SELECT lane,seq FROM (SELECT lane,seq FROM _ts_jobs WHERE queue=?1 AND dead=0 AND lane IS NOT NULL ORDER BY lane,seq LIMIT 1)
            UNION ALL
            SELECT j.lane,j.seq FROM lanes l
            JOIN _ts_jobs j ON j.seq=(SELECT n.seq FROM _ts_jobs n WHERE n.queue=?1 AND n.dead=0 AND n.lane>l.lane ORDER BY n.lane,n.seq LIMIT 1)
        )
        SELECT j.due FROM lanes l JOIN _ts_jobs j ON j.seq=l.seq
        ORDER BY j.due ASC LIMIT 1
        """;
    private const string NextFutureDueLaneHeadsSql = """
        WITH RECURSIVE lanes(lane,seq) AS (
            SELECT lane,seq FROM (SELECT lane,seq FROM _ts_jobs WHERE queue=?1 AND dead=0 AND lane IS NOT NULL ORDER BY lane,seq LIMIT 1)
            UNION ALL
            SELECT j.lane,j.seq FROM lanes l
            JOIN _ts_jobs j ON j.seq=(SELECT n.seq FROM _ts_jobs n WHERE n.queue=?1 AND n.dead=0 AND n.lane>l.lane ORDER BY n.lane,n.seq LIMIT 1)
        )
        SELECT j.due FROM lanes l JOIN _ts_jobs j ON j.seq=l.seq
        WHERE j.due>?2
        ORDER BY j.due ASC LIMIT 1
        """;
    private const string LeasedSummarySql = "SELECT due,attempt,attempt_limit FROM _ts_jobs WHERE queue=?1 AND dead=0 AND lease IS NOT NULL";
    private const string DeadChunkExplicitSql = "SELECT seq,id,due FROM _ts_jobs WHERE queue=?1 AND dead=1 AND seq<=?2 AND due<=?4 ORDER BY due,seq LIMIT ?3";
    private const string DeadChunkImplicitSql = "SELECT seq,id,due FROM _ts_jobs WHERE queue=?1 AND dead=0 AND lease IS NOT NULL AND due<=?2 AND attempt>=COALESCE(attempt_limit,?3) AND seq<=?4 AND due<=?6 ORDER BY due,seq LIMIT ?5";
    private const string PurgeReadyUngroupedSql = "SELECT seq,id,due,0,lease IS NOT NULL FROM _ts_jobs WHERE queue=?1 AND dead=0 AND lane IS NULL AND due<=?2 AND seq<=?4 AND (lease IS NULL OR attempt<COALESCE(attempt_limit,?3)) ORDER BY due,seq LIMIT ?5";
    private const string PurgeReadyGroupedSql = "SELECT seq,id,due,0,lease IS NOT NULL FROM _ts_jobs WHERE queue=?1 AND dead=0 AND lane IS NOT NULL AND due<=?2 AND seq<=?4 AND (lease IS NULL OR attempt<COALESCE(attempt_limit,?3)) ORDER BY due,seq LIMIT ?5";
    private const string PurgeDelayedUngroupedSql = "SELECT seq,id,due,0,0 FROM _ts_jobs WHERE queue=?1 AND dead=0 AND lane IS NULL AND due>?2 AND seq<=?4 AND lease IS NULL ORDER BY due,seq LIMIT ?5";
    private const string PurgeDelayedGroupedSql = "SELECT seq,id,due,0,0 FROM _ts_jobs WHERE queue=?1 AND dead=0 AND lane IS NOT NULL AND due>?2 AND seq<=?4 AND lease IS NULL ORDER BY due,seq LIMIT ?5";
    private const string BrowseReadyUngroupedSql = "SELECT seq,id,body,lane,attempt,created,due,lease,dead,last_error,dead_reason,attempt_limit,tenant FROM _ts_jobs WHERE queue=?1 AND dead=0 AND lane IS NULL AND due<=?2 AND (lease IS NULL OR attempt<COALESCE(attempt_limit,?3)) ORDER BY due,seq LIMIT ?4";
    private const string BrowseReadyUngroupedPagedSql = "SELECT seq,id,body,lane,attempt,created,due,lease,dead,last_error,dead_reason,attempt_limit,tenant FROM _ts_jobs WHERE queue=?1 AND dead=0 AND lane IS NULL AND due<=?2 AND (lease IS NULL OR attempt<COALESCE(attempt_limit,?3)) AND (due>?5 OR (due=?5 AND seq>?6)) ORDER BY due,seq LIMIT ?4";
    private const string BrowseReadyGroupedSql = "SELECT seq,id,body,lane,attempt,created,due,lease,dead,last_error,dead_reason,attempt_limit,tenant FROM _ts_jobs WHERE queue=?1 AND dead=0 AND lane IS NOT NULL AND due<=?2 AND (lease IS NULL OR attempt<COALESCE(attempt_limit,?3)) ORDER BY due,seq LIMIT ?4";
    private const string BrowseReadyGroupedPagedSql = "SELECT seq,id,body,lane,attempt,created,due,lease,dead,last_error,dead_reason,attempt_limit,tenant FROM _ts_jobs WHERE queue=?1 AND dead=0 AND lane IS NOT NULL AND due<=?2 AND (lease IS NULL OR attempt<COALESCE(attempt_limit,?3)) AND (due>?5 OR (due=?5 AND seq>?6)) ORDER BY due,seq LIMIT ?4";
    private const string BrowseDelayedUngroupedSql = "SELECT seq,id,body,lane,attempt,created,due,lease,dead,last_error,dead_reason,attempt_limit,tenant FROM _ts_jobs WHERE queue=?1 AND dead=0 AND lane IS NULL AND due>?2 AND lease IS NULL ORDER BY due,seq LIMIT ?4";
    private const string BrowseDelayedUngroupedPagedSql = "SELECT seq,id,body,lane,attempt,created,due,lease,dead,last_error,dead_reason,attempt_limit,tenant FROM _ts_jobs WHERE queue=?1 AND dead=0 AND lane IS NULL AND due>?2 AND lease IS NULL AND (due>?5 OR (due=?5 AND seq>?6)) ORDER BY due,seq LIMIT ?4";
    private const string BrowseDelayedGroupedSql = "SELECT seq,id,body,lane,attempt,created,due,lease,dead,last_error,dead_reason,attempt_limit,tenant FROM _ts_jobs WHERE queue=?1 AND dead=0 AND lane IS NOT NULL AND due>?2 AND lease IS NULL ORDER BY due,seq LIMIT ?4";
    private const string BrowseDelayedGroupedPagedSql = "SELECT seq,id,body,lane,attempt,created,due,lease,dead,last_error,dead_reason,attempt_limit,tenant FROM _ts_jobs WHERE queue=?1 AND dead=0 AND lane IS NOT NULL AND due>?2 AND lease IS NULL AND (due>?5 OR (due=?5 AND seq>?6)) ORDER BY due,seq LIMIT ?4";

    private readonly record struct ReceiveCandidate(long Seq, string Id, byte[] BodyUtf8, string? Lane, int Attempt, long Created, bool HadLease, long Due, string? Tenant, int? AttemptLimit, string? Traceparent, string? Key, string? LastError, long? Expires);
    private readonly record struct DeadRow(long Seq, string Id, long Due, bool ExplicitDead);
    private readonly record struct PurgeRow(long Seq, string Id, long Due, bool WasDead, bool WasLeased);

    private bool TryInspectJobState(ReadOnlySpan<byte> queueUtf8, string id, out bool dead, out bool leased)
    {
        dead = false;
        leased = false;
        Borrow(InspectJobStateSql, out var lease);
        var healthy = false;
        var wasReset = false;
        Span<byte> idBuf = stackalloc byte[64];
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            if (TryEncodeAscii(id, idBuf, out var idUtf8)) { BindUtf8Static(stmt, pStmt, 2, idUtf8); } else { BindText(stmt, pStmt, 2, id); }
            var rc = StepStmt(stmt, pStmt);
            var found = false;
            if (rc == raw.SQLITE_ROW)
            {
                found = true;
                dead = ColInt64(stmt, pStmt, 0) != 0;
                leased = ColInt64(stmt, pStmt, 1) != 0;
            }
            else if (rc != raw.SQLITE_DONE) { ThrowSqliteError(rc); }
            var resetRc = Reset(stmt, pStmt);
            if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
            healthy = wasReset = true;
            return found;
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private bool HasAnyLaneJob(ReadOnlySpan<byte> queueUtf8)
    {
        Borrow(HasLaneJobSql, out var lease);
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

    private List<ReceiveCandidate> ReadReceiveCandidates(ReadOnlySpan<byte> queueUtf8, int fetchLimit, out bool hasLanes, string? tenant = null, bool rawBodyOnly = false, bool prioritized = false)
    {
        if (tenant is { Length: > 0 })
        {
            hasLanes = HasAnyLaneJob(queueUtf8);
            return HasLabelIndexes() ? QueryReceiveRows(ReceiveSelectSql, queueUtf8, fetchLimit, tenant) : [];
        }
        if (tenant is "" && HasLabelIndexes() && ReadScalarLong(HasLabelSql, queueUtf8, bindNow: false) is not null)
        {
            hasLanes = HasAnyLaneJob(queueUtf8);
            return QueryReceiveRows(ReceiveMixedSql, queueUtf8, fetchLimit);
        }
        var sql = tenant is not null ? ReceiveUnlabeledSql : rawBodyOnly ? ReceiveRawSql : ReceiveUngroupedSql;
        var urgent = prioritized && tenant is null ? QueryReceiveRows(ReceivePrioritySql, queueUtf8, fetchLimit, rawBodyOnly: rawBodyOnly) : [];
        if (urgent.Count >= fetchLimit)
        {
            hasLanes = HasAnyLaneJob(queueUtf8);
            return urgent;
        }
        var remaining = fetchLimit - urgent.Count;
        if (urgent.Count > 0) { sql = rawBodyOnly ? ReceiveNormalRawSql : ReceiveNormalSql; }
        var ungrouped = QueryReceiveRows(sql, queueUtf8, remaining, rawBodyOnly: rawBodyOnly);
        hasLanes = HasAnyLaneJob(queueUtf8);
        if (!hasLanes)
        {
            if (urgent.Count == 0) { return ungrouped; }
            urgent.AddRange(ungrouped);
            return urgent;
        }
        var grouped = QueryReceiveRows(ReceiveLaneHeadsSql, queueUtf8, remaining, rawBodyOnly: rawBodyOnly);
        if (urgent.Count == 0 && grouped.Count == 0) { return ungrouped; }
        if (urgent.Count == 0 && ungrouped.Count == 0) { return grouped; }
        var merged = urgent;
        merged.EnsureCapacity(Math.Min(fetchLimit, urgent.Count + ungrouped.Count + grouped.Count));
        int i = 0, j = 0;
        while (merged.Count < fetchLimit && (i < ungrouped.Count || j < grouped.Count))
        {
            if (j >= grouped.Count || (i < ungrouped.Count && CompareDueSeq(ungrouped[i].Due, ungrouped[i].Seq, grouped[j].Due, grouped[j].Seq) <= 0))
            {
                merged.Add(ungrouped[i++]);
            }
            else
            {
                merged.Add(grouped[j++]);
            }
        }
        return merged;
    }

    private List<ReceiveCandidate> QueryReceiveRows(string sql, ReadOnlySpan<byte> queueUtf8, int limit, string? tenant = null, bool rawBodyOnly = false)
    {
        Borrow(sql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            BindInt64(stmt, pStmt, 2, _now);
            BindInt64(stmt, pStmt, 3, limit);
            if (tenant is not null) { BindText(stmt, pStmt, 4, tenant); }
            List<ReceiveCandidate> list = [];
            while (true)
            {
                var rc = StepStmt(stmt, pStmt);
                if (rc == raw.SQLITE_DONE) { break; }
                if (rc != raw.SQLITE_ROW) { ThrowSqliteError(rc); }
                list.Add(new ReceiveCandidate(
                    ColInt64(stmt, pStmt, 0),
                    ColString(stmt, pStmt, 1),
                    DecodeBodyBytes(stmt, pStmt, 2),
                    ColType(stmt, pStmt, 3) == raw.SQLITE_NULL ? null : ColString(stmt, pStmt, 3),
                    (int)ColInt64(stmt, pStmt, 4),
                    ColInt64(stmt, pStmt, 5),
                    ColType(stmt, pStmt, 6) != raw.SQLITE_NULL,
                    ColInt64(stmt, pStmt, 7),
                    ColString(stmt, pStmt, 8) is { Length: > 0 } tenantId ? tenantId : null,
                    ColType(stmt, pStmt, 9) == raw.SQLITE_NULL ? null : (int)ColInt64(stmt, pStmt, 9),
                    rawBodyOnly ? null : OptionalText(stmt, pStmt, 11), rawBodyOnly ? null : OptionalText(stmt, pStmt, 12),
                    rawBodyOnly ? null : OptionalText(stmt, pStmt, 13),
                    ColType(stmt, pStmt, 10) == raw.SQLITE_NULL ? null : ColInt64(stmt, pStmt, 10)));
            }
            var resetRc = Reset(stmt, pStmt);
            if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
            healthy = wasReset = true;
            return list;
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private long? ReadScalarLong(string sql, ReadOnlySpan<byte> queueUtf8, bool bindNow)
    {
        Borrow(sql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            if (bindNow) { BindInt64(stmt, pStmt, 2, _now); }
            var rc = StepStmt(stmt, pStmt);
            long? result = null;
            if (rc == raw.SQLITE_ROW) { if (ColType(stmt, pStmt, 0) != raw.SQLITE_NULL) { result = ColInt64(stmt, pStmt, 0); } }
            else if (rc != raw.SQLITE_DONE) { ThrowSqliteError(rc); }
            var resetRc = Reset(stmt, pStmt);
            if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
            healthy = wasReset = true;
            return result;
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private static int CompareDueSeq(long aDue, long aSeq, long bDue, long bSeq)
    {
        var cmp = aDue.CompareTo(bDue);
        return cmp != 0 ? cmp : aSeq.CompareTo(bSeq);
    }

    private List<DeadRow> SelectDeadMerged(ReadOnlySpan<byte> queueUtf8, int maxAttempts, long maxSeq, int limit, long diedBefore = long.MaxValue)
    {
        List<DeadRow> explicitRows = [];
        Borrow(DeadChunkExplicitSql, out var expLease);
        var expHealthy = false;
        var expReset = false;
        try
        {
            var stmt = expLease.Stmt!;
            var pStmt = expLease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            BindInt64(stmt, pStmt, 2, maxSeq);
            BindInt64(stmt, pStmt, 3, limit);
            BindInt64(stmt, pStmt, 4, diedBefore);
            while (true)
            {
                var rc = StepStmt(stmt, pStmt);
                if (rc == raw.SQLITE_DONE) { break; }
                if (rc != raw.SQLITE_ROW) { ThrowSqliteError(rc); }
                explicitRows.Add(new DeadRow(ColInt64(stmt, pStmt, 0), ColString(stmt, pStmt, 1), ColInt64(stmt, pStmt, 2), true));
            }
            var resetRc = Reset(stmt, pStmt);
            if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
            expHealthy = expReset = true;
        }
        finally { expLease.Return(expHealthy, alreadyReset: expReset); }

        List<DeadRow> implicitRows = [];
        Borrow(DeadChunkImplicitSql, out var impLease);
        var impHealthy = false;
        var impReset = false;
        try
        {
            var stmt = impLease.Stmt!;
            var pStmt = impLease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            BindInt64(stmt, pStmt, 2, _now);
            BindInt64(stmt, pStmt, 3, maxAttempts);
            BindInt64(stmt, pStmt, 4, maxSeq);
            BindInt64(stmt, pStmt, 5, limit);
            BindInt64(stmt, pStmt, 6, diedBefore);
            while (true)
            {
                var rc = StepStmt(stmt, pStmt);
                if (rc == raw.SQLITE_DONE) { break; }
                if (rc != raw.SQLITE_ROW) { ThrowSqliteError(rc); }
                implicitRows.Add(new DeadRow(ColInt64(stmt, pStmt, 0), ColString(stmt, pStmt, 1), ColInt64(stmt, pStmt, 2), false));
            }
            var resetRc = Reset(stmt, pStmt);
            if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
            impHealthy = impReset = true;
        }
        finally { impLease.Return(impHealthy, alreadyReset: impReset); }

        if (implicitRows.Count == 0) { return explicitRows; }
        if (explicitRows.Count == 0) { return implicitRows; }
        var merged = new List<DeadRow>(Math.Min(limit, explicitRows.Count + implicitRows.Count));
        int i = 0, j = 0;
        while (merged.Count < limit && (i < explicitRows.Count || j < implicitRows.Count))
        {
            if (j >= implicitRows.Count || (i < explicitRows.Count && CompareDueSeq(explicitRows[i].Due, explicitRows[i].Seq, implicitRows[j].Due, implicitRows[j].Seq) <= 0))
            {
                merged.Add(explicitRows[i++]);
            }
            else
            {
                merged.Add(implicitRows[j++]);
            }
        }
        return merged;
    }

    private List<PurgeRow> SelectPurgeMerged(string ungroupedSql, string groupedSql, ReadOnlySpan<byte> queueUtf8, int maxAttempts, long maxSeq, int limit)
    {
        var ungrouped = QueryPurgeRows(ungroupedSql, queueUtf8, maxAttempts, maxSeq, limit);
        if (!HasAnyLaneJob(queueUtf8)) { return ungrouped; }
        var grouped = QueryPurgeRows(groupedSql, queueUtf8, maxAttempts, maxSeq, limit);
        if (grouped.Count == 0) { return ungrouped; }
        if (ungrouped.Count == 0) { return grouped; }
        var merged = new List<PurgeRow>(Math.Min(limit, ungrouped.Count + grouped.Count));
        int i = 0, j = 0;
        while (merged.Count < limit && (i < ungrouped.Count || j < grouped.Count))
        {
            if (j >= grouped.Count || (i < ungrouped.Count && CompareDueSeq(ungrouped[i].Due, ungrouped[i].Seq, grouped[j].Due, grouped[j].Seq) <= 0))
            {
                merged.Add(ungrouped[i++]);
            }
            else
            {
                merged.Add(grouped[j++]);
            }
        }
        return merged;
    }

    private List<PurgeRow> QueryPurgeRows(string sql, ReadOnlySpan<byte> queueUtf8, int maxAttempts, long maxSeq, int limit, string? tenant = null)
    {
        Borrow(sql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            BindInt64(stmt, pStmt, 2, _now);
            BindInt64(stmt, pStmt, 3, maxAttempts);
            BindInt64(stmt, pStmt, 4, maxSeq);
            BindInt64(stmt, pStmt, 5, limit);
            if (tenant is not null) { BindText(stmt, pStmt, 6, tenant); }
            List<PurgeRow> rows = [];
            while (true)
            {
                var rc = StepStmt(stmt, pStmt);
                if (rc == raw.SQLITE_DONE) { break; }
                if (rc != raw.SQLITE_ROW) { ThrowSqliteError(rc); }
                rows.Add(new PurgeRow(ColInt64(stmt, pStmt, 0), ColString(stmt, pStmt, 1), ColInt64(stmt, pStmt, 2), ColInt64(stmt, pStmt, 3) != 0, ColInt64(stmt, pStmt, 4) != 0));
            }
            var resetRc = Reset(stmt, pStmt);
            if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
            healthy = wasReset = true;
            return rows;
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private QueueStatsSample? TryGetFastStatsSample(string queue, ReadOnlySpan<byte> queueUtf8, in QueueMeta meta)
    {
        if (HasAnyLaneJob(queueUtf8)) { return null; }
        var unleased = Math.Max(0L, meta.Jobs - meta.Dead - meta.Leased);
        long inFlight = 0, expiredLeases = 0, implicitDead = 0;
        long? minExpiredDue = null, minInFlightDue = null;
        if (meta.Leased > 0)
        {
            Borrow(ReadSql(LeasedSummarySql), out var leasedLease);
            var healthy = false;
            var wasReset = false;
            try
            {
                var stmt = leasedLease.Stmt!;
                var pStmt = leasedLease.StmtPtr;
                BindUtf8Static(stmt, pStmt, 1, queueUtf8);
                while (true)
                {
                    var rc = StepStmt(stmt, pStmt);
                    if (rc == raw.SQLITE_DONE) { break; }
                    if (rc != raw.SQLITE_ROW) { ThrowSqliteError(rc); }
                    var due = ColInt64(stmt, pStmt, 0);
                    var attempt = (int)ColInt64(stmt, pStmt, 1);
                    if (due > _now)
                    {
                        inFlight++;
                        if (minInFlightDue is null || due < minInFlightDue.Value) { minInFlightDue = due; }
                    }
                    else if (attempt >= (ColType(stmt, pStmt, 2) == raw.SQLITE_NULL ? meta.Attempts : ColInt64(stmt, pStmt, 2)))
                    {
                        implicitDead++;
                    }
                    else
                    {
                        expiredLeases++;
                        if (minExpiredDue is null || due < minExpiredDue.Value) { minExpiredDue = due; }
                    }
                }
                var resetRc = Reset(stmt, pStmt);
                if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
                healthy = wasReset = true;
            }
            finally { leasedLease.Return(healthy, alreadyReset: wasReset); }
        }

        if (implicitDead > 0) { return null; }

        long readyUnleased = 0, delayed = 0;
        long? oldestReadyDue = minExpiredDue, minFutureDue = minInFlightDue;
        var minDead0 = unleased > 0 ? ReadScalarLong(NextDueUngroupedSql, queueUtf8, bindNow: false) : null;
        var maxDead0 = minDead0 is not null ? ReadScalarLong(MaxDueUngroupedSql, queueUtf8, bindNow: false) : null;
        if (minDead0 is not null && maxDead0 is not null)
        {
            if (minDead0.Value > _now)
            {
                readyUnleased = 0;
                delayed = unleased;
                if (minFutureDue is null || minDead0.Value < minFutureDue.Value) { minFutureDue = minDead0.Value; }
            }
            else if (maxDead0.Value <= _now)
            {
                delayed = 0;
                readyUnleased = unleased;
                if (oldestReadyDue is null || minDead0.Value < oldestReadyDue.Value) { oldestReadyDue = minDead0.Value; }
            }
            else
            {
                var futureAll = ReadScalarLong(CountFutureUngroupedSql, queueUtf8, bindNow: true) ?? 0L;
                delayed = Math.Max(0L, futureAll - inFlight);
                readyUnleased = Math.Max(0L, unleased - delayed);
                if (readyUnleased > 0 && (oldestReadyDue is null || minDead0.Value < oldestReadyDue.Value)) { oldestReadyDue = minDead0.Value; }
                var nextFuture = ReadScalarLong(NextFutureDueUngroupedSql, queueUtf8, bindNow: true);
                if (nextFuture is { } nf && (minFutureDue is null || nf < minFutureDue.Value)) { minFutureDue = nf; }
            }
        }

        var stats = new QueueStats(
            queue,
            readyUnleased + expiredLeases,
            delayed,
            inFlight,
            meta.Dead + implicitDead,
            expiredLeases,
            oldestReadyDue is { } ord ? At(ord) : null,
            minExpiredDue is { } med ? At(med) : null,
            null,
            meta.Attempts,
            meta.Visibility,
            meta.Enqueued,
            meta.Acknowledged);
        return new QueueStatsSample(WithOptions(stats, meta.Options ?? QueueOptions.Default), minFutureDue ?? 0L);
    }

    private void ReplayTakenRow(string sql, ReadOnlySpan<byte> queueUtf8, string? id, long seq, long due)
    {
        string rQueue, rId;
        byte[] rBody;
        var rBodyIsBlob = false;
        long rCreated;
        string? rLane, rError, traceparent = null, key = null;
        var priority = 0L;
        var tenant = string.Empty;
        int? attemptLimit = null;
        var found = false;
        Borrow(sql, out var takeLease);
        var takeHealthy = false;
        var takeReset = false;
        Span<byte> idBuf = stackalloc byte[64];
        try
        {
            var stmt = takeLease.Stmt!;
            var pStmt = takeLease.StmtPtr;
            if (id is not null)
            {
                BindUtf8Static(stmt, pStmt, 1, queueUtf8);
                if (TryEncodeAscii(id, idBuf, out var idUtf8)) { BindUtf8Static(stmt, pStmt, 2, idUtf8); } else { BindText(stmt, pStmt, 2, id); }
            }
            else
            {
                BindInt64(stmt, pStmt, 1, seq);
            }
            rQueue = string.Empty;
            rId = string.Empty;
            rBody = [];
            rCreated = 0;
            rLane = null;
            rError = null;
            var rc = StepStmt(stmt, pStmt);
            if (rc == raw.SQLITE_ROW)
            {
                found = true;
                rQueue = ColString(stmt, pStmt, 0);
                rId = ColString(stmt, pStmt, 1);
                rBodyIsBlob = ColType(stmt, pStmt, 2) == raw.SQLITE_BLOB;
                rBody = (rBodyIsBlob ? (pStmt != 0 ? NativeSqlite.ColumnBlobSpan(pStmt, 2) : raw.sqlite3_column_blob(stmt, 2)) : ColTextSpan(stmt, pStmt, 2)).ToArray();
                rCreated = ColInt64(stmt, pStmt, 3);
                rLane = ColType(stmt, pStmt, 4) == raw.SQLITE_NULL ? null : ColString(stmt, pStmt, 4);
                rError = ColType(stmt, pStmt, 5) == raw.SQLITE_NULL ? null : ColString(stmt, pStmt, 5);
                tenant = ColString(stmt, pStmt, 6);
                if (ColType(stmt, pStmt, 7) != raw.SQLITE_NULL) { attemptLimit = (int)ColInt64(stmt, pStmt, 7); }
                traceparent = OptionalText(stmt, pStmt, 8);
                key = OptionalText(stmt, pStmt, 9);
                priority = ColInt64(stmt, pStmt, 10);
                var doneRc = StepStmt(stmt, pStmt);
                if (doneRc != raw.SQLITE_DONE) { ThrowSqliteError(doneRc); }
            }
            else if (rc != raw.SQLITE_DONE) { ThrowSqliteError(rc); }
            var resetRc = Reset(stmt, pStmt);
            if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
            takeHealthy = takeReset = true;
        }
        finally { takeLease.Return(takeHealthy, alreadyReset: takeReset); }

        if (!found) { return; }
        Borrow(ReplayReinsertSql, out var insLease);
        var insHealthy = false;
        var insReset = false;
        try
        {
            var stmt = insLease.Stmt!;
            var pStmt = insLease.StmtPtr;
            BindText(stmt, pStmt, 1, rQueue);
            BindText(stmt, pStmt, 2, rId);
            if (rBodyIsBlob) { BindBlob(stmt, pStmt, 3, rBody); } else { BindUtf8(stmt, pStmt, 3, rBody); }
            BindInt64(stmt, pStmt, 4, rCreated);
            BindInt64(stmt, pStmt, 5, due);
            if (rLane is not null) { BindText(stmt, pStmt, 6, rLane); } else { BindNull(stmt, pStmt, 6); }
            if (rError is not null) { BindText(stmt, pStmt, 7, rError); } else { BindNull(stmt, pStmt, 7); }
            BindText(stmt, pStmt, 8, tenant);
            if (attemptLimit is { } limit) { BindInt64(stmt, pStmt, 9, limit); } else { BindNull(stmt, pStmt, 9); }
            BindOptional(stmt, pStmt, 10, traceparent);
            BindOptional(stmt, pStmt, 11, key);
            BindInt64(stmt, pStmt, 12, priority);
            StepDoneAndReset(stmt, pStmt, ref insHealthy, ref insReset);
        }
        finally { insLease.Return(insHealthy, alreadyReset: insReset); }
    }

    private QueueOutcome BrowseSplitByLane(string queue, string state, ReadOnlySpan<byte> queueUtf8, int maxAttempts, int limit, bool hasCursor, long cursorDue, long cursorSeq, string ungroupedSql, string groupedSql)
    {
        var ungrouped = QueryBrowseRows(ungroupedSql, queueUtf8, maxAttempts, limit + 1, hasCursor, cursorDue, cursorSeq);
        List<(long Due, long Seq, QueueMessageInfo Info)> combined;
        if (HasAnyLaneJob(queueUtf8))
        {
            var grouped = QueryBrowseRows(groupedSql, queueUtf8, maxAttempts, limit + 1, hasCursor, cursorDue, cursorSeq);
            if (grouped.Count == 0) { combined = ungrouped; }
            else if (ungrouped.Count == 0) { combined = grouped; }
            else
            {
                combined = new List<(long Due, long Seq, QueueMessageInfo Info)>(Math.Min(limit + 1, ungrouped.Count + grouped.Count));
                int i = 0, j = 0;
                while (combined.Count < limit + 1 && (i < ungrouped.Count || j < grouped.Count))
                {
                    if (j >= grouped.Count || (i < ungrouped.Count && CompareDueSeq(ungrouped[i].Due, ungrouped[i].Seq, grouped[j].Due, grouped[j].Seq) <= 0))
                    {
                        combined.Add(ungrouped[i++]);
                    }
                    else
                    {
                        combined.Add(grouped[j++]);
                    }
                }
            }
        }
        else
        {
            combined = ungrouped;
        }
        var hasMore = combined.Count > limit;
        var count = hasMore ? limit : combined.Count;
        var messages = new List<QueueMessageInfo>(count);
        for (var i = 0; i < count; i++) { messages.Add(combined[i].Info); }
        var nextCursor = hasMore ? EncodeMessageCursor(queue, state, combined[count - 1].Due, combined[count - 1].Seq) : null;
        return new QueueMessagesPage(messages, nextCursor);
    }

    private List<(long Due, long Seq, QueueMessageInfo Info)> QueryBrowseRows(string sql, ReadOnlySpan<byte> queueUtf8, int maxAttempts, int fetchLimit, bool hasCursor, long cursorDue, long cursorSeq)
    {
        Borrow(ReadSql(sql), out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            BindInt64(stmt, pStmt, 2, _now);
            BindInt64(stmt, pStmt, 3, maxAttempts);
            BindInt64(stmt, pStmt, 4, fetchLimit);
            if (hasCursor)
            {
                BindInt64(stmt, pStmt, 5, cursorDue);
                BindInt64(stmt, pStmt, 6, cursorSeq);
            }
            List<(long Due, long Seq, QueueMessageInfo Info)> rows = new(Math.Min(fetchLimit, 64));
            while (true)
            {
                var rc = StepStmt(stmt, pStmt);
                if (rc == raw.SQLITE_DONE) { break; }
                if (rc != raw.SQLITE_ROW) { ThrowSqliteError(rc); }
                rows.Add((ColInt64(stmt, pStmt, 6), ColInt64(stmt, pStmt, 0), ReadMessageInfo(stmt, pStmt, maxAttempts)));
            }
            var resetRc = Reset(stmt, pStmt);
            if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
            healthy = wasReset = true;
            return rows;
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    internal QueueStatsSampleOutcome GetStatsSample(string queue)
    {
        if (!ValidName(queue)) { return Invalid("Use a queue name of 1–96 letters, digits, underscores, colons or hyphens."); }
        var ownsTransaction = raw.sqlite3_get_autocommit(_db) != 0;
        if (ownsTransaction && !DocumentEngine.TryBeginDeferredRaw(_db, _rawState, out var failure)) { return failure; }
        try { return ReadStatsSample(queue); }
        finally { if (ownsTransaction) { SqliteRaw.RollbackQuietlyRaw(_db, _rawState); } }
    }

    private QueueStatsSampleOutcome ReadStatsSample(string queue)
    {
        if (!HasSchemaReadOnly() || !HasMetaDeletedColumnReadOnly() || !HasMetaCountsColumnsReadOnly()) { return QueueNotFound(queue); }
        Span<byte> queueBuf = stackalloc byte[96];
        var queueUtf8 = EncodeAscii(queue, queueBuf);
        var meta = LoadMeta(queueUtf8);
        if (meta.Version == 0 || meta.Deleted) { return QueueNotFound(queue); }
        if (TryGetFastStatsSample(queue, queueUtf8, in meta) is { } fastSample)
        {
            return fastSample;
        }
        Borrow(ReadSql(StatsOneSql), out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindInt64(stmt, pStmt, 1, _now);
            BindUtf8Static(stmt, pStmt, 2, queueUtf8);
            var rc = StepStmt(stmt, pStmt);
            if (rc == raw.SQLITE_DONE)
            {
                var doneReset = Reset(stmt, pStmt);
                if (doneReset != raw.SQLITE_OK) { ThrowSqliteError(doneReset); }
                healthy = wasReset = true;
                return QueueNotFound(queue);
            }
            if (rc != raw.SQLITE_ROW) { ThrowSqliteError(rc); }
            var stats = ReadStatsRow(stmt, pStmt);
            var nextTransitionMs = ColType(stmt, pStmt, 12) == raw.SQLITE_NULL ? 0L : ColInt64(stmt, pStmt, 12);
            var resetRc = Reset(stmt, pStmt);
            if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
            healthy = wasReset = true;
            return new QueueStatsSample(WithOptions(stats, meta.Options ?? QueueOptions.Default), nextTransitionMs);
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }
}
