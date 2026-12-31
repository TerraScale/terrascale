using System.Security.Cryptography;
using SQLitePCL;
using TerraScale.Engine.Replication;

namespace TerraScale.Engine;

internal readonly partial struct QueueStore
{
    private const int LeaseEntropyBytes = 256;

    private const string ReceiveSelectSql = $"""
        SELECT j.seq,j.id,j.body,j.lane,j.attempt,j.created,j.lease,j.due,j.tenant,j.attempt_limit,j.expires,j.traceparent,j.guest_key,j.last_error FROM _ts_jobs j
        WHERE j.queue=?1 AND j.dead=0 AND j.due<=?2 AND j.tenant<>'' AND j.tenant=?4 AND {Head}
        ORDER BY j.due,j.seq LIMIT ?3
        """;

    private const string ReceiveMixedSql = $"""
        SELECT j.seq,j.id,j.body,j.lane,j.attempt,j.created,j.lease,j.due,j.tenant,j.attempt_limit,j.expires,j.traceparent,j.guest_key,j.last_error
        FROM _ts_jobs j INDEXED BY _ts_jobs_unlabeled
        WHERE j.queue=?1 AND j.dead=0 AND j.due<=?2 AND j.tenant='' AND {Head}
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
    private const string SettleFindSql = "SELECT seq,attempt,tenant,attempt_limit FROM _ts_jobs WHERE queue=?1 AND id=?2 AND lease=?3 AND due>?4 AND dead=0";

    private const string ReplayFindSql = """
        SELECT seq FROM _ts_jobs WHERE queue=?1 AND id=?2
            AND (lease IS NOT NULL OR dead=1)
            AND (dead=1 OR (lease IS NOT NULL AND due<=?3 AND attempt>=COALESCE(attempt_limit,?4)))
        """;

    [ThreadStatic]
    private static byte[]? _leaseEntropy;

    [ThreadStatic]
    private static int _leaseOffset;

    [ThreadStatic]
    private static List<UpdateEntry>? _updateBuffer;

    private readonly record struct UpdateEntry(long Seq, string Id, long Due, int Attempt, string? Lease, bool Dead, string? Reason = null);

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
        if (cmd.Limit is < 1 or > MaxReceiveMessages || cmd.VisibilitySeconds is < 1 or > 3600) { return Invalid("Use a limit of 1–250 and visibility of 1–3600 seconds."); }
        Span<byte> queueBuf = stackalloc byte[96];
        var queueUtf8 = EncodeAscii(cmd.Queue, queueBuf);
        var meta = LoadMeta(queueUtf8);
        if (meta.Version == 0 || meta.Deleted) { return new QueueReceived([]); }
        if (cmd.WaitOnly) { return new QueueReceived([], NextDeliverable(queueUtf8, in meta)); }
        var admission = Admit(queueUtf8, in meta, cmd.Limit);
        if (admission.Limit == 0) { return new QueueReceived([], admission.OpensAt); }
        var expires = _now + (cmd.VisibilitySeconds ?? meta.Visibility) * 1000L;
        var expiresAt = At(expires);
        List<QueueDelivery>? messages = null;
        var updates = RentUpdateBuffer(cmd.Limit);
        var bytes = 0L;
        var rounds = 0;
        var deadLettered = 0;
        var leasesExpired = 0;
        bool? lastHasLanes = null;
        var dropped = meta.Options is { DropExpired: true } ? new List<PurgeRow>() : null;
        var dropping = false;

        try
        {
            while (true)
            {
                updates.Clear();
                var candidates = ReadReceiveCandidates(queueUtf8, dropping ? Math.Max(DropStep, admission.Limit) : admission.Limit, out var roundHasLanes, cmd.Tenant, cmd.RawBodyOnly, (meta.Flags & PrioritizedFlag) != 0);
                lastHasLanes = roundHasLanes;
                long newlyLeased = 0, roundDead = 0;
                for (var i = 0; i < candidates.Count; i++)
                {
                    var c = candidates[i];
                    if (c.Expires <= _now && dropped is not null)
                    {
                        dropped.Add(new PurgeRow(c.Seq, c.Id, c.Due, WasDead: false, c.HadLease));
                        if (c.HadLease) { leasesExpired++; }
                        continue;
                    }
                    if (c.Expires <= _now)
                    {
                        updates.Add(new UpdateEntry(c.Seq, c.Id, _now, c.Attempt, null, true, DeadReasonExpired));
                        deadLettered++;
                        roundDead++;
                        if (c.HadLease) { leasesExpired++; } else { newlyLeased++; }
                        continue;
                    }
                    if (c.HadLease && c.Attempt >= (c.AttemptLimit ?? meta.Attempts))
                    {
                        updates.Add(new UpdateEntry(c.Seq, c.Id, _now, c.Attempt, null, true));
                        deadLettered++;
                        roundDead++;
                        leasesExpired++;
                        continue;
                    }
                    if (messages?.Count >= admission.Limit) { break; }
                    bytes += c.BodyUtf8.Length;
                    if (bytes > 4 * 1024 * 1024 && messages is { Count: > 0 }) { break; }
                    if (c.HadLease) { leasesExpired++; }
                    else { newlyLeased++; }
                    var leaseToken = NewLease();
                    updates.Add(new UpdateEntry(c.Seq, c.Id, expires, c.Attempt + 1, leaseToken, false));
                    var body = cmd.RawBodyOnly ? EngineJson.NullElement : ParseBody(c.BodyUtf8);
                    var rawBody = cmd.RawBodyOnly ? c.BodyUtf8 : null;
                    (messages ??= new List<QueueDelivery>(cmd.Limit)).Add(new QueueDelivery(c.Id, body, GroupName(c.Tenant, c.Lane), c.Attempt + 1, At(c.Created), leaseToken, expiresAt, rawBody, c.Due) { Tenant = c.Tenant, MaxAttempts = c.AttemptLimit ?? meta.Attempts, Traceparent = c.Traceparent, Key = c.Key, LastError = c.LastError });
                }

                var roundDropped = dropped?.Count ?? 0;
                dropping = roundDropped > 0;
                if (roundDropped > 0)
                {
                    DropExpired(queueUtf8, ref meta, dropped!, pending);
                    mutated = true;
                }
                if (updates.Count == 0)
                {
                    if (roundDropped == 0) { break; }
                    if (++rounds >= 32) { return new QueueReceived([], At(_now), deadLettered, leasesExpired, MoreReady: true); }
                    continue;
                }
                BumpQueueCountsNoRet(queueUtf8, 0, roundDead, newlyLeased - roundDead);
                meta = meta with { Version = meta.Version + 1, Dead = Math.Max(0, meta.Dead + roundDead), Leased = Math.Max(0, meta.Leased + newlyLeased - roundDead) };
                ApplyUpdateBatchBySeq(updates);
                MaybePruneKeys(_now, insertedKeys: false);
                mutated = true;
                rounds++;
                if (pending is not null)
                {
                    pending.Add(new PendingOp(OpLogKinds.Queue, "ts_queues", null, string.Empty, 0, SerializeUpdateBatchDeltaFast(in meta, queueUtf8, _now, updates)));
                }
                CountDelivered(queueUtf8, in meta, in admission, messages?.Count ?? 0);
                if (messages is { Count: > 0 }) { return new QueueReceived(messages, DeadLettered: deadLettered, LeasesExpired: leasesExpired); }
                if (rounds >= 32) { return new QueueReceived([], At(_now), deadLettered, leasesExpired, MoreReady: true); }
            }

            return new QueueReceived([], ReadNextDue(queueUtf8, hasLanes: lastHasLanes), deadLettered, leasesExpired);
        }
        finally { ReturnUpdateBuffer(updates); }
    }

    private DateTimeOffset? ReadNextDue(ReadOnlySpan<byte> queueUtf8, bool futureOnly = false, bool? hasLanes = null)
    {
        var ungrouped = ReadScalarLong(futureOnly ? NextFutureDueUngroupedSql : NextDueUngroupedSql, queueUtf8, bindNow: futureOnly);
        long? grouped = (hasLanes ?? HasAnyLaneJob(queueUtf8))
            ? ReadScalarLong(futureOnly ? NextFutureDueLaneHeadsSql : NextDueLaneHeadsSql, queueUtf8, bindNow: futureOnly)
            : null;
        long? best = ungrouped is { } u && grouped is { } g ? Math.Min(u, g) : ungrouped ?? grouped;
        return best is { } b ? At(b) : null;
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
                if (item.Dead)
                {
                    UpdateDeadJobBySeq(item.Seq, item.Due, item.Attempt, item.Reason ?? DeadReasonMaxAttempts);
                    continue;
                }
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
                BindInt64(stmt, pStmt, 5, 0L);
                StepDoneAndReset(stmt, pStmt, ref healthy, ref wasReset);
            }
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private void UpdateDeadJobBySeq(long seq, long due, int attempt, string deadReason)
    {
        Borrow(UpdateDeadJobBySeqSql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindInt64(stmt, pStmt, 1, seq);
            BindInt64(stmt, pStmt, 2, due);
            BindInt64(stmt, pStmt, 3, attempt);
            BindText(stmt, pStmt, 4, deadReason);
            StepDoneAndReset(stmt, pStmt, ref healthy, ref wasReset);
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private void UpdateRetryJobBySeq(long seq, long due, int attempt, bool dead, string? error, string? deadReason)
    {
        Borrow(RetryJobBySeqSql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindInt64(stmt, pStmt, 1, seq);
            BindInt64(stmt, pStmt, 2, due);
            BindInt64(stmt, pStmt, 3, attempt);
            BindInt64(stmt, pStmt, 4, dead ? 1L : 0L);
            if (error is not null) { BindText(stmt, pStmt, 5, error); } else { BindNull(stmt, pStmt, 5); }
            if (deadReason is not null) { BindText(stmt, pStmt, 6, deadReason); } else { BindNull(stmt, pStmt, 6); }
            StepDoneAndReset(stmt, pStmt, ref healthy, ref wasReset);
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
        if (cmd.Action is not ("retry" or "ack" or "extend" or "deadLetter") || cmd.DelayMs is < 0 or > MaxDelayMs || cmd.VisibilitySeconds is < 1 or > 3600
            || string.IsNullOrEmpty(cmd.Id) || string.IsNullOrEmpty(cmd.Lease))
        {
            return Invalid("Supply a message ID and lease, a retry delay up to 7 days and visibility of 1–3600 seconds.");
        }

        Span<byte> queueBuf = stackalloc byte[96];
        var queueUtf8 = EncodeAscii(cmd.Queue, queueBuf);

        if (cmd.Tenant is not null && cmd.Action is "ack" or "extend"
            && !TryFindActiveLease(queueUtf8, cmd.Id, cmd.Lease, cmd.Tenant, out _, out _, out _))
        {
            return new QueueFailure(409, "lease_lost", "The message lease is no longer active.");
        }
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
        if (!TryFindActiveLease(queueUtf8, cmd.Id, cmd.Lease, cmd.Tenant, out var seq, out var attempt, out var attemptLimit)) { return new QueueFailure(409, "lease_lost", "The message lease is no longer active."); }
        if (cmd.KeepAttempt) { attempt = Math.Max(0, attempt - 1); }
        var exhausted = cmd.Action == "deadLetter" || (!cmd.KeepAttempt && attempt >= (attemptLimit ?? retryMeta.Attempts));
        var cap = Math.Min(300000, 1000 << Math.Clamp(attempt - 1, 0, 9));
        var delay = exhausted ? 0 : cmd.DelayMs ?? Random.Shared.Next(cap / 2, cap + 1);
        var due = _now + delay;
        var error = TruncateError(cmd.Error);
        var deadReason = cmd.Action == "deadLetter" ? TruncateError(cmd.Reason) ?? "rejected" : exhausted ? DeadReasonMaxAttempts : null;
        BumpQueueCountsNoRet(queueUtf8, 0, exhausted ? 1 : 0, -1);
        retryMeta = retryMeta with { Version = retryMeta.Version + 1, Dead = Math.Max(0, retryMeta.Dead + (exhausted ? 1 : 0)), Leased = Math.Max(0, retryMeta.Leased - 1) };
        UpdateRetryJobBySeq(seq, due, attempt, exhausted, error, deadReason);
        MaybePruneKeys(_now, insertedKeys: false);
        mutated = true;
        if (pending is not null)
        {
            var payload = cmd.KeepAttempt || error is not null || deadReason is not null
                ? SerializeSingleUpdateDeltaWithMetaWriter(in retryMeta, queueUtf8, _now, cmd.Id, due, attempt, lease: null, dead: exhausted, error, deadReason, cmd.KeepAttempt)
                : SerializeSingleUpdateDeltaFast(in retryMeta, queueUtf8, _now, cmd.Id, due, attempt, lease: null, dead: exhausted);
            pending.Add(new PendingOp(OpLogKinds.Queue, "ts_queues", null, string.Empty, 0, payload));
        }
        return new QueueMutation(cmd.Id, DeadLettered: exhausted) { Attempt = attempt, DueAt = At(due), DeadReason = deadReason };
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

    private bool TryFindActiveLease(ReadOnlySpan<byte> queueUtf8, string id, string leaseToken, string? tenant, out long seq, out int attempt, out int? attemptLimit)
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
            attemptLimit = null;
            if (rc == raw.SQLITE_ROW)
            {
                seq = ColInt64(stmt, pStmt, 0);
                attempt = (int)ColInt64(stmt, pStmt, 1);
                found = tenant is null || string.Equals(tenant, ColString(stmt, pStmt, 2), StringComparison.Ordinal);
                if (ColType(stmt, pStmt, 3) != raw.SQLITE_NULL) { attemptLimit = (int)ColInt64(stmt, pStmt, 3); }
            }
            else if (rc != raw.SQLITE_DONE) { ThrowSqliteError(rc); }
            var resetRc = Reset(stmt, pStmt);
            if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
            healthy = wasReset = true;
            return found;
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private void ReplaySingleJobById(ReadOnlySpan<byte> queueUtf8, string id, long due) =>
        ReplayTakenRow(ReplayTakeByIdSql, queueUtf8, id, 0, due);

    private void ReplaySingleJobBySeq(long seq, long due) =>
        ReplayTakenRow(ReplayTakeBySeqSql, default, null, seq, due);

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

    private QueueOutcome Configure(ConfigureQueueCommand cmd, List<PendingOp>? pending, out bool mutated, QueueOptions? replacement = null)
    {
        mutated = false;
        if (cmd.Options?.Problem() is { } problem) { return Invalid(problem); }
        if (cmd.VisibilitySeconds is < 1 or > 3600 || cmd.MaxAttempts is < 1 or > 100) { return Invalid("Use 1–100 attempts and a visibility timeout of 1–3600 seconds."); }
        Span<byte> queueBuf = stackalloc byte[96];
        var queueUtf8 = EncodeAscii(cmd.Queue, queueBuf);
        var meta = LoadMeta(queueUtf8);
        var next = meta.Deleted
            ? new QueueMeta(meta.Version + 1, cmd.MaxAttempts ?? 5, cmd.VisibilitySeconds ?? 30, 0, 0, Deleted: false, Jobs: 0, Dead: 0, Leased: 0)
            : meta with { Version = meta.Version + 1, Attempts = cmd.MaxAttempts ?? meta.Attempts, Visibility = cmd.VisibilitySeconds ?? meta.Visibility, Deleted = false };
        var options = meta.Deleted ? null : meta.Options;
        var changed = replacement ?? cmd.Options?.Apply(options ?? QueueOptions.Default);
        next = next with { Options = changed ?? options };
        UpsertQueueMeta(queueUtf8, in next);
        if (changed is not null) { SaveOptions(queueUtf8, changed); }
        mutated = true;
        if (pending is not null)
        {
            pending.Add(new PendingOp(OpLogKinds.Queue, "ts_queues", null, string.Empty, 0, next.Options is null ? SerializeEmptyDeltaFast(in next, queueUtf8, _now) : SerializeSettingsDelta(in next, cmd.Queue)));
        }
        return WithOptions(Stats(cmd.Queue).Queues[0]);
    }

    private QueueList Stats(string? queue)
    {
        Borrow(ReadSql(queue is null ? StatsAllSql : StatsOneSql), out var lease);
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
            else
            {
                BindInt64(stmt, pStmt, 2, 100);
            }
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
            return new QueueList(list);
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }
}
