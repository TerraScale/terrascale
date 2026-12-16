using System.Security.Cryptography;
using SQLitePCL;
using TerraScale.Engine.Replication;

namespace TerraScale.Engine;

internal readonly partial struct QueueStore
{
    private const int LeaseEntropyBytes = 256;

    private const string ReceiveSelectSql = $"""
        SELECT j.seq,j.id,j.body,j.lane,j.attempt,j.created,j.lease FROM _ts_jobs j
        WHERE j.queue=?1 AND j.dead=0 AND j.due<=?2 AND {Head}
        ORDER BY j.due,j.seq LIMIT ?3
        """;

    private const string ReceiveNextDueSql = $"""
        SELECT j.due FROM _ts_jobs j WHERE j.queue=?1 AND j.dead=0 AND {Head} ORDER BY j.due LIMIT 1
        """;

    private const string NextFutureDueSql = $"""
        SELECT j.due FROM _ts_jobs j WHERE j.queue=?1 AND j.dead=0 AND j.due>?2 AND {Head} ORDER BY j.due LIMIT 1
        """;

    private const string AckDeleteSql = "DELETE FROM _ts_jobs WHERE queue=?1 AND id=?2 AND lease=?3 AND due>?4 AND dead=0 RETURNING 1";
    private const string ExtendUpdateSql = "UPDATE _ts_jobs SET due=?5 WHERE queue=?1 AND id=?2 AND lease=?3 AND due>?4 AND dead=0 RETURNING attempt";
    private const string SettleFindSql = "SELECT seq,attempt FROM _ts_jobs WHERE queue=?1 AND id=?2 AND lease=?3 AND due>?4 AND dead=0";

    private const string DeadSelectSql = """
        SELECT id,body,lane,attempt,created FROM _ts_jobs
        WHERE queue=?1 AND (dead=1 OR (lease IS NOT NULL AND due<=?2 AND attempt>=?3))
        ORDER BY due,seq LIMIT 100
        """;

    private const string ReplayFindSql = """
        SELECT seq FROM _ts_jobs WHERE queue=?1 AND id=?2
            AND (lease IS NOT NULL OR dead=1)
            AND (dead=1 OR (lease IS NOT NULL AND due<=?3 AND attempt>=?4))
        """;

    [ThreadStatic]
    private static byte[]? _leaseEntropy;

    [ThreadStatic]
    private static int _leaseOffset;

    [ThreadStatic]
    private static List<UpdateEntry>? _updateBuffer;

    private readonly record struct UpdateEntry(long Seq, string Id, long Due, int Attempt, string? Lease, bool Dead);

    private static string NewLease()
    {
        var buf = _leaseEntropy;
        var offset = _leaseOffset;
        if (buf is null)
        {
            buf = new byte[LeaseEntropyBytes];
            _leaseEntropy = buf;
            offset = 0;
        }
        if (offset == 0) { RandomNumberGenerator.Fill(buf); }
        var lease = Convert.ToHexStringLower(buf.AsSpan(offset, 16));
        offset += 16;
        _leaseOffset = offset >= LeaseEntropyBytes ? 0 : offset;
        return lease;
    }

    private static List<UpdateEntry> RentUpdateBuffer(int capacity)
    {
        var list = _updateBuffer;
        if (list is not null) { _updateBuffer = null; list.Clear(); return list; }
        return new List<UpdateEntry>(capacity);
    }

    private static void ReturnUpdateBuffer(List<UpdateEntry> list)
    {
        list.Clear();
        _updateBuffer = list;
    }

    private QueueOutcome Receive(ReceiveQueueCommand cmd, List<PendingOp>? pending, out bool mutated)
    {
        mutated = false;
        if (cmd.Limit is < 1 or > 100 || cmd.VisibilitySeconds is < 1 or > 3600) { return Invalid("Use a limit of 1–100 and visibility of 1–3600 seconds."); }
        Span<byte> queueBuf = stackalloc byte[96];
        var queueUtf8 = EncodeAscii(cmd.Queue, queueBuf);
        if (cmd.WaitOnly) { return new QueueReceived([], ReadNextDue(queueUtf8)); }
        var meta = LoadMeta(queueUtf8);
        if (meta.Version == 0) { return new QueueReceived([]); }
        var expires = _now + (cmd.VisibilitySeconds ?? meta.Visibility) * 1000L;
        var expiresAt = At(expires);
        List<QueueDelivery>? messages = null;
        var updates = RentUpdateBuffer(cmd.Limit);
        var bytes = 0L;
        var rounds = 0;

        try
        {
            while (true)
            {
                updates.Clear();
                Borrow(ReceiveSelectSql, out var lease);
                var healthy = false;
                var wasReset = false;
                try
                {
                    var stmt = lease.Stmt!;
                    var pStmt = lease.StmtPtr;
                    BindUtf8Static(stmt, pStmt, 1, queueUtf8);
                    BindInt64(stmt, pStmt, 2, _now);
                    BindInt64(stmt, pStmt, 3, cmd.Limit);
                    while (true)
                    {
                        var rc = StepStmt(stmt, pStmt);
                        if (rc == raw.SQLITE_DONE) { break; }
                        if (rc != raw.SQLITE_ROW) { ThrowSqliteError(rc); }
                        var seq = ColInt64(stmt, pStmt, 0);
                        var id = ColString(stmt, pStmt, 1);
                        var attempt = (int)ColInt64(stmt, pStmt, 4);
                        if (ColType(stmt, pStmt, 6) != raw.SQLITE_NULL && attempt >= meta.Attempts)
                        {
                            updates.Add(new UpdateEntry(seq, id, _now, attempt, null, true));
                            continue;
                        }
                        var bodyUtf8 = ColTextSpan(stmt, pStmt, 2);
                        bytes += bodyUtf8.Length;
                        if (bytes > 4 * 1024 * 1024) { break; }
                        var leaseToken = NewLease();
                        var lane = ColType(stmt, pStmt, 3) == raw.SQLITE_NULL ? null : ColString(stmt, pStmt, 3);
                        var created = ColInt64(stmt, pStmt, 5);
                        updates.Add(new UpdateEntry(seq, id, expires, attempt + 1, leaseToken, false));
                        var body = cmd.RawBodyOnly ? EngineJson.NullElement : ParseBody(bodyUtf8);
                        var rawBody = cmd.RawBodyOnly ? bodyUtf8.ToArray() : null;
                        (messages ??= new List<QueueDelivery>(cmd.Limit)).Add(new QueueDelivery(id, body, lane, attempt + 1, At(created), leaseToken, expiresAt, rawBody));
                    }
                    var resetRc = Reset(stmt, pStmt);
                    if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
                    healthy = wasReset = true;
                }
                finally { lease.Return(healthy, alreadyReset: wasReset); }

                if (updates.Count == 0) { break; }
                BumpQueueNoRet(BumpQueueVersionNoRetSql, queueUtf8);
                meta = meta with { Version = meta.Version + 1 };
                ApplyUpdateBatchBySeq(updates);
                MaybePruneKeys(_now, insertedKeys: false);
                mutated = true;
                rounds++;
                if (pending is not null)
                {
                    pending.Add(new PendingOp(OpLogKinds.Queue, "ts_queues", null, string.Empty, 0, SerializeUpdateBatchDeltaFast(in meta, queueUtf8, _now, updates)));
                }
                if (messages is { Count: > 0 }) { return new QueueReceived(messages); }
                if (rounds >= 32) { return new QueueReceived([], At(_now)); }
            }

            return new QueueReceived([], ReadNextDue(queueUtf8));
        }
        finally { ReturnUpdateBuffer(updates); }
    }

    private DateTimeOffset? ReadNextDue(ReadOnlySpan<byte> queueUtf8, bool futureOnly = false)
    {
        Borrow(futureOnly ? NextFutureDueSql : ReceiveNextDueSql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            if (futureOnly) { BindInt64(stmt, pStmt, 2, _now); }
            var rc = StepStmt(stmt, pStmt);
            DateTimeOffset? result = null;
            if (rc == raw.SQLITE_ROW) { if (ColType(stmt, pStmt, 0) != raw.SQLITE_NULL) { result = At(ColInt64(stmt, pStmt, 0)); } }
            else if (rc != raw.SQLITE_DONE) { ThrowSqliteError(rc); }
            var resetRc = Reset(stmt, pStmt);
            if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
            healthy = wasReset = true;
            return result;
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private void ApplyUpdateBatchBySeq(List<UpdateEntry> updates)
    {
        Borrow(UpdateJobBySeqSql, out var lease);
        var healthy = false;
        var wasReset = false;
        Span<byte> leaseBuf = stackalloc byte[64];
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            for (var i = 0; i < updates.Count; i++)
            {
                var item = updates[i];
                healthy = wasReset = false;
                BindInt64(stmt, pStmt, 1, item.Seq);
                BindInt64(stmt, pStmt, 2, item.Due);
                BindInt64(stmt, pStmt, 3, item.Attempt);
                if (item.Lease is not null)
                {
                    if (TryEncodeAscii(item.Lease, leaseBuf, out var leaseUtf8)) { BindUtf8Static(stmt, pStmt, 4, leaseUtf8); }
                    else { BindText(stmt, pStmt, 4, item.Lease); }
                }
                else { BindNull(stmt, pStmt, 4); }
                BindInt64(stmt, pStmt, 5, item.Dead ? 1L : 0L);
                StepDoneAndReset(stmt, pStmt, ref healthy, ref wasReset);
            }
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private void UpdateSingleJobBySeq(long seq, long due, int attempt, string? leaseToken, bool dead)
    {
        Borrow(UpdateJobBySeqSql, out var lease);
        var healthy = false;
        var wasReset = false;
        Span<byte> leaseBuf = stackalloc byte[64];
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindInt64(stmt, pStmt, 1, seq);
            BindInt64(stmt, pStmt, 2, due);
            BindInt64(stmt, pStmt, 3, attempt);
            if (leaseToken is not null)
            {
                if (TryEncodeAscii(leaseToken, leaseBuf, out var leaseUtf8)) { BindUtf8Static(stmt, pStmt, 4, leaseUtf8); }
                else { BindText(stmt, pStmt, 4, leaseToken); }
            }
            else { BindNull(stmt, pStmt, 4); }
            BindInt64(stmt, pStmt, 5, dead ? 1L : 0L);
            StepDoneAndReset(stmt, pStmt, ref healthy, ref wasReset);
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private QueueOutcome Settle(SettleQueueCommand cmd, List<PendingOp>? pending, out bool mutated)
    {
        mutated = false;
        if (cmd.Action is not ("retry" or "ack" or "extend") || cmd.DelayMs is < 0 || cmd.VisibilitySeconds is < 1 or > 3600
            || string.IsNullOrEmpty(cmd.Id) || string.IsNullOrEmpty(cmd.Lease))
        {
            return Invalid("Supply a message ID and lease, a nonnegative retry delay and visibility of 1–3600 seconds.");
        }

        Span<byte> queueBuf = stackalloc byte[96];
        var queueUtf8 = EncodeAscii(cmd.Queue, queueBuf);

        if (cmd.Action == "ack")
        {
            if (!TryDeleteAcked(queueUtf8, cmd.Id, cmd.Lease)) { return new QueueFailure(409, "lease_lost", "The message lease is no longer active."); }
            QueueMeta next = default;
            if (pending is not null) { next = BumpQueueRet(BumpQueueAckSql, queueUtf8); }
            else { BumpQueueNoRet(BumpQueueAckNoRetSql, queueUtf8); }
            MaybePruneKeys(_now, insertedKeys: false);
            mutated = true;
            if (pending is not null)
            {
                pending.Add(new PendingOp(OpLogKinds.Queue, "ts_queues", null, string.Empty, 0, SerializeSingleRemoveDeltaFast(in next, queueUtf8, _now, cmd.Id)));
            }
            return new QueueMutation(cmd.Id);
        }

        if (cmd.Action == "extend")
        {
            var hasMeta = false;
            QueueMeta meta = default;
            int visibility;
            if (cmd.VisibilitySeconds is { } explicitVis) { visibility = explicitVis; }
            else { meta = LoadMeta(queueUtf8); visibility = meta.Visibility; hasMeta = true; }
            var expires = _now + visibility * 1000L;
            if (!TryExtendLease(queueUtf8, cmd.Id, cmd.Lease, expires, out var extendAttempt)) { return new QueueFailure(409, "lease_lost", "The message lease is no longer active."); }
            if (pending is null) { BumpQueueNoRet(BumpQueueVersionNoRetSql, queueUtf8); }
            else if (hasMeta) { BumpQueueNoRet(BumpQueueVersionNoRetSql, queueUtf8); meta = meta with { Version = meta.Version + 1 }; }
            else { meta = BumpQueueRet(BumpQueueVersionSql, queueUtf8); }
            MaybePruneKeys(_now, insertedKeys: false);
            mutated = true;
            if (pending is not null)
            {
                pending.Add(new PendingOp(OpLogKinds.Queue, "ts_queues", null, string.Empty, 0,
                    SerializeSingleUpdateDeltaFast(in meta, queueUtf8, _now, cmd.Id, expires, extendAttempt, cmd.Lease, dead: false)));
            }
            return new QueueMutation(cmd.Id, At(expires));
        }

        var retryMeta = LoadMeta(queueUtf8);
        if (!TryFindActiveLease(queueUtf8, cmd.Id, cmd.Lease, out var seq, out var attempt)) { return new QueueFailure(409, "lease_lost", "The message lease is no longer active."); }
        var exhausted = attempt >= retryMeta.Attempts;
        var cap = Math.Min(300000, 1000 << Math.Min(9, attempt - 1));
        var delay = exhausted ? 0 : cmd.DelayMs ?? Random.Shared.Next(cap / 2, cap + 1);
        var due = _now + delay;
        BumpQueueNoRet(BumpQueueVersionNoRetSql, queueUtf8);
        retryMeta = retryMeta with { Version = retryMeta.Version + 1 };
        UpdateSingleJobBySeq(seq, due, attempt, leaseToken: null, dead: exhausted);
        MaybePruneKeys(_now, insertedKeys: false);
        mutated = true;
        if (pending is not null)
        {
            pending.Add(new PendingOp(OpLogKinds.Queue, "ts_queues", null, string.Empty, 0,
                SerializeSingleUpdateDeltaFast(in retryMeta, queueUtf8, _now, cmd.Id, due, attempt, lease: null, dead: exhausted)));
        }
        return new QueueMutation(cmd.Id);
    }

    private bool TryDeleteAcked(ReadOnlySpan<byte> queueUtf8, string id, string leaseToken)
    {
        Borrow(AckDeleteSql, out var lease);
        var healthy = false;
        var wasReset = false;
        Span<byte> idBuf = stackalloc byte[64];
        Span<byte> leaseBuf = stackalloc byte[64];
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            if (TryEncodeAscii(id, idBuf, out var idUtf8)) { BindUtf8Static(stmt, pStmt, 2, idUtf8); } else { BindText(stmt, pStmt, 2, id); }
            if (TryEncodeAscii(leaseToken, leaseBuf, out var leaseUtf8)) { BindUtf8Static(stmt, pStmt, 3, leaseUtf8); } else { BindText(stmt, pStmt, 3, leaseToken); }
            BindInt64(stmt, pStmt, 4, _now);
            var rc = StepStmt(stmt, pStmt);
            var deleted = false;
            if (rc == raw.SQLITE_ROW)
            {
                deleted = true;
                var doneRc = StepStmt(stmt, pStmt);
                if (doneRc != raw.SQLITE_DONE) { ThrowSqliteError(doneRc); }
            }
            else if (rc != raw.SQLITE_DONE) { ThrowSqliteError(rc); }
            var resetRc = Reset(stmt, pStmt);
            if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
            healthy = wasReset = true;
            return deleted;
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private bool TryExtendLease(ReadOnlySpan<byte> queueUtf8, string id, string leaseToken, long expires, out int attempt)
    {
        Borrow(ExtendUpdateSql, out var lease);
        var healthy = false;
        var wasReset = false;
        Span<byte> idBuf = stackalloc byte[64];
        Span<byte> leaseBuf = stackalloc byte[64];
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            if (TryEncodeAscii(id, idBuf, out var idUtf8)) { BindUtf8Static(stmt, pStmt, 2, idUtf8); } else { BindText(stmt, pStmt, 2, id); }
            if (TryEncodeAscii(leaseToken, leaseBuf, out var leaseUtf8)) { BindUtf8Static(stmt, pStmt, 3, leaseUtf8); } else { BindText(stmt, pStmt, 3, leaseToken); }
            BindInt64(stmt, pStmt, 4, _now);
            BindInt64(stmt, pStmt, 5, expires);
            var rc = StepStmt(stmt, pStmt);
            attempt = 0;
            var updated = false;
            if (rc == raw.SQLITE_ROW)
            {
                attempt = (int)ColInt64(stmt, pStmt, 0);
                updated = true;
                var doneRc = StepStmt(stmt, pStmt);
                if (doneRc != raw.SQLITE_DONE) { ThrowSqliteError(doneRc); }
            }
            else if (rc != raw.SQLITE_DONE) { ThrowSqliteError(rc); }
            var resetRc = Reset(stmt, pStmt);
            if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
            healthy = wasReset = true;
            return updated;
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private bool TryFindActiveLease(ReadOnlySpan<byte> queueUtf8, string id, string leaseToken, out long seq, out int attempt)
    {
        Borrow(SettleFindSql, out var lease);
        var healthy = false;
        var wasReset = false;
        Span<byte> idBuf = stackalloc byte[64];
        Span<byte> leaseBuf = stackalloc byte[64];
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            if (TryEncodeAscii(id, idBuf, out var idUtf8)) { BindUtf8Static(stmt, pStmt, 2, idUtf8); } else { BindText(stmt, pStmt, 2, id); }
            if (TryEncodeAscii(leaseToken, leaseBuf, out var leaseUtf8)) { BindUtf8Static(stmt, pStmt, 3, leaseUtf8); } else { BindText(stmt, pStmt, 3, leaseToken); }
            BindInt64(stmt, pStmt, 4, _now);
            var rc = StepStmt(stmt, pStmt);
            seq = 0;
            attempt = 0;
            var found = false;
            if (rc == raw.SQLITE_ROW) { seq = ColInt64(stmt, pStmt, 0); attempt = (int)ColInt64(stmt, pStmt, 1); found = true; }
            else if (rc != raw.SQLITE_DONE) { ThrowSqliteError(rc); }
            var resetRc = Reset(stmt, pStmt);
            if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
            healthy = wasReset = true;
            return found;
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private QueueDead Dead(string name)
    {
        Span<byte> queueBuf = stackalloc byte[96];
        var queueUtf8 = EncodeAscii(name, queueBuf);
        var meta = LoadMeta(queueUtf8);
        Borrow(DeadSelectSql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            BindInt64(stmt, pStmt, 2, _now);
            BindInt64(stmt, pStmt, 3, meta.Attempts);
            List<QueueDeadMessage> messages = [];
            while (true)
            {
                var rc = StepStmt(stmt, pStmt);
                if (rc == raw.SQLITE_DONE) { break; }
                if (rc != raw.SQLITE_ROW) { ThrowSqliteError(rc); }
                messages.Add(new QueueDeadMessage(
                    ColString(stmt, pStmt, 0), ParseBody(ColTextSpan(stmt, pStmt, 1)),
                    ColType(stmt, pStmt, 2) == raw.SQLITE_NULL ? null : ColString(stmt, pStmt, 2),
                    (int)ColInt64(stmt, pStmt, 3), At(ColInt64(stmt, pStmt, 4))));
            }
            var resetRc = Reset(stmt, pStmt);
            if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
            healthy = wasReset = true;
            return new QueueDead(messages);
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private void ReplaySingleJobById(ReadOnlySpan<byte> queueUtf8, string id, long due)
    {
        Borrow(ReplayJobSql, out var lease);
        var healthy = false;
        var wasReset = false;
        Span<byte> idBuf = stackalloc byte[64];
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            BindInt64(stmt, pStmt, 2, due);
            if (TryEncodeAscii(id, idBuf, out var idUtf8)) { BindUtf8Static(stmt, pStmt, 3, idUtf8); } else { BindText(stmt, pStmt, 3, id); }
            StepDoneAndReset(stmt, pStmt, ref healthy, ref wasReset);
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private void ReplaySingleJobBySeq(long seq, long due)
    {
        Borrow(ReplayJobBySeqSql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindInt64(stmt, pStmt, 1, seq);
            BindInt64(stmt, pStmt, 2, due);
            StepDoneAndReset(stmt, pStmt, ref healthy, ref wasReset);
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private QueueOutcome Replay(ReplayQueueCommand cmd, List<PendingOp>? pending, out bool mutated)
    {
        mutated = false;
        Span<byte> queueBuf = stackalloc byte[96];
        var queueUtf8 = EncodeAscii(cmd.Queue, queueBuf);
        var meta = LoadMeta(queueUtf8);
        if (!TryFindDeadLetter(queueUtf8, cmd.Id, meta.Attempts, out var seq)) { return new QueueFailure(404, "message_not_found", "No dead letter matches that message ID."); }
        BumpQueueNoRet(BumpQueueVersionNoRetSql, queueUtf8);
        meta = meta with { Version = meta.Version + 1 };
        ReplaySingleJobBySeq(seq, _now);
        MaybePruneKeys(_now, insertedKeys: false);
        mutated = true;
        if (pending is not null)
        {
            pending.Add(new PendingOp(OpLogKinds.Queue, "ts_queues", null, string.Empty, 0,
                SerializeSingleUpdateDeltaFast(in meta, queueUtf8, _now, cmd.Id, _now, attempt: 0, lease: null, dead: false)));
        }
        return new QueueMutation(cmd.Id);
    }

    private bool TryFindDeadLetter(ReadOnlySpan<byte> queueUtf8, string id, int maxAttempts, out long seq)
    {
        Borrow(ReplayFindSql, out var lease);
        var healthy = false;
        var wasReset = false;
        Span<byte> idBuf = stackalloc byte[64];
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            if (TryEncodeAscii(id, idBuf, out var idUtf8)) { BindUtf8Static(stmt, pStmt, 2, idUtf8); } else { BindText(stmt, pStmt, 2, id); }
            BindInt64(stmt, pStmt, 3, _now);
            BindInt64(stmt, pStmt, 4, maxAttempts);
            var rc = StepStmt(stmt, pStmt);
            seq = 0;
            var found = false;
            if (rc == raw.SQLITE_ROW) { seq = ColInt64(stmt, pStmt, 0); found = true; }
            else if (rc != raw.SQLITE_DONE) { ThrowSqliteError(rc); }
            var resetRc = Reset(stmt, pStmt);
            if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
            healthy = wasReset = true;
            return found;
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private QueueOutcome Configure(ConfigureQueueCommand cmd, List<PendingOp>? pending, out bool mutated)
    {
        mutated = false;
        if (cmd.VisibilitySeconds is < 1 or > 3600 || cmd.MaxAttempts is < 1 or > 100) { return Invalid("Use 1–100 attempts and a visibility timeout of 1–3600 seconds."); }
        Span<byte> queueBuf = stackalloc byte[96];
        var queueUtf8 = EncodeAscii(cmd.Queue, queueBuf);
        var meta = LoadMeta(queueUtf8);
        var next = meta with { Version = meta.Version + 1, Attempts = cmd.MaxAttempts ?? meta.Attempts, Visibility = cmd.VisibilitySeconds ?? meta.Visibility };
        UpsertQueueMeta(queueUtf8, in next);
        mutated = true;
        if (pending is not null)
        {
            pending.Add(new PendingOp(OpLogKinds.Queue, "ts_queues", null, string.Empty, 0, SerializeEmptyDeltaFast(in next, queueUtf8, _now)));
        }
        return Stats(cmd.Queue).Queues[0];
    }

    private QueueList Stats(string? queue)
    {
        Borrow(queue is null ? StatsAllSql : StatsOneSql, out var lease);
        var healthy = false;
        var wasReset = false;
        Span<byte> queueBuf = stackalloc byte[96];
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindInt64(stmt, pStmt, 1, _now);
            if (queue is not null)
            {
                BindUtf8Static(stmt, pStmt, 2, EncodeAscii(queue, queueBuf));
            }
            List<QueueStats> list = [];
            while (true)
            {
                var rc = StepStmt(stmt, pStmt);
                if (rc == raw.SQLITE_DONE) { break; }
                if (rc != raw.SQLITE_ROW) { ThrowSqliteError(rc); }
                list.Add(new QueueStats(
                    ColString(stmt, pStmt, 0), ColInt64(stmt, pStmt, 5), ColInt64(stmt, pStmt, 6), ColInt64(stmt, pStmt, 7), ColInt64(stmt, pStmt, 8),
                    ColType(stmt, pStmt, 9) == raw.SQLITE_NULL ? null : At(ColInt64(stmt, pStmt, 9)),
                    (int)ColInt64(stmt, pStmt, 1), (int)ColInt64(stmt, pStmt, 2), ColInt64(stmt, pStmt, 3), ColInt64(stmt, pStmt, 4)));
            }
            var resetRc = Reset(stmt, pStmt);
            if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
            healthy = wasReset = true;
            return new QueueList(list);
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }
}
