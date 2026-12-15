using SQLitePCL;
using TerraScale.Engine.Replication;

namespace TerraScale.Engine;

internal readonly partial struct QueueStore
{
    private const string OutboxDeadSelectSql = """
        SELECT seq,id,attempt FROM _ts_jobs
        WHERE queue=?1 AND dead=0 AND broker_state=0 AND lease IS NOT NULL AND due<=?2 AND attempt>=?3
        ORDER BY due,seq LIMIT 100
        """;

    private const string BrokerDeadSelectSql = """
        SELECT seq,id,attempt FROM _ts_jobs
        WHERE queue=?1 AND dead=0 AND broker_state=1 AND lease IS NOT NULL AND due<=?2 AND attempt>=?3
        ORDER BY due,seq LIMIT 100
        """;

    private const string OutboxReadySelectSql = $"""
        SELECT j.seq,j.id,j.created,j.dispatch_gen FROM _ts_jobs j
        WHERE j.queue=?1 AND j.dead=0 AND j.broker_state=0 AND j.due<=?2
          AND (j.lease IS NULL OR j.attempt<?3)
          AND {Head}
        ORDER BY j.due,j.seq LIMIT ?4
        """;

    private const string HasReadyBrokerSql = """
        SELECT 1 FROM _ts_jobs WHERE queue=?1 AND dead=0 AND broker_state=1 AND due<=?2 LIMIT 1
        """;

    private const string MarkHandedOffSql = """
        UPDATE _ts_jobs SET broker_state=1,broker_seq=?4
        WHERE queue=?1 AND id=?2 AND dispatch_gen=?3 AND dead=0 AND broker_state=0
        """;

    private const string ClaimLookupSql = """
        SELECT seq,body,lane,attempt,created,due,lease,dead,dispatch_gen FROM _ts_jobs
        WHERE queue=?1 AND id=?2
        """;

    private const string HasEarlierLaneSql = """
        SELECT 1 FROM _ts_jobs
        WHERE queue=?1 AND dead=0 AND lane=?2 AND seq<?3 LIMIT 1
        """;

    private const string ClaimUpdateBySeqSql = """
        UPDATE _ts_jobs SET due=?2,attempt=?3,lease=?4,dead=?5,broker_state=1,broker_seq=?6
        WHERE seq=?1
        """;

    private const string BrokerAckDeleteSql = """
        DELETE FROM _ts_jobs WHERE queue=?1 AND id=?2 AND lease=?3 AND due>?4 AND dead=0
        RETURNING broker_seq,lane,dispatch_gen
        """;

    private const string BrokerExtendUpdateSql = """
        UPDATE _ts_jobs SET due=?5 WHERE queue=?1 AND id=?2 AND lease=?3 AND due>?4 AND dead=0
        RETURNING attempt,broker_seq,dispatch_gen
        """;

    private const string BrokerSettleFindSql = """
        SELECT seq,attempt,lane,broker_seq,dispatch_gen FROM _ts_jobs
        WHERE queue=?1 AND id=?2 AND lease=?3 AND due>?4 AND dead=0
        """;

    private const string BrokerRetryRequeueBySeqSql = """
        UPDATE _ts_jobs SET due=?2,attempt=?3,lease=NULL,dead=0,broker_state=0,dispatch_gen=dispatch_gen+1,broker_seq=0
        WHERE seq=?1
        """;

    private const string RecoverOrphansSql = """
        UPDATE _ts_jobs SET broker_state=0,dispatch_gen=dispatch_gen+1,broker_seq=0
        WHERE queue=?1 AND dead=0 AND broker_state=1 AND (lease IS NULL OR due<=?2)
        """;

    private const string PendingOutboxQueuesSql = $"""
        SELECT DISTINCT j.queue FROM _ts_jobs j WHERE j.dead=0 AND j.broker_state=0 AND j.due<=?1 AND {Head} LIMIT ?2
        """;

    private const string PendingOutboxNextDueSql = """
        SELECT MIN(due) FROM _ts_jobs WHERE dead=0 AND broker_state=0 AND due>?1
        """;

    private const string LegacyPendingQueuesSql = """
        SELECT DISTINCT queue FROM _ts_jobs WHERE dead=0 AND due<=?1 LIMIT ?2
        """;

    private const string LegacyPendingNextDueSql = """
        SELECT MIN(due) FROM _ts_jobs WHERE dead=0 AND due>?1
        """;

    private readonly record struct BrokerUpdateEntry(long Seq, string Id, long Due, int Attempt, string? Lease, bool Dead, ulong BrokerSeq);

    internal QueueOutboxOutcome PrepareOutbox(string queue, int limit, List<PendingOp>? pending, out bool mutated)
    {
        mutated = false;
        if (!ValidName(queue)) { return Invalid("Use a queue name of 1–96 letters, digits, underscores, colons or hyphens."); }
        if (limit is < 1 or > MaxBatchMessages) { return Invalid("Outbox batch limit must be between 1 and 250."); }
        if (!HasSchemaReadOnly()) { return new QueueOutboxBatch(false, [], 5, 30, null, false); }

        EnsureSchema();
        Span<byte> queueBuf = stackalloc byte[96];
        var queueUtf8 = EncodeAscii(queue, queueBuf);
        var meta = LoadMeta(queueUtf8);
        if (meta.Version == 0) { return new QueueOutboxBatch(false, [], 5, 30, null, false); }

        if (DeadLetterExpiredRows(OutboxDeadSelectSql, queueUtf8, ref meta, pending))
        {
            mutated = true;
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
                    ColInt64(stmt, pStmt, 3),
                    ColInt64(stmt, pStmt, 2)));
            }
            var resetRc = Reset(stmt, pStmt);
            if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
            healthy = wasReset = true;
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }

        var nextDueAt = ReadNextDue(queueUtf8, futureOnly: true);
        var hasReadyBroker = HasReadyBrokerRow(queueUtf8);
        return new QueueOutboxBatch(true, items, meta.Attempts, meta.Visibility, nextDueAt, hasReadyBroker);
    }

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

        Borrow(MarkHandedOffSql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            for (var i = 0; i < acks.Count; i++)
            {
                var ack = acks[i];
                healthy = wasReset = false;
                if (TryEncodeAscii(ack.Id, idBuf, out var idUtf8)) { BindUtf8Static(stmt, pStmt, 2, idUtf8); }
                else { BindText(stmt, pStmt, 2, ack.Id); }
                BindInt64(stmt, pStmt, 3, ack.DispatchGen);
                BindInt64(stmt, pStmt, 4, unchecked((long)ack.BrokerSeq));
                StepDoneAndReset(stmt, pStmt, ref healthy, ref wasReset);
                updated += raw.sqlite3_changes(_db);
            }
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }

        mutated = updated > 0;
        return new QueueBrokerAcked(updated);
    }

    internal QueueBrokerClaimOutcome ClaimBrokerMessages(
        string queue,
        IReadOnlyList<QueueBrokerCandidate> candidates,
        int? visibilitySeconds,
        List<PendingOp>? pending,
        out bool mutated)
    {
        mutated = false;
        if (!ValidName(queue)) { return Invalid("Use a queue name of 1–96 letters, digits, underscores, colons or hyphens."); }
        if (visibilitySeconds is < 1 or > 3600) { return Invalid("Use a limit of 1–100 and visibility of 1–3600 seconds."); }

        EnsureSchema();
        Span<byte> queueBuf = stackalloc byte[96];
        var queueUtf8 = EncodeAscii(queue, queueBuf);
        var meta = LoadMeta(queueUtf8);
        var decisions = new QueueBrokerDecision[candidates.Count];

        if (meta.Version == 0)
        {
            for (var i = 0; i < decisions.Length; i++)
            {
                decisions[i] = new QueueBrokerDecision(QueueBrokerAction.DiscardAck);
            }
            return new QueueBrokerClaimResult(decisions, [], null, false, visibilitySeconds ?? 30, 30);
        }

        var effectiveVisibility = visibilitySeconds ?? meta.Visibility;
        var expires = _now + effectiveVisibility * 1000L;
        var expiresAt = At(expires);
        List<QueueDelivery> deliveries = [];
        List<BrokerUpdateEntry> updates = [];
        HashSet<string>? seenIds = candidates.Count > 1 ? new HashSet<string>(candidates.Count, StringComparer.Ordinal) : null;
        var totalBytes = 0L;
        var deadLetteredAny = false;

        for (var i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            if (seenIds is not null && !seenIds.Add(candidate.Id))
            {
                decisions[i] = new QueueBrokerDecision(QueueBrokerAction.DiscardAck);
                continue;
            }

            if (!TryLookupClaimRow(queueUtf8, candidate.Id, out var row))
            {
                decisions[i] = new QueueBrokerDecision(QueueBrokerAction.DiscardAck);
                continue;
            }

            if (row.Dead || row.DispatchGen != candidate.DispatchGen)
            {
                decisions[i] = new QueueBrokerDecision(QueueBrokerAction.DiscardAck);
                continue;
            }

            if (row.Due > _now)
            {
                decisions[i] = new QueueBrokerDecision(QueueBrokerAction.DeferNak, DelayMs: Math.Max(1L, row.Due - _now));
                continue;
            }

            if (row.Lease is not null && row.Attempt >= meta.Attempts)
            {
                updates.Add(new BrokerUpdateEntry(row.Seq, candidate.Id, _now, row.Attempt, null, true, candidate.BrokerSeq));
                decisions[i] = new QueueBrokerDecision(QueueBrokerAction.DeadLetterAck);
                deadLetteredAny = true;
                continue;
            }

            if (row.Lane is not null && HasEarlierLiveInLane(queueUtf8, row.Lane, row.Seq))
            {
                decisions[i] = new QueueBrokerDecision(QueueBrokerAction.DeferNak, DelayMs: 250L);
                continue;
            }

            if (totalBytes + row.BodyBytes > 4L * 1024 * 1024 && deliveries.Count > 0)
            {
                decisions[i] = new QueueBrokerDecision(QueueBrokerAction.ReleaseNak);
                continue;
            }

            totalBytes += row.BodyBytes;
            var leaseToken = NewLease();
            var nextAttempt = row.Attempt + 1;
            var delivery = new QueueDelivery(candidate.Id, row.Body, row.Lane, nextAttempt, At(row.Created), leaseToken, expiresAt);
            deliveries.Add(delivery);
            updates.Add(new BrokerUpdateEntry(row.Seq, candidate.Id, expires, nextAttempt, leaseToken, false, candidate.BrokerSeq));
            decisions[i] = new QueueBrokerDecision(QueueBrokerAction.Claimed, delivery);
        }

        if (updates.Count > 0)
        {
            BumpQueueNoRet(BumpQueueVersionNoRetSql, queueUtf8);
            meta = meta with { Version = meta.Version + 1 };
            ApplyBrokerUpdates(updates);
            MaybePruneKeys(_now, insertedKeys: false);
            mutated = true;

            if (pending is not null)
            {
                var opUpdates = RentUpdateBuffer(updates.Count);
                try
                {
                    for (var i = 0; i < updates.Count; i++)
                    {
                        var u = updates[i];
                        opUpdates.Add(new UpdateEntry(u.Seq, u.Id, u.Due, u.Attempt, u.Lease, u.Dead));
                    }
                    pending.Add(new PendingOp(OpLogKinds.Queue, "ts_queues", null, string.Empty, 0,
                        SerializeUpdateBatchDeltaFast(in meta, queueUtf8, _now, opUpdates)));
                }
                finally { ReturnUpdateBuffer(opUpdates); }
            }
        }

        var nextDueAt = deliveries.Count == 0 ? ReadNextDue(queueUtf8) : null;
        return new QueueBrokerClaimResult(decisions, deliveries, nextDueAt, deadLetteredAny, effectiveVisibility, meta.Visibility);
    }

    internal QueueBrokerSettleOutcome SettleBroker(SettleQueueCommand cmd, bool hasActiveBrokerHandle, List<PendingOp>? pending, out bool mutated)
    {
        mutated = false;
        if (!ValidName(cmd.Queue)) { return Invalid("Use a queue name of 1–96 letters, digits, underscores, colons or hyphens."); }
        if (cmd.Action is not ("retry" or "ack" or "extend") || cmd.DelayMs is < 0 || cmd.VisibilitySeconds is < 1 or > 3600
            || string.IsNullOrEmpty(cmd.Id) || string.IsNullOrEmpty(cmd.Lease))
        {
            return Invalid("Supply a message ID and lease, a nonnegative retry delay and visibility of 1–3600 seconds.");
        }

        EnsureSchema();
        Span<byte> queueBuf = stackalloc byte[96];
        var queueUtf8 = EncodeAscii(cmd.Queue, queueBuf);

        if (cmd.Action == "ack")
        {
            if (!TryDeleteAckedBroker(queueUtf8, cmd.Id, cmd.Lease, out var ackSeq, out var hadLane, out var ackGen))
            {
                return new QueueFailure(409, "lease_lost", "The message lease is no longer active.");
            }
            QueueMeta next = default;
            if (pending is not null) { next = BumpQueueRet(BumpQueueAckSql, queueUtf8); }
            else { BumpQueueNoRet(BumpQueueAckNoRetSql, queueUtf8); }
            MaybePruneKeys(_now, insertedKeys: false);
            mutated = true;
            if (pending is not null)
            {
                pending.Add(new PendingOp(OpLogKinds.Queue, "ts_queues", null, string.Empty, 0,
                    SerializeSingleRemoveDeltaFast(in next, queueUtf8, _now, cmd.Id)));
            }
            return new QueueBrokerSettled(cmd.Id, null, DeadLettered: false, RetryDelayMs: 0, ackSeq, ackGen, UnblockedLane: hadLane, RequeuedOutbox: false);
        }

        if (cmd.Action == "extend")
        {
            var hasMeta = false;
            QueueMeta meta = default;
            int visibility;
            if (cmd.VisibilitySeconds is { } explicitVis) { visibility = explicitVis; }
            else { meta = LoadMeta(queueUtf8); visibility = meta.Visibility; hasMeta = true; }
            var expires = _now + visibility * 1000L;
            if (!TryExtendLeaseBroker(queueUtf8, cmd.Id, cmd.Lease, expires, out var extendAttempt, out var extendSeq, out var extendGen))
            {
                return new QueueFailure(409, "lease_lost", "The message lease is no longer active.");
            }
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
            return new QueueBrokerSettled(cmd.Id, At(expires), DeadLettered: false, RetryDelayMs: 0, extendSeq, extendGen, UnblockedLane: false, RequeuedOutbox: false);
        }

        var retryMeta = LoadMeta(queueUtf8);
        if (!TryFindActiveLeaseBroker(queueUtf8, cmd.Id, cmd.Lease, out var seq, out var attempt, out var retryLane, out var retrySeq, out var retryGen))
        {
            return new QueueFailure(409, "lease_lost", "The message lease is no longer active.");
        }
        var exhausted = attempt >= retryMeta.Attempts;
        var cap = Math.Min(300000, 1000 << Math.Min(9, attempt - 1));
        var delay = exhausted ? 0 : cmd.DelayMs ?? Random.Shared.Next(cap / 2, cap + 1);
        var due = _now + delay;
        BumpQueueNoRet(BumpQueueVersionNoRetSql, queueUtf8);
        retryMeta = retryMeta with { Version = retryMeta.Version + 1 };
        var requeuedOutbox = false;
        if (exhausted || hasActiveBrokerHandle)
        {
            UpdateSingleJobBySeq(seq, due, attempt, leaseToken: null, dead: exhausted);
        }
        else
        {
            RequeueRetryJobBySeq(seq, due, attempt);
            requeuedOutbox = true;
        }
        MaybePruneKeys(_now, insertedKeys: false);
        mutated = true;
        if (pending is not null)
        {
            pending.Add(new PendingOp(OpLogKinds.Queue, "ts_queues", null, string.Empty, 0,
                SerializeSingleUpdateDeltaFast(in retryMeta, queueUtf8, _now, cmd.Id, due, attempt, lease: null, dead: exhausted)));
        }
        return new QueueBrokerSettled(cmd.Id, null, DeadLettered: exhausted, RetryDelayMs: delay, retrySeq, retryGen,
            UnblockedLane: exhausted && retryLane, RequeuedOutbox: requeuedOutbox);
    }

    internal QueueBrokerRecoverOutcome RecoverOrphanedBrokerRows(string queue, List<PendingOp>? pending, out bool mutated)
    {
        mutated = false;
        if (!ValidName(queue)) { return Invalid("Use a queue name of 1–96 letters, digits, underscores, colons or hyphens."); }
        if (!HasSchemaReadOnly()) { return new QueueBrokerRecovered(0, false); }

        EnsureSchema();
        Span<byte> queueBuf = stackalloc byte[96];
        var queueUtf8 = EncodeAscii(queue, queueBuf);
        var meta = LoadMeta(queueUtf8);
        if (meta.Version == 0) { return new QueueBrokerRecovered(0, false); }

        var deadLetteredAny = DeadLetterExpiredRows(BrokerDeadSelectSql, queueUtf8, ref meta, pending);
        var requeued = 0;

        Borrow(RecoverOrphansSql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            BindInt64(stmt, pStmt, 2, _now);
            StepDoneAndReset(stmt, pStmt, ref healthy, ref wasReset);
            requeued = raw.sqlite3_changes(_db);
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }

        mutated = requeued > 0 || deadLetteredAny;
        return new QueueBrokerRecovered(requeued, deadLetteredAny);
    }

    internal QueuePendingList ListPendingOutboxQueuesReadOnly(int limit)
    {
        if (!HasSchemaReadOnly()) { return new QueuePendingList([], null); }
        var hasBroker = HasBrokerSchemaReadOnly();
        var queuesSql = hasBroker ? PendingOutboxQueuesSql : LegacyPendingQueuesSql;
        var nextDueSql = hasBroker ? PendingOutboxNextDueSql : LegacyPendingNextDueSql;

        List<string> dueQueues = [];
        Borrow(queuesSql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindInt64(stmt, pStmt, 1, _now);
            BindInt64(stmt, pStmt, 2, limit);
            while (true)
            {
                var rc = StepStmt(stmt, pStmt);
                if (rc == raw.SQLITE_DONE) { break; }
                if (rc != raw.SQLITE_ROW) { ThrowSqliteError(rc); }
                dueQueues.Add(ColString(stmt, pStmt, 0));
            }
            var resetRc = Reset(stmt, pStmt);
            if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
            healthy = wasReset = true;
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }

        DateTimeOffset? nextDue = null;
        Borrow(nextDueSql, out var nextLease);
        var nextHealthy = false;
        var nextReset = false;
        try
        {
            var stmt = nextLease.Stmt!;
            var pStmt = nextLease.StmtPtr;
            BindInt64(stmt, pStmt, 1, _now);
            var rc = StepStmt(stmt, pStmt);
            if (rc == raw.SQLITE_ROW && ColType(stmt, pStmt, 0) != raw.SQLITE_NULL)
            {
                nextDue = At(ColInt64(stmt, pStmt, 0));
            }
            else if (rc != raw.SQLITE_ROW && rc != raw.SQLITE_DONE) { ThrowSqliteError(rc); }
            var resetRc = Reset(stmt, pStmt);
            if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
            nextHealthy = nextReset = true;
        }
        finally { nextLease.Return(nextHealthy, alreadyReset: nextReset); }

        return new QueuePendingList(dueQueues, nextDue);
    }

    private bool DeadLetterExpiredRows(string selectSql, ReadOnlySpan<byte> queueUtf8, ref QueueMeta meta, List<PendingOp>? pending)
    {
        var updates = RentUpdateBuffer(16);
        try
        {
            Borrow(selectSql, out var lease);
            var healthy = false;
            var wasReset = false;
            try
            {
                var stmt = lease.Stmt!;
                var pStmt = lease.StmtPtr;
                BindUtf8Static(stmt, pStmt, 1, queueUtf8);
                BindInt64(stmt, pStmt, 2, _now);
                BindInt64(stmt, pStmt, 3, meta.Attempts);
                while (true)
                {
                    var rc = StepStmt(stmt, pStmt);
                    if (rc == raw.SQLITE_DONE) { break; }
                    if (rc != raw.SQLITE_ROW) { ThrowSqliteError(rc); }
                    updates.Add(new UpdateEntry(ColInt64(stmt, pStmt, 0), ColString(stmt, pStmt, 1), _now, (int)ColInt64(stmt, pStmt, 2), null, true));
                }
                var resetRc = Reset(stmt, pStmt);
                if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
                healthy = wasReset = true;
            }
            finally { lease.Return(healthy, alreadyReset: wasReset); }

            if (updates.Count == 0) { return false; }

            BumpQueueNoRet(BumpQueueVersionNoRetSql, queueUtf8);
            meta = meta with { Version = meta.Version + 1 };
            ApplyUpdateBatchBySeq(updates);
            MaybePruneKeys(_now, insertedKeys: false);
            if (pending is not null)
            {
                pending.Add(new PendingOp(OpLogKinds.Queue, "ts_queues", null, string.Empty, 0,
                    SerializeUpdateBatchDeltaFast(in meta, queueUtf8, _now, updates)));
            }
            return true;
        }
        finally { ReturnUpdateBuffer(updates); }
    }

    private bool HasReadyBrokerRow(ReadOnlySpan<byte> queueUtf8)
    {
        Borrow(HasReadyBrokerSql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            BindInt64(stmt, pStmt, 2, _now);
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

    private readonly record struct ClaimRow(
        long Seq,
        System.Text.Json.JsonElement Body,
        int BodyBytes,
        string? Lane,
        int Attempt,
        long Created,
        long Due,
        string? Lease,
        bool Dead,
        long DispatchGen);

    private bool TryLookupClaimRow(ReadOnlySpan<byte> queueUtf8, string id, out ClaimRow row)
    {
        Borrow(ClaimLookupSql, out var lease);
        var healthy = false;
        var wasReset = false;
        Span<byte> idBuf = stackalloc byte[64];
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            if (TryEncodeAscii(id, idBuf, out var idUtf8)) { BindUtf8Static(stmt, pStmt, 2, idUtf8); }
            else { BindText(stmt, pStmt, 2, id); }
            var rc = StepStmt(stmt, pStmt);
            var found = false;
            row = default;
            if (rc == raw.SQLITE_ROW)
            {
                var bodyUtf8 = ColTextSpan(stmt, pStmt, 1);
                var dead = ColInt64(stmt, pStmt, 7) != 0;
                var body = dead ? EngineJson.NullElement : ParseBody(bodyUtf8);
                row = new ClaimRow(
                    ColInt64(stmt, pStmt, 0),
                    body,
                    bodyUtf8.Length,
                    ColType(stmt, pStmt, 2) == raw.SQLITE_NULL ? null : ColString(stmt, pStmt, 2),
                    (int)ColInt64(stmt, pStmt, 3),
                    ColInt64(stmt, pStmt, 4),
                    ColInt64(stmt, pStmt, 5),
                    ColType(stmt, pStmt, 6) == raw.SQLITE_NULL ? null : ColString(stmt, pStmt, 6),
                    dead,
                    ColInt64(stmt, pStmt, 8));
                found = true;
            }
            else if (rc != raw.SQLITE_DONE) { ThrowSqliteError(rc); }
            var resetRc = Reset(stmt, pStmt);
            if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
            healthy = wasReset = true;
            return found;
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private bool HasEarlierLiveInLane(ReadOnlySpan<byte> queueUtf8, string lane, long seq)
    {
        Borrow(HasEarlierLaneSql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            BindText(stmt, pStmt, 2, lane);
            BindInt64(stmt, pStmt, 3, seq);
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

    private void ApplyBrokerUpdates(List<BrokerUpdateEntry> updates)
    {
        Borrow(ClaimUpdateBySeqSql, out var lease);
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
                BindInt64(stmt, pStmt, 6, unchecked((long)item.BrokerSeq));
                StepDoneAndReset(stmt, pStmt, ref healthy, ref wasReset);
            }
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private bool TryDeleteAckedBroker(ReadOnlySpan<byte> queueUtf8, string id, string leaseToken, out ulong brokerSeq, out bool hadLane, out long dispatchGen)
    {
        Borrow(BrokerAckDeleteSql, out var lease);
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
            brokerSeq = 0;
            dispatchGen = 0;
            hadLane = false;
            var deleted = false;
            if (rc == raw.SQLITE_ROW)
            {
                brokerSeq = unchecked((ulong)ColInt64(stmt, pStmt, 0));
                dispatchGen = ColInt64(stmt, pStmt, 2);
                hadLane = ColType(stmt, pStmt, 1) != raw.SQLITE_NULL;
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

    private bool TryExtendLeaseBroker(ReadOnlySpan<byte> queueUtf8, string id, string leaseToken, long expires, out int attempt, out ulong brokerSeq, out long dispatchGen)
    {
        Borrow(BrokerExtendUpdateSql, out var lease);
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
            brokerSeq = 0;
            dispatchGen = 0;
            var updated = false;
            if (rc == raw.SQLITE_ROW)
            {
                attempt = (int)ColInt64(stmt, pStmt, 0);
                brokerSeq = unchecked((ulong)ColInt64(stmt, pStmt, 1));
                dispatchGen = ColInt64(stmt, pStmt, 2);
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

    private bool TryFindActiveLeaseBroker(ReadOnlySpan<byte> queueUtf8, string id, string leaseToken, out long seq, out int attempt, out bool hadLane, out ulong brokerSeq, out long dispatchGen)
    {
        Borrow(BrokerSettleFindSql, out var lease);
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
            hadLane = false;
            brokerSeq = 0;
            dispatchGen = 0;
            var found = false;
            if (rc == raw.SQLITE_ROW)
            {
                seq = ColInt64(stmt, pStmt, 0);
                attempt = (int)ColInt64(stmt, pStmt, 1);
                hadLane = ColType(stmt, pStmt, 2) != raw.SQLITE_NULL;
                brokerSeq = unchecked((ulong)ColInt64(stmt, pStmt, 3));
                dispatchGen = ColInt64(stmt, pStmt, 4);
                found = true;
            }
            else if (rc != raw.SQLITE_DONE) { ThrowSqliteError(rc); }
            var resetRc = Reset(stmt, pStmt);
            if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
            healthy = wasReset = true;
            return found;
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private void RequeueRetryJobBySeq(long seq, long due, int attempt)
    {
        Borrow(BrokerRetryRequeueBySeqSql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindInt64(stmt, pStmt, 1, seq);
            BindInt64(stmt, pStmt, 2, due);
            BindInt64(stmt, pStmt, 3, attempt);
            StepDoneAndReset(stmt, pStmt, ref healthy, ref wasReset);
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }
}
