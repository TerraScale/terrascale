using SQLitePCL;
using TerraScale.Engine.Replication;

namespace TerraScale.Engine;

internal readonly partial struct QueueStore
{
    internal QueueReceiveBatchResult ReceiveBatch(string queue, IReadOnlyList<ReceiveQueueBatchItem> items, List<PendingOp>? pending, out bool mutated)
    {
        mutated = false;
        if (!ValidName(queue)) { return Invalid("Use a queue name of 1–96 letters, digits, underscores, colons or hyphens."); }
        if (items.Count == 0) { return new ReceiveQueueBatchOutcome([]); }
        var totalLimit = 0;
        var rawBodyOnly = true;
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item.Limit is < 1 or > 100 || item.VisibilitySeconds is < 1 or > 3600)
            {
                return Invalid("Use a limit of 1–100 and visibility of 1–3600 seconds.");
            }
            totalLimit += item.Limit;
            rawBodyOnly &= item.RawBodyOnly;
        }
        if (totalLimit > MaxBatchMessages) { totalLimit = MaxBatchMessages; }

        EnsureSchema();
        Span<byte> queueBuf = stackalloc byte[96];
        var queueUtf8 = EncodeAscii(queue, queueBuf);
        var meta = LoadMeta(queueUtf8);
        var results = new QueueReceived[items.Count];
        if (meta.Version == 0 || meta.Deleted)
        {
            for (var i = 0; i < results.Length; i++) { results[i] = new QueueReceived([]); }
            return new ReceiveQueueBatchOutcome(results);
        }

        var deliveries = new List<QueueDelivery>?[items.Count];
        var callerBytes = new long[items.Count];
        var callerExpires = new long[items.Count];
        var callerExpiresAt = new DateTimeOffset[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            var exp = _now + (items[i].VisibilitySeconds ?? meta.Visibility) * 1000L;
            callerExpires[i] = exp;
            callerExpiresAt[i] = At(exp);
        }

        var updates = RentUpdateBuffer(totalLimit);
        var deadLettered = 0;
        var leasesExpired = 0;
        var assigned = 0;
        var callerIdx = 0;
        var rounds = 0;
        var hitByteCap = false;
        long totalBytes = 0;
        const long MaxGroupReceiveBytes = 8L * 1024 * 1024;

        try
        {
            while (true)
            {
                updates.Clear();
                var fetchLimit = totalLimit - assigned;
                if (fetchLimit <= 0) { break; }
                var candidates = ReadReceiveCandidates(queueUtf8, fetchLimit, rawBodyOnly: rawBodyOnly);
                long newlyLeased = 0, roundDead = 0;
                for (var i = 0; i < candidates.Count; i++)
                {
                    var c = candidates[i];
                    if (c.HadLease && c.Attempt >= (c.AttemptLimit ?? meta.Attempts))
                    {
                        updates.Add(new UpdateEntry(c.Seq, c.Id, _now, c.Attempt, null, true));
                        deadLettered++;
                        roundDead++;
                        leasesExpired++;
                        continue;
                    }
                    while (callerIdx < items.Count && (deliveries[callerIdx]?.Count ?? 0) >= items[callerIdx].Limit)
                    {
                        callerIdx++;
                    }
                    if (callerIdx >= items.Count) { break; }
                    if (totalBytes + c.BodyUtf8.Length > MaxGroupReceiveBytes && assigned > 0)
                    {
                        hitByteCap = true;
                        break;
                    }
                    var currentList = deliveries[callerIdx];
                    if (callerBytes[callerIdx] + c.BodyUtf8.Length > 4L * 1024 * 1024 && currentList is { Count: > 0 })
                    {
                        callerIdx++;
                        if (callerIdx >= items.Count) { break; }
                    }
                    callerBytes[callerIdx] += c.BodyUtf8.Length;
                    totalBytes += c.BodyUtf8.Length;
                    if (c.HadLease) { leasesExpired++; }
                    else { newlyLeased++; }
                    var item = items[callerIdx];
                    var leaseToken = NewLease();
                    updates.Add(new UpdateEntry(c.Seq, c.Id, callerExpires[callerIdx], c.Attempt + 1, leaseToken, false));
                    var body = item.RawBodyOnly ? EngineJson.NullElement : ParseBody(c.BodyUtf8);
                    var rawBody = item.RawBodyOnly ? c.BodyUtf8 : null;
                    (deliveries[callerIdx] ??= new List<QueueDelivery>(item.Limit)).Add(
                        new QueueDelivery(c.Id, body, GroupName(c.Tenant, c.Lane), c.Attempt + 1, At(c.Created), leaseToken, callerExpiresAt[callerIdx], rawBody, c.Due) { Tenant = c.Tenant, MaxAttempts = c.AttemptLimit ?? meta.Attempts, Traceparent = c.Traceparent, Key = c.Key, LastError = c.LastError });
                    assigned++;
                }

                if (updates.Count == 0) { break; }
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
                if (hitByteCap || rounds >= 32 || roundDead == 0 || assigned >= totalLimit) { break; }
            }

            var hasEmpty = assigned < items.Count;
            var moreReady = rounds >= 32 && hasEmpty;
            DateTimeOffset? nextDue = null;
            if (hasEmpty)
            {
                for (var i = 0; i < items.Count; i++)
                {
                    if (deliveries[i] is not { Count: > 0 })
                    {
                        nextDue = moreReady ? At(_now) : ReadNextDue(queueUtf8);
                        break;
                    }
                }
            }
            for (var i = 0; i < items.Count; i++)
            {
                results[i] = deliveries[i] is { Count: > 0 } list
                    ? new QueueReceived(list, DeadLettered: i == 0 ? deadLettered : 0, LeasesExpired: i == 0 ? leasesExpired : 0, MoreReady: moreReady && list.Count == 0)
                    : new QueueReceived([], nextDue, DeadLettered: i == 0 ? deadLettered : 0, LeasesExpired: i == 0 ? leasesExpired : 0, MoreReady: moreReady);
            }
            return new ReceiveQueueBatchOutcome(results, nextDue, deadLettered, leasesExpired, moreReady);
        }
        finally { ReturnUpdateBuffer(updates); }
    }

    internal QueueAckBatchResult AckBatch(string queue, IReadOnlyList<AckQueueBatchItem> items, List<PendingOp>? pending, out bool mutated)
    {
        mutated = false;
        if (!ValidName(queue)) { return Invalid("Use a queue name of 1–96 letters, digits, underscores, colons or hyphens."); }
        if (items.Count == 0 || items.Count > MaxBatchMessages) { return Invalid("Invalid number of acknowledgements in the queue commit."); }

        EnsureSchema();
        Span<byte> queueBuf = stackalloc byte[96];
        Span<byte> idBuf = stackalloc byte[64];
        Span<byte> leaseBuf = stackalloc byte[64];
        var queueUtf8 = EncodeAscii(queue, queueBuf);
        var outcomes = new QueueOutcome[items.Count];
        List<string>? removedIds = pending is not null ? new List<string>(items.Count) : null;
        var acked = 0;

        Borrow(AckDeleteSql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            BindInt64(stmt, pStmt, 4, _now);
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (string.IsNullOrEmpty(item.Id) || string.IsNullOrEmpty(item.Lease))
                {
                    outcomes[i] = Invalid("Supply a message ID and lease.");
                    continue;
                }
                healthy = wasReset = false;
                if (TryEncodeAscii(item.Id, idBuf, out var idUtf8)) { BindUtf8Static(stmt, pStmt, 2, idUtf8); } else { BindText(stmt, pStmt, 2, item.Id); }
                if (TryEncodeAscii(item.Lease, leaseBuf, out var leaseUtf8)) { BindUtf8Static(stmt, pStmt, 3, leaseUtf8); } else { BindText(stmt, pStmt, 3, item.Lease); }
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
                if (deleted)
                {
                    outcomes[i] = new QueueMutation(item.Id);
                    removedIds?.Add(item.Id);
                    acked++;
                }
                else
                {
                    outcomes[i] = new QueueFailure(409, "lease_lost", "The message lease is no longer active.");
                }
            }
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }

        if (acked > 0)
        {
            QueueMeta next = default;
            if (pending is not null)
            {
                Borrow(BumpQueueAckBatchSql, out var metaLease);
                var metaHealthy = false;
                var metaReset = false;
                try
                {
                    var mStmt = metaLease.Stmt!;
                    var mPtr = metaLease.StmtPtr;
                    BindUtf8Static(mStmt, mPtr, 1, queueUtf8);
                    BindInt64(mStmt, mPtr, 2, acked);
                    next = ReadReturningMeta(mStmt, mPtr, ref metaHealthy, ref metaReset);
                }
                finally { metaLease.Return(metaHealthy, alreadyReset: metaReset); }
                pending.Add(new PendingOp(OpLogKinds.Queue, "ts_queues", null, string.Empty, 0,
                    SerializeRemoveBatchDeltaWriter(in next, queueUtf8, _now, removedIds!)));
            }
            else
            {
                Borrow(BumpQueueAckBatchNoRetSql, out var metaLease);
                var metaHealthy = false;
                var metaReset = false;
                try
                {
                    var mStmt = metaLease.Stmt!;
                    var mPtr = metaLease.StmtPtr;
                    BindUtf8Static(mStmt, mPtr, 1, queueUtf8);
                    BindInt64(mStmt, mPtr, 2, acked);
                    StepDoneAndReset(mStmt, mPtr, ref metaHealthy, ref metaReset);
                }
                finally { metaLease.Return(metaHealthy, alreadyReset: metaReset); }
            }
            MaybePruneKeys(_now, insertedKeys: false);
            mutated = true;
        }

        return new AckQueueBatchOutcome(outcomes, acked);
    }
}
