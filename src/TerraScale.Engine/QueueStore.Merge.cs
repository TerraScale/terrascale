using System.Runtime.InteropServices;
using System.Text.Json;
using SQLitePCL;

namespace TerraScale.Engine;

internal readonly partial struct QueueStore
{
    private const string MergeSchemaSql = """
        CREATE TABLE IF NOT EXISTS _ts_queue_origins (
            name TEXT PRIMARY KEY,
            origin TEXT NOT NULL,
            last_hlc INTEGER NOT NULL,
            config_hlc INTEGER NOT NULL,
            config_origin TEXT NOT NULL,
            delete_hlc INTEGER NOT NULL,
            delete_origin TEXT NOT NULL,
            forked INTEGER NOT NULL
        ) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS _ts_job_tombstones (
            queue TEXT NOT NULL,
            id TEXT NOT NULL,
            hlc INTEGER NOT NULL,
            origin TEXT NOT NULL,
            ts INTEGER NOT NULL,
            PRIMARY KEY(queue, id)
        ) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS _ts_job_tombstones_ts ON _ts_job_tombstones(ts);
        CREATE TABLE IF NOT EXISTS _ts_queue_copied (
            queue TEXT NOT NULL,
            origin TEXT NOT NULL,
            version INTEGER NOT NULL,
            hlc INTEGER NOT NULL,
            PRIMARY KEY(queue, origin)
        ) WITHOUT ROWID;
        """;

    private const string CheckOriginTableSql = "SELECT 1 FROM sqlite_schema WHERE name='_ts_queue_origins' AND type='table'";
    private const string IsCopiedSql = "SELECT 1 FROM _ts_queue_copied WHERE queue=?1 AND origin=?2 AND version>=?3 AND hlc>=?4";
    private const string IsTidiedSql = "SELECT 1 FROM _ts_superseded_bookmarks WHERE origin_node=?2 AND hlc=?4";
    private const string IsOlderSql = $"""
        SELECT 1 FROM _ts_origin_watermarks WHERE origin_node=?2 AND max_hlc>=?4
            AND ?4 < COALESCE((SELECT CAST(value AS INTEGER) FROM _ts_meta WHERE key='{DocumentEngine.BookmarksPrunedBelowMetaKey}'),0)
        """;
    private const string LoadOriginSql = "SELECT origin,last_hlc,config_hlc,config_origin,delete_hlc,delete_origin,forked,last_version FROM _ts_queue_origins WHERE name=?1";
    private const string UpsertOriginSql = "INSERT OR REPLACE INTO _ts_queue_origins(name,origin,last_hlc,config_hlc,config_origin,delete_hlc,delete_origin,forked,last_version) VALUES(?1,?2,?3,?4,?5,?6,?7,?8,?9)";
    private const string HasTombstoneSql = "SELECT 1 FROM _ts_job_tombstones WHERE queue=?1 AND id=?2 AND (hlc>?3 OR (hlc=?3 AND origin>=?4))";
    private const string UpsertTombstoneSql = "INSERT OR REPLACE INTO _ts_job_tombstones(queue,id,hlc,origin,ts) VALUES(?1,?2,?3,?4,?5)";
    private const string PruneTombstonesSql = "DELETE FROM _ts_job_tombstones WHERE (queue,id) IN (SELECT queue,id FROM _ts_job_tombstones WHERE ts<=?1 LIMIT 1000)";
    private const string InsertJobIgnoreSql = $"INSERT OR IGNORE INTO _ts_jobs({JobInsertColumns}) VALUES(?1,?2,?3,?4,?5,?6,0,NULL,0)";
    private const string UpsertKeyIgnoreSql = "INSERT OR IGNORE INTO _ts_job_keys(queue,token,id,expires) VALUES(?1,?2,?3,?4)";
    private const string LoadJobStateSql = "SELECT seq,due,attempt,lease,dead FROM _ts_jobs WHERE queue=?1 AND id=?2";
    private const string MergeRetrySql = "UPDATE _ts_jobs SET attempt=?2,last_error=COALESCE(?3,last_error) WHERE seq=?1";
    private const string MergeRetryFullSql = "UPDATE _ts_jobs SET due=?2,attempt=?3,lease=NULL,dead=0,last_error=COALESCE(?4,last_error),dead_reason=NULL WHERE seq=?1";
    private const string MergeLeaseSql = "UPDATE _ts_jobs SET due=?2,attempt=?3,lease=?4,dead=0 WHERE seq=?1";
    private const string MergeDeadSql = "UPDATE _ts_jobs SET due=?2,attempt=?3,lease=NULL,dead=1,last_error=COALESCE(?4,last_error),dead_reason=?5 WHERE seq=?1";
    private const string CountQueueJobsSql = "SELECT COUNT(*),COALESCE(SUM(dead),0),COALESCE(SUM(dead=0 AND lease IS NOT NULL),0) FROM _ts_jobs WHERE queue=?1";
    private const long TombstoneRetentionMs = 7L * 86_400_000L;

    internal readonly record struct QueueOriginState(
        string Origin,
        long LastHlc,
        long ConfigHlc,
        string ConfigOrigin,
        long DeleteHlc,
        string DeleteOrigin,
        bool Forked,
        long LastVersion);

    internal readonly record struct QueueMetaRef(
        long Version,
        int Attempts,
        int Visibility,
        long Enqueued,
        long Acknowledged,
        bool Deleted);

    private static int CompareOrder(long hlcA, string originA, long hlcB, string originB)
    {
        var cmp = hlcA.CompareTo(hlcB);
        return cmp != 0 ? cmp : string.CompareOrdinal(originA, originB);
    }

    internal QueueOriginState LoadOriginState(string name)
    {
        if (!CheckSchemaQuery(CheckOriginTableSql))
        {
            return new QueueOriginState(string.Empty, 0, 0, string.Empty, 0, string.Empty, false, 0);
        }

        Span<byte> queueBuf = stackalloc byte[96];
        var queueUtf8 = EncodeAscii(name, queueBuf);
        return LoadOriginStateCore(queueUtf8);
    }

    internal void EnsureMergeSchema()
    {
        if (CheckSchemaQuery(CheckLinesTableSql))
        {
            return;
        }

        Run(MergeSchemaSql);
        if (!CheckSchemaQuery(CheckLastVersionSql))
        {
            Run(AddLastVersionSql);
        }

        Run(LinesSchemaSql);
    }

    private void Run(string sql)
    {
        var rc = raw.sqlite3_exec(_db, sql);
        if (rc != raw.SQLITE_OK) { ThrowSqliteError(rc); }
    }

    private QueueOriginState LoadOriginStateCore(ReadOnlySpan<byte> queueUtf8)
    {
        Borrow(LoadOriginSql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            var rc = StepStmt(stmt, pStmt);
            if (rc != raw.SQLITE_ROW && rc != raw.SQLITE_DONE) { ThrowSqliteError(rc); }
            var state = rc == raw.SQLITE_ROW
                ? new QueueOriginState(
                    ColString(stmt, pStmt, 0),
                    ColInt64(stmt, pStmt, 1),
                    ColInt64(stmt, pStmt, 2),
                    ColString(stmt, pStmt, 3),
                    ColInt64(stmt, pStmt, 4),
                    ColString(stmt, pStmt, 5),
                    ColInt64(stmt, pStmt, 6) != 0,
                    ColInt64(stmt, pStmt, 7))
                : new QueueOriginState(string.Empty, 0, 0, string.Empty, 0, string.Empty, false, 0);
            var resetRc = Reset(stmt, pStmt);
            if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
            healthy = wasReset = true;
            return state;
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private void SaveOriginState(ReadOnlySpan<byte> queueUtf8, in QueueOriginState state)
    {
        Borrow(UpsertOriginSql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            BindText(stmt, pStmt, 2, state.Origin);
            BindInt64(stmt, pStmt, 3, state.LastHlc);
            BindInt64(stmt, pStmt, 4, state.ConfigHlc);
            BindText(stmt, pStmt, 5, state.ConfigOrigin);
            BindInt64(stmt, pStmt, 6, state.DeleteHlc);
            BindText(stmt, pStmt, 7, state.DeleteOrigin);
            BindInt64(stmt, pStmt, 8, state.Forked ? 1L : 0L);
            BindInt64(stmt, pStmt, 9, state.LastVersion);
            StepDoneAndReset(stmt, pStmt, ref healthy, ref wasReset);
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    internal void ApplySequentialTracked(Delta delta, long hlc, string origin, string nodeId, long priorVersion, in QueueOriginState priorOrigin)
    {
        EnsureMergeSchema();
        var absent = new List<string>();
        Apply(delta, absent);
        Span<byte> queueBuf = stackalloc byte[96];
        var queueUtf8 = EncodeAscii(delta.Settings.Name, queueBuf);
        foreach (var id in absent)
        {
            RecordTombstone(queueUtf8, id, hlc, origin, delta.Timestamp);
        }

        if (absent.Count > 0)
        {
            PruneOldTombstones(delta.Timestamp);
        }

        var isConfigure = delta.Changes.Count == 0 && !delta.Settings.Deleted;
        var configHlc = isConfigure ? hlc : priorOrigin.ConfigHlc;
        var configOrigin = isConfigure ? origin : priorOrigin.ConfigOrigin;
        var deleteHlc = delta.Settings.Deleted ? hlc : priorOrigin.DeleteHlc;
        var deleteOrigin = delta.Settings.Deleted ? origin : priorOrigin.DeleteOrigin;
        var nextOrigin = new QueueOriginState(origin, Math.Max(priorOrigin.LastHlc, hlc), configHlc, configOrigin, deleteHlc, deleteOrigin, Forked: false,
            TrackLine(delta.Settings.Name, in priorOrigin, priorVersion, delta.Settings.Version, origin, nodeId, hlc, advance: true));
        SaveOriginState(queueUtf8, in nextOrigin);
    }

    internal void ApplyMerge(Delta delta, in QueueMetaRef priorRef, long hlc, string origin, string nodeId, in QueueOriginState priorOrigin, bool advanceVersion, bool markForked)
    {
        EnsureMergeSchema();
        var s = delta.Settings;
        Span<byte> queueBuf = stackalloc byte[96];
        var queueUtf8 = EncodeAscii(s.Name, queueBuf);
        var isConfigure = delta.Changes.Count == 0 && !s.Deleted;
        var isDelete = s.Deleted;
        var configHlc = priorOrigin.ConfigHlc;
        var configOrigin = priorOrigin.ConfigOrigin;
        var deleteHlc = priorOrigin.DeleteHlc;
        var deleteOrigin = priorOrigin.DeleteOrigin;
        var attempts = priorRef.Attempts;
        var visibility = priorRef.Visibility;
        var deleted = priorRef.Deleted;
        var isNewerOwner = advanceVersion && (priorOrigin.LastHlc == 0 || CompareOrder(hlc, origin, priorOrigin.LastHlc, priorOrigin.Origin) > 0);
        long inserted = 0;
        long removed = 0;
        long ackedRemoved = 0;
        var hasAnyToken = false;
        var hasAnyAckFlag = false;
        var changes = delta.Changes;
        QueueOptions? newConfig = null;

        if (isConfigure && CompareOrder(hlc, origin, configHlc, configOrigin) >= 0)
        {
            attempts = s.Attempts;
            visibility = s.Visibility;
            configHlc = hlc;
            configOrigin = origin;
            newConfig = s.Config;
            if (deleted && CompareOrder(hlc, origin, deleteHlc, deleteOrigin) > 0)
            {
                deleted = false;
            }
        }

        for (var i = 0; i < changes.Count; i++)
        {
            var item = changes[i];
            if (item.Remove)
            {
                if (item.Ack) { hasAnyAckFlag = true; }
                if (DeleteJobIfPresent(queueUtf8, item.Id))
                {
                    removed++;
                    if (item.Ack) { ackedRemoved++; }
                }
                RecordTombstone(queueUtf8, item.Id, hlc, origin, delta.Timestamp);
            }
            else if (item.Insert)
            {
                if (CompareOrder(deleteHlc, deleteOrigin, hlc, origin) > 0 || HasTombstone(queueUtf8, item.Id, hlc, origin))
                {
                    continue;
                }
                if (deleted)
                {
                    deleted = false;
                }
                if (InsertJobIgnore(queueUtf8, delta.Timestamp, item))
                {
                    inserted++;
                    ApplyJobExtras(in this, queueUtf8, item);
                }
                if (item.Token is not null)
                {
                    hasAnyToken = true;
                    InsertKeyIgnore(queueUtf8, item.Token, item.Id, item.KeyExpires ?? delta.Timestamp + DedupWindowMs);
                }
            }
            else
            {
                MergeJobUpdate(queueUtf8, item, delta.Timestamp, isNewerOwner);
            }
        }

        var nextEnqueued = priorRef.Enqueued + inserted;
        var nextAcked = priorRef.Acknowledged + ackedRemoved;
        if (!markForked && !priorOrigin.Forked && isNewerOwner)
        {
            if (s.Enqueued > nextEnqueued) { nextEnqueued = s.Enqueued; }
            if (!hasAnyAckFlag && s.Acknowledged > nextAcked) { nextAcked = s.Acknowledged; }
        }

        if (isDelete)
        {
            if (CompareOrder(hlc, origin, deleteHlc, deleteOrigin) >= 0)
            {
                deleteHlc = hlc;
                deleteOrigin = origin;
            }
            if (!HasAnyJob(queueUtf8))
            {
                deleted = true;
                attempts = 5;
                visibility = 30;
                nextEnqueued = 0;
                nextAcked = 0;
                ClearOptions(queueUtf8);
                DeleteKeysForQueue(queueUtf8);
            }
            else
            {
                deleted = false;
                nextEnqueued = Math.Max(0, nextEnqueued - removed);
            }
        }

        var (jobs, dead, leased) = deleted ? (0L, 0L, 0L) : CountQueueJobs(queueUtf8);
        var nextVersion = advanceVersion ? Math.Max(priorRef.Version, s.Version) : priorRef.Version;
        if (nextVersion == 0) { nextVersion = Math.Max(1, s.Version); }
        var nextMeta = new QueueMeta(nextVersion, attempts, visibility, nextEnqueued, nextAcked, deleted, jobs, dead, leased);
        UpsertQueueMeta(queueUtf8, in nextMeta);
        if (newConfig is not null && !deleted) { SaveOptions(queueUtf8, newConfig); }

        var nextOrigin = new QueueOriginState(
            advanceVersion ? origin : priorOrigin.Origin,
            Math.Max(priorOrigin.LastHlc, hlc),
            configHlc,
            configOrigin,
            deleteHlc,
            deleteOrigin,
            priorOrigin.Forked || markForked,
            TrackLine(s.Name, in priorOrigin, priorRef.Version, s.Version, origin, nodeId, hlc, advanceVersion));
        SaveOriginState(queueUtf8, in nextOrigin);
        ApplyDedupKeys(queueUtf8, delta.DedupKeys, delta.Timestamp);
        if (removed > 0) { PruneOldTombstones(delta.Timestamp); }
        MaybePruneKeys(delta.Timestamp, hasAnyToken);
    }

    private (long Jobs, long Dead, long Leased) CountQueueJobs(ReadOnlySpan<byte> queueUtf8)
    {
        Borrow(CountQueueJobsSql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            var rc = StepStmt(stmt, pStmt);
            if (rc != raw.SQLITE_ROW) { ThrowSqliteError(rc == raw.SQLITE_DONE ? raw.SQLITE_ERROR : rc); }
            var counts = (ColInt64(stmt, pStmt, 0), ColInt64(stmt, pStmt, 1), ColInt64(stmt, pStmt, 2));
            var resetRc = Reset(stmt, pStmt);
            if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
            healthy = wasReset = true;
            return counts;
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private bool HasTombstone(ReadOnlySpan<byte> queueUtf8, string id, long hlc, string origin)
    {
        Borrow(HasTombstoneSql, out var lease);
        var healthy = false;
        var wasReset = false;
        Span<byte> idBuf = stackalloc byte[64];
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            if (TryEncodeAscii(id, idBuf, out var idUtf8)) { BindUtf8Static(stmt, pStmt, 2, idUtf8); } else { BindText(stmt, pStmt, 2, id); }
            BindInt64(stmt, pStmt, 3, hlc);
            BindText(stmt, pStmt, 4, origin);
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

    private void RecordTombstone(ReadOnlySpan<byte> queueUtf8, string id, long hlc, string origin, long timestamp)
    {
        Borrow(UpsertTombstoneSql, out var lease);
        var healthy = false;
        var wasReset = false;
        Span<byte> idBuf = stackalloc byte[64];
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            if (TryEncodeAscii(id, idBuf, out var idUtf8)) { BindUtf8Static(stmt, pStmt, 2, idUtf8); } else { BindText(stmt, pStmt, 2, id); }
            BindInt64(stmt, pStmt, 3, hlc);
            BindText(stmt, pStmt, 4, origin);
            BindInt64(stmt, pStmt, 5, timestamp);
            StepDoneAndReset(stmt, pStmt, ref healthy, ref wasReset);
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private void PruneOldTombstones(long timestamp)
    {
        Borrow(PruneTombstonesSql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            BindInt64(lease.Stmt!, lease.StmtPtr, 1, timestamp - TombstoneRetentionMs);
            StepDoneAndReset(lease.Stmt!, lease.StmtPtr, ref healthy, ref wasReset);
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private bool DeleteJobIfPresent(ReadOnlySpan<byte> queueUtf8, string id)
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
            if (TryEncodeAscii(id, idBuf, out var idUtf8)) { BindUtf8Static(stmt, pStmt, 2, idUtf8); } else { BindText(stmt, pStmt, 2, id); }
            StepDoneAndReset(stmt, pStmt, ref healthy, ref wasReset);
            return raw.sqlite3_changes(_db) > 0;
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private static void ApplyJobExtras(in QueueStore store, ReadOnlySpan<byte> queueUtf8, Change item)
    {
        store.SetLabels(queueUtf8, item.Id, item.Tenant, item.AttemptLimit, item.Traceparent, item.GuestKey);
        store.SetExtras(queueUtf8, item.Id, item.Priority, item.Expires);
    }

    private bool InsertJobIgnore(ReadOnlySpan<byte> queueUtf8, long timestamp, Change item)
    {
        Borrow(InsertJobIgnoreSql, out var lease);
        var healthy = false;
        var wasReset = false;
        Span<byte> idBuf = stackalloc byte[64];
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            if (TryEncodeAscii(item.Id, idBuf, out var idUtf8)) { BindUtf8Static(stmt, pStmt, 2, idUtf8); } else { BindText(stmt, pStmt, 2, item.Id); }
            var bodyUtf8 = item.Body is { ValueKind: not JsonValueKind.Undefined } b ? JsonMarshal.GetRawUtf8Value(b) : "null"u8;
            BindBody(stmt, pStmt, 3, queueUtf8, bodyUtf8);
            BindInt64(stmt, pStmt, 4, item.Created ?? timestamp);
            BindInt64(stmt, pStmt, 5, item.Due);
            if (item.Lane is not null) { BindText(stmt, pStmt, 6, item.Lane); } else { BindNull(stmt, pStmt, 6); }
            StepDoneAndReset(stmt, pStmt, ref healthy, ref wasReset);
            var changed = raw.sqlite3_changes(_db) > 0;
            if (bodyUtf8.Length > ClearBindingsThresholdBytes) { BindNull(stmt, pStmt, 3); }
            return changed;
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private void InsertKeyIgnore(ReadOnlySpan<byte> queueUtf8, string token, string id, long expires)
    {
        Borrow(UpsertKeyIgnoreSql, out var lease);
        var healthy = false;
        var wasReset = false;
        Span<byte> idBuf = stackalloc byte[64];
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            BindText(stmt, pStmt, 2, token);
            if (TryEncodeAscii(id, idBuf, out var idUtf8)) { BindUtf8Static(stmt, pStmt, 3, idUtf8); } else { BindText(stmt, pStmt, 3, id); }
            BindInt64(stmt, pStmt, 4, expires);
            StepDoneAndReset(stmt, pStmt, ref healthy, ref wasReset);
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private void MergeJobUpdate(ReadOnlySpan<byte> queueUtf8, Change item, long timestamp, bool isNewerOwner)
    {
        long seq;
        long due;
        int attempt;
        bool hasLease;
        bool dead;
        Borrow(LoadJobStateSql, out var lease);
        var healthy = false;
        var wasReset = false;
        Span<byte> idBuf = stackalloc byte[64];
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            if (TryEncodeAscii(item.Id, idBuf, out var idUtf8)) { BindUtf8Static(stmt, pStmt, 2, idUtf8); } else { BindText(stmt, pStmt, 2, item.Id); }
            var rc = StepStmt(stmt, pStmt);
            if (rc == raw.SQLITE_DONE)
            {
                var doneReset = Reset(stmt, pStmt);
                if (doneReset != raw.SQLITE_OK) { ThrowSqliteError(doneReset); }
                healthy = wasReset = true;
                return;
            }
            if (rc != raw.SQLITE_ROW) { ThrowSqliteError(rc); }
            seq = ColInt64(stmt, pStmt, 0);
            due = ColInt64(stmt, pStmt, 1);
            attempt = (int)ColInt64(stmt, pStmt, 2);
            hasLease = ColType(stmt, pStmt, 3) != raw.SQLITE_NULL;
            dead = ColInt64(stmt, pStmt, 4) != 0;
            var resetRc = Reset(stmt, pStmt);
            if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
            healthy = wasReset = true;
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }

        if (item.Released)
        {
            if (isNewerOwner) { UpdateMergedRetryFull(seq, item.Due, item.Attempt, TruncateError(item.Error)); }
            return;
        }

        if (item.Attempt == 0 && item.Lease is null && !item.Dead)
        {
            if (dead || isNewerOwner) { ReplaySingleJobBySeq(seq, item.Due); }
            return;
        }

        if (item.Lease is not null)
        {
            if (isNewerOwner) { UpdateMergedLease(seq, item.Due, item.Attempt, item.Lease); }
            return;
        }

        if (hasLease && due > timestamp && !isNewerOwner)
        {
            return;
        }

        if (item.Dead)
        {
            if (!dead)
            {
                UpdateMergedDead(seq, item.Due, Math.Max(attempt, item.Attempt), TruncateError(item.Error), item.DeadReason ?? DeadReasonMaxAttempts);
            }
            return;
        }

        if (isNewerOwner)
        {
            UpdateMergedRetryFull(seq, item.Due, Math.Max(attempt, item.Attempt), TruncateError(item.Error));
        }
        else if (!dead && item.Attempt > attempt)
        {
            UpdateMergedRetry(seq, item.Attempt, TruncateError(item.Error));
        }
    }

    private void UpdateMergedLease(long seq, long due, int attempt, string leaseToken)
    {
        Borrow(MergeLeaseSql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindInt64(stmt, pStmt, 1, seq);
            BindInt64(stmt, pStmt, 2, due);
            BindInt64(stmt, pStmt, 3, attempt);
            BindText(stmt, pStmt, 4, leaseToken);
            StepDoneAndReset(stmt, pStmt, ref healthy, ref wasReset);
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private void UpdateMergedDead(long seq, long due, int attempt, string? error, string deadReason)
    {
        Borrow(MergeDeadSql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindInt64(stmt, pStmt, 1, seq);
            BindInt64(stmt, pStmt, 2, due);
            BindInt64(stmt, pStmt, 3, attempt);
            if (error is not null) { BindText(stmt, pStmt, 4, error); } else { BindNull(stmt, pStmt, 4); }
            BindText(stmt, pStmt, 5, deadReason);
            StepDoneAndReset(stmt, pStmt, ref healthy, ref wasReset);
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private void UpdateMergedRetry(long seq, int attempt, string? error)
    {
        Borrow(MergeRetrySql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindInt64(stmt, pStmt, 1, seq);
            BindInt64(stmt, pStmt, 2, attempt);
            if (error is not null) { BindText(stmt, pStmt, 3, error); } else { BindNull(stmt, pStmt, 3); }
            StepDoneAndReset(stmt, pStmt, ref healthy, ref wasReset);
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private void UpdateMergedRetryFull(long seq, long due, int attempt, string? error)
    {
        Borrow(MergeRetryFullSql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindInt64(stmt, pStmt, 1, seq);
            BindInt64(stmt, pStmt, 2, due);
            BindInt64(stmt, pStmt, 3, attempt);
            if (error is not null) { BindText(stmt, pStmt, 4, error); } else { BindNull(stmt, pStmt, 4); }
            StepDoneAndReset(stmt, pStmt, ref healthy, ref wasReset);
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }
}
