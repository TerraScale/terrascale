using System.Buffers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using SQLitePCL;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

internal readonly partial struct QueueStore
{
    internal void Apply(Delta delta) => Apply(delta, null);

    private void Apply(Delta delta, List<string>? absent)
    {
        var s = delta.Settings;
        Span<byte> queueBuf = stackalloc byte[96];
        var queueUtf8 = EncodeAscii(s.Name, queueBuf);
        var meta = new QueueMeta(s.Version, s.Attempts, s.Visibility, s.Enqueued, s.Acknowledged, s.Deleted, Jobs: 0, Dead: 0, Leased: 0);
        if (s.Deleted)
        {
            UpsertQueueMeta(queueUtf8, in meta);
            ClearOptions(queueUtf8);
            DeleteKeysForQueue(queueUtf8);
        }
        else
        {
            var prior = LoadMeta(queueUtf8);
            meta = meta with { Jobs = prior.Jobs, Dead = prior.Dead, Leased = prior.Leased };
            UpsertQueueMeta(queueUtf8, in meta);
            if (s.Config is { } config) { SaveOptions(queueUtf8, config); }
        }
        var changes = delta.Changes;
        if (changes.Count == 0)
        {
            ApplyDedupKeys(queueUtf8, delta.DedupKeys, delta.Timestamp);
            return;
        }

        var allInsert = changes.Count <= SendQueueCommand.MaxCommitMessages;
        var simpleUniform = true;
        var hasAnyToken = false;
        for (var i = 0; i < changes.Count; i++)
        {
            var item = changes[i];
            if (item.Remove || !item.Insert || item.Created is not null || item.Error is not null || item.DeadReason is not null || item.Attempt != 0 || item.Dead)
            {
                allInsert = false;
                if (item.Insert && item.Token is not null) { hasAnyToken = true; }
            }
            else
            {
                if (item.Lane is not null || item.Due != delta.Timestamp) { simpleUniform = false; }
                if (item.Token is not null) { hasAnyToken = true; }
            }
        }

        if (allInsert)
        {
            var buffer = RentSendBuffer();
            var window = DedupWindowMs;
            try
            {
                for (var i = 0; i < changes.Count; i++)
                {
                    var item = changes[i];
                    var body = item.Body is { ValueKind: not JsonValueKind.Undefined } b ? b : EngineJson.NullElement;
                    buffer[i] = new SendEntry(item.Id, item.Due, body, item.Lane, item.Token, JsonMarshal.GetRawUtf8Value(body).Length, default, item.Tenant, item.AttemptLimit, item.Traceparent, item.GuestKey, item.Priority, item.Expires);
                    if (item.KeyExpires is { } ends) { window = ends - delta.Timestamp; }
                }
                var entries = buffer.AsSpan(0, changes.Count);
                InsertSendEntries(queueUtf8, delta.Timestamp, entries, simpleUniform);
                if (hasAnyToken) { InsertSendKeys(queueUtf8, delta.Timestamp, entries, window); }
                meta = meta with { Jobs = meta.Jobs + changes.Count };
                UpsertQueueMeta(queueUtf8, in meta);
            }
            finally { ReturnSendBuffer(buffer, changes.Count); }
            ApplyDedupKeys(queueUtf8, delta.DedupKeys, delta.Timestamp);
            MaybePruneKeys(delta.Timestamp, hasAnyToken, window);
            return;
        }

        ApplyMixedChanges(queueUtf8, delta.Timestamp, changes, hasAnyToken, absent, ref meta);
        ApplyDedupKeys(queueUtf8, delta.DedupKeys, delta.Timestamp);
    }

    private void ApplyMixedChanges(ReadOnlySpan<byte> queueUtf8, long timestamp, IReadOnlyList<Change> changes, bool hasAnyToken, List<string>? absent, ref QueueMeta meta)
    {
        StmtLease removeLease = default, insertLease = default, updateLease = default, keyLease = default;
        bool removeRented = false, insertRented = false, updateRented = false, keyRented = false;
        bool removeHealthy = false, insertHealthy = false, updateHealthy = false, keyHealthy = false;
        bool removeReset = false, insertReset = false, updateReset = false, keyReset = false;
        var expires = timestamp + DedupWindowMs;
        Span<byte> idBuf = stackalloc byte[64];
        long jobsDelta = 0, deadDelta = 0, leasedDelta = 0;

        try
        {
            for (var i = 0; i < changes.Count; i++)
            {
                var item = changes[i];
                var hasAsciiId = TryEncodeAscii(item.Id, idBuf, out var idUtf8);
                if (item.Remove)
                {
                    if (TryInspectJobState(queueUtf8, item.Id, out var wasDead, out var wasLeased))
                    {
                        jobsDelta--;
                        if (wasDead) { deadDelta--; }
                        else if (wasLeased) { leasedDelta--; }
                    }
                    else
                    {
                        absent?.Add(item.Id);
                    }
                    if (!removeRented) { Borrow(DeleteJobSql, out removeLease); removeRented = true; BindUtf8Static(removeLease.Stmt!, removeLease.StmtPtr, 1, queueUtf8); }
                    removeHealthy = removeReset = false;
                    if (hasAsciiId) { BindUtf8Static(removeLease.Stmt!, removeLease.StmtPtr, 2, idUtf8); } else { BindText(removeLease.Stmt!, removeLease.StmtPtr, 2, item.Id); }
                    StepDoneAndReset(removeLease.Stmt!, removeLease.StmtPtr, ref removeHealthy, ref removeReset);
                }
                else if (item.Insert)
                {
                    if (item.Created is not null || item.Error is not null || item.DeadReason is not null || item.Attempt != 0 || item.Dead)
                    {
                        var bodyUtf8 = item.Body is { ValueKind: not JsonValueKind.Undefined } b ? JsonMarshal.GetRawUtf8Value(b) : "null"u8;
                        if (TryInsertImportedJob(queueUtf8, item.Id, bodyUtf8, item.Created ?? timestamp, item.Due, item.Lane, item.Attempt, item.Dead, item.Error, item.DeadReason))
                        {
                            SetLabels(queueUtf8, item.Id, item.Tenant, item.AttemptLimit, item.Traceparent, item.GuestKey);
                            SetExtras(queueUtf8, item.Id, item.Priority, item.Expires);
                            jobsDelta++;
                            if (item.Dead) { deadDelta++; }
                        }
                    }
                    else
                    {
                        jobsDelta++;
                        if (!insertRented)
                        {
                            Borrow(InsertGeneralSqls[^1], out insertLease);
                            insertRented = true;
                            BindUtf8Static(insertLease.Stmt!, insertLease.StmtPtr, 1, queueUtf8);
                            BindInt64(insertLease.Stmt!, insertLease.StmtPtr, 2, timestamp);
                        }
                        insertHealthy = insertReset = false;
                        var iStmt = insertLease.Stmt!;
                        var iPtr = insertLease.StmtPtr;
                        if (hasAsciiId) { BindUtf8Static(iStmt, iPtr, 3, idUtf8); } else { BindText(iStmt, iPtr, 3, item.Id); }
                        var bodyUtf8 = item.Body is { ValueKind: not JsonValueKind.Undefined } b ? JsonMarshal.GetRawUtf8Value(b) : "null"u8;
                        BindBody(iStmt, iPtr, 4, queueUtf8, bodyUtf8);
                        BindInt64(iStmt, iPtr, 5, item.Due);
                        if (item.Lane is not null) { BindText(iStmt, iPtr, 6, item.Lane); } else { BindNull(iStmt, iPtr, 6); }
                        StepDoneAndReset(iStmt, iPtr, ref insertHealthy, ref insertReset);
                        SetLabels(queueUtf8, item.Id, item.Tenant, item.AttemptLimit, item.Traceparent, item.GuestKey);
                        SetExtras(queueUtf8, item.Id, item.Priority, item.Expires);
                        if (bodyUtf8.Length > ClearBindingsThresholdBytes) { BindNull(iStmt, iPtr, 4); }
                    }
                    if (item.Token is not null)
                    {
                        if (!keyRented)
                        {
                            Borrow(UpsertKeySql, out keyLease);
                            keyRented = true;
                            BindUtf8Static(keyLease.Stmt!, keyLease.StmtPtr, 1, queueUtf8);
                        }
                        keyHealthy = keyReset = false;
                        BindInt64(keyLease.Stmt!, keyLease.StmtPtr, 4, item.KeyExpires ?? expires);
                        BindText(keyLease.Stmt!, keyLease.StmtPtr, 2, item.Token);
                        if (hasAsciiId) { BindUtf8Static(keyLease.Stmt!, keyLease.StmtPtr, 3, idUtf8); } else { BindText(keyLease.Stmt!, keyLease.StmtPtr, 3, item.Id); }
                        StepDoneAndReset(keyLease.Stmt!, keyLease.StmtPtr, ref keyHealthy, ref keyReset);
                    }
                }
                else if (!item.Released && item.Attempt == 0 && item.Lease is null && !item.Dead)
                {
                    if (TryInspectJobState(queueUtf8, item.Id, out var wasDead, out var wasLeased))
                    {
                        if (wasDead) { deadDelta--; }
                        else if (wasLeased) { leasedDelta--; }
                    }
                    ReplaySingleJobById(queueUtf8, item.Id, item.Due);
                }
                else
                {
                    if (TryInspectJobState(queueUtf8, item.Id, out var wasDead, out var wasLeased))
                    {
                        if (wasDead && !item.Dead) { deadDelta--; }
                        else if (!wasDead && item.Dead) { deadDelta++; }
                        var nowLeased = !item.Dead && item.Lease is not null;
                        var prevLeased = !wasDead && wasLeased;
                        if (prevLeased && !nowLeased) { leasedDelta--; }
                        else if (!prevLeased && nowLeased) { leasedDelta++; }
                    }
                    if (item.Error is not null || item.DeadReason is not null || item.Dead)
                    {
                        Borrow(UpdateJobWithMetaSql, out var metaLease);
                        var metaHealthy = false;
                        var metaReset = false;
                        try
                        {
                            var mStmt = metaLease.Stmt!;
                            var mPtr = metaLease.StmtPtr;
                            BindUtf8Static(mStmt, mPtr, 1, queueUtf8);
                            BindInt64(mStmt, mPtr, 2, item.Due);
                            BindInt64(mStmt, mPtr, 3, item.Attempt);
                            if (item.Lease is not null) { BindText(mStmt, mPtr, 4, item.Lease); } else { BindNull(mStmt, mPtr, 4); }
                            BindInt64(mStmt, mPtr, 5, item.Dead ? 1L : 0L);
                            if (hasAsciiId) { BindUtf8Static(mStmt, mPtr, 6, idUtf8); } else { BindText(mStmt, mPtr, 6, item.Id); }
                            if (item.Error is not null) { BindText(mStmt, mPtr, 7, TruncateError(item.Error)!); } else { BindNull(mStmt, mPtr, 7); }
                            if (item.Dead) { BindText(mStmt, mPtr, 8, item.DeadReason ?? DeadReasonMaxAttempts); } else { BindNull(mStmt, mPtr, 8); }
                            StepDoneAndReset(mStmt, mPtr, ref metaHealthy, ref metaReset);
                        }
                        finally { metaLease.Return(metaHealthy, alreadyReset: metaReset); }
                    }
                    else
                    {
                        if (!updateRented) { Borrow(UpdateJobSql, out updateLease); updateRented = true; BindUtf8Static(updateLease.Stmt!, updateLease.StmtPtr, 1, queueUtf8); }
                        updateHealthy = updateReset = false;
                        var uStmt = updateLease.Stmt!;
                        var uPtr = updateLease.StmtPtr;
                        BindInt64(uStmt, uPtr, 2, item.Due);
                        BindInt64(uStmt, uPtr, 3, item.Attempt);
                        if (item.Lease is not null) { BindText(uStmt, uPtr, 4, item.Lease); } else { BindNull(uStmt, uPtr, 4); }
                        BindInt64(uStmt, uPtr, 5, item.Dead ? 1L : 0L);
                        if (hasAsciiId) { BindUtf8Static(uStmt, uPtr, 6, idUtf8); } else { BindText(uStmt, uPtr, 6, item.Id); }
                        StepDoneAndReset(uStmt, uPtr, ref updateHealthy, ref updateReset);
                    }
                }
            }
        }
        finally
        {
            if (removeRented) { removeLease.Return(removeHealthy, alreadyReset: removeReset); }
            if (insertRented) { insertLease.Return(insertHealthy, alreadyReset: insertReset); }
            if (updateRented) { updateLease.Return(updateHealthy, alreadyReset: updateReset); }
            if (keyRented) { keyLease.Return(keyHealthy, alreadyReset: keyReset); }
        }

        if (!meta.Deleted && (jobsDelta != 0 || deadDelta != 0 || leasedDelta != 0))
        {
            meta = meta with
            {
                Jobs = Math.Max(0, meta.Jobs + jobsDelta),
                Dead = Math.Max(0, meta.Dead + deadDelta),
                Leased = Math.Max(0, meta.Leased + leasedDelta),
            };
            UpsertQueueMeta(queueUtf8, in meta);
        }

        MaybePruneKeys(timestamp, hasAnyToken);
    }

    private QueueOutcome Send(SendQueueCommand cmd, List<PendingOp>? pending, out bool mutated)
    {
        mutated = false;
        var messages = cmd.Messages;
        if (messages is not { Count: > 0 and <= SendQueueCommand.MaxCommitMessages }) { return Invalid("Invalid number of messages in the queue commit."); }
        var count = messages.Count;
        Span<byte> queueBuf = stackalloc byte[96];
        var queueUtf8 = EncodeAscii(cmd.Queue, queueBuf);

        for (var i = 0; i < count; i++)
        {
            if (SendProblem(messages[i]) is { } problem) { return Invalid(problem); }
        }

        var options = LoadOptions(queueUtf8);
        if (count == 1 && !options.ContentDeduplication && messages[0] is { DeduplicationId: null, Tenant: null, AttemptLimit: null, Traceparent: null, HasExtras: false } single)
        {
            return SendSingleNoDedup(queueUtf8, single, single.BodyUtf8Span(), pending, out mutated);
        }

        var window = options.DeduplicationMs;
        var recordOps = pending is not null;
        var receipts = new QueueReceipt[count];
        var buffer = RentSendBuffer();
        Dictionary<string, string>? seen = null;
        StmtLease findKeyLease = default;
        bool findKeyRented = false, findKeyHealthy = false, findKeyReset = false;
        int batchCount = 0, maxUsed = 0, size = 0;
        bool chunkHasLane = false, chunkHasDelay = false, chunkHasToken = false;

        try
        {
            for (var i = 0; i < count; i++)
            {
                var item = messages[i];
                var bytes = item.BodyUtf8Span().Length;
                var rawToken = item.DeduplicationId ?? (options.ContentDeduplication ? ContentToken(item) : null);
                var token = ScopeValue(item.Tenant, rawToken);
                string? altToken = null;
                var matchedAlt = false;
                string? replaced = null;
                if (token is not null)
                {
                    seen ??= new(StringComparer.Ordinal);
                    if (!seen.TryGetValue(token, out var existing))
                    {
                        if (!findKeyRented)
                        {
                            Borrow(FindKeySql, out findKeyLease);
                            findKeyRented = true;
                            BindUtf8Static(findKeyLease.Stmt!, findKeyLease.StmtPtr, 1, queueUtf8);
                            BindInt64(findKeyLease.Stmt!, findKeyLease.StmtPtr, 3, _now);
                        }
                        findKeyHealthy = findKeyReset = false;
                        var fStmt = findKeyLease.Stmt!;
                        var fPtr = findKeyLease.StmtPtr;
                        BindText(fStmt, fPtr, 2, token);
                        var fRc = StepStmt(fStmt, fPtr);
                        if (fRc == raw.SQLITE_ROW) { existing = ColString(fStmt, fPtr, 0); }
                        else if (fRc != raw.SQLITE_DONE) { ThrowSqliteError(fRc); }
                        var fReset = Reset(fStmt, fPtr);
                        if (fReset != raw.SQLITE_OK) { ThrowSqliteError(fReset); }
                        findKeyHealthy = findKeyReset = true;
                        if (existing is null)
                        {
                            altToken = ScopeValueAlternate(item.Tenant, rawToken, _compactStorage);
                            if (altToken is not null)
                            {
                                findKeyHealthy = findKeyReset = false;
                                BindText(fStmt, fPtr, 2, altToken);
                                fRc = StepStmt(fStmt, fPtr);
                                if (fRc == raw.SQLITE_ROW) { existing = ColString(fStmt, fPtr, 0); matchedAlt = true; }
                                else if (fRc != raw.SQLITE_DONE) { ThrowSqliteError(fRc); }
                                fReset = Reset(fStmt, fPtr);
                                if (fReset != raw.SQLITE_OK) { ThrowSqliteError(fReset); }
                                findKeyHealthy = findKeyReset = true;
                            }
                        }
                        if (existing is not null) { seen[token] = existing; }
                    }
                    if (existing is not null && !item.Replaces)
                    {
                        receipts[i] = new QueueReceipt(existing, true);
                        continue;
                    }
                    if (existing is not null)
                    {
                        if (batchCount > 0)
                        {
                            CommitSend(queueUtf8, buffer.AsSpan(0, batchCount), size, !chunkHasLane && !chunkHasDelay, chunkHasToken, pending, window);
                            mutated = true;
                            batchCount = size = 0;
                            chunkHasLane = chunkHasDelay = chunkHasToken = false;
                        }
                        if (LoadJobState(queueUtf8, existing) is { Leased: false, Dead: false } waiting)
                        {
                            RemoveWaiting(queueUtf8, existing, waiting, pending);
                            mutated = true;
                            replaced = existing;
                        }
                        if (matchedAlt && altToken is not null)
                        {
                            DeleteKey(queueUtf8, altToken);
                        }
                    }
                }

                if (recordOps && (batchCount == MaxBatchMessages || (size + bytes > MaxBodyBytes && batchCount > 0)))
                {
                    CommitSend(queueUtf8, buffer.AsSpan(0, batchCount), size, !chunkHasLane && !chunkHasDelay, chunkHasToken, pending, window);
                    mutated = true;
                    batchCount = size = 0;
                    chunkHasLane = chunkHasDelay = chunkHasToken = false;
                }

                size += bytes;
                var id = FastUlid.NewString(_now);
                if (token is not null) { seen![token] = id; chunkHasToken = true; }
                var due = item.DeliverAt is { } deliverAt
                    ? Math.Max(_now, deliverAt.ToUnixTimeMilliseconds())
                    : item.DelayMs is > 0 ? _now + item.DelayMs.Value : _now;
                if (due != _now) { chunkHasDelay = true; }
                if (item.Group is not null || item.Tenant is not null || item.AttemptLimit is not null || item.Traceparent is not null || item.KeepKey || item.HasExtras) { chunkHasLane = true; }

                buffer[batchCount++] = new SendEntry(id, due, item.Body, ScopeValue(item.Tenant, item.Group), token, bytes, item.RawBodyUtf8, item.Tenant, item.AttemptLimit, item.Traceparent, item.KeepKey ? item.DeduplicationId : null, item.Priority ?? 0, item.ExpiresInMs is { } lives ? due + lives : null);
                if (batchCount > maxUsed) { maxUsed = batchCount; }
                receipts[i] = new QueueReceipt(id, false) { VisibleAt = At(due), Replaced = replaced };
            }

            if (batchCount > 0)
            {
                CommitSend(queueUtf8, buffer.AsSpan(0, batchCount), size, !chunkHasLane && !chunkHasDelay, chunkHasToken, pending, window);
                mutated = true;
            }
        }
        finally
        {
            if (findKeyRented) { findKeyLease.Return(findKeyHealthy, alreadyReset: findKeyReset); }
            ReturnSendBuffer(buffer, maxUsed);
        }

        return new QueueSent(receipts);
    }

    private string? SendProblem(QueueSend? item)
    {
        if (item is null || !item.HasBody || item.DelayMs is < 0 or > MaxDelayMs
            || (item.DeliverAt.HasValue && item.DelayMs.HasValue)
            || (item.DeliverAt is { } deliverAt && deliverAt.ToUnixTimeMilliseconds() - _now > MaxDelayMs)
            || item.Group is { Length: 0 or > 128 }
            || item.DeduplicationId is { Length: 0 or > 128 })
        {
            return "Supply a body, optional group and deduplication ID of 1–128 characters, and either delayMs or deliverAt up to 7 days ahead.";
        }
        if (item.BodyUtf8Span().Length > MaxBodyBytes) { return "Message bodies cannot exceed 256 KiB."; }
        if (item.Priority is < 0 or > QueueSend.MaxPriority) { return $"priority must be between 0 and {QueueSend.MaxPriority}."; }
        if (item.Priority is > 0 && (item.Group is not null || item.Tenant is not null)) { return "A message with a group or a tenant is delivered in order, so it cannot have a priority."; }
        if (item.ExpiresInMs is < 1000 or > MaxExpiryMs) { return "expiresInMs must be between 1,000 and 1,209,600,000 (14 days)."; }
        if (item.OnDuplicate is not (null or "ignore" or "replace")) { return "onDuplicate must be ignore or replace."; }
        return item.Replaces && item.DeduplicationId is null ? "onDuplicate replace needs a deduplicationId." : null;
    }

    private QueueSent SendSingleNoDedup(ReadOnlySpan<byte> queueUtf8, QueueSend item, ReadOnlySpan<byte> bodyUtf8, List<PendingOp>? pending, out bool mutated)
    {
        var id = FastUlid.NewString(_now);
        var due = item.DeliverAt is { } deliverAt
            ? Math.Max(_now, deliverAt.ToUnixTimeMilliseconds())
            : item.DelayMs is > 0 ? _now + item.DelayMs.Value : _now;
        var simple = item.Group is null && due == _now;
        var meta = BumpQueueEnqueued(queueUtf8, 1, needMeta: pending is not null);
        InsertSingleJob(queueUtf8, _now, id, bodyUtf8, due, item.Group, simple);
        MaybePruneKeys(_now, insertedKeys: false);
        mutated = true;
        if (pending is not null)
        {
            var payloadUtf8 = simple
                ? SerializeSingleSendDeltaFast(in meta, queueUtf8, _now, id, bodyUtf8)
                : SerializeSingleSendDeltaGeneral(in meta, queueUtf8, _now, id, due, bodyUtf8, item.Group, token: null);
            pending.Add(new PendingOp(OpLogKinds.Queue, "ts_queues", null, string.Empty, 0, payloadUtf8));
        }
        return new QueueSent([new QueueReceipt(id, false) { VisibleAt = At(due) }]);
    }

    private void CommitSend(ReadOnlySpan<byte> queueUtf8, ReadOnlySpan<SendEntry> entries, int totalBodyBytes, bool simpleUniform, bool hasAnyToken, List<PendingOp>? pending, long keyWindowMs)
    {
        var meta = BumpQueueEnqueued(queueUtf8, entries.Length, needMeta: pending is not null);
        if (simpleUniform && !hasAnyToken) { InsertRows(queueUtf8, _now, entries, true); }
        else { InsertSendEntries(queueUtf8, _now, entries, simpleUniform); }
        if (hasAnyToken) { InsertSendKeys(queueUtf8, _now, entries, keyWindowMs); }
        MaybePruneKeys(_now, hasAnyToken, keyWindowMs);
        if (pending is not null)
        {
            var payloadUtf8 = simpleUniform && !hasAnyToken
                ? SerializeSendDeltaFast(in meta, queueUtf8, _now, entries, totalBodyBytes)
                : SerializeSendDeltaFastGeneral(in meta, queueUtf8, _now, entries, totalBodyBytes, hasAnyToken && keyWindowMs != DedupWindowMs ? _now + keyWindowMs : null);
            pending.Add(new PendingOp(OpLogKinds.Queue, "ts_queues", null, string.Empty, 0, payloadUtf8));
        }
    }

    private unsafe void InsertSingleJob(ReadOnlySpan<byte> queueUtf8, long timestamp, string id, ReadOnlySpan<byte> bodyUtf8, long due, string? lane, bool simple)
    {
        Borrow(simple ? InsertSimpleSqls[^1] : InsertGeneralSqls[^1], out var lease);
        var healthy = false;
        var wasReset = false;
        Span<byte> idBuf = stackalloc byte[64];
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            BindInt64(stmt, pStmt, 2, timestamp);
            if (TryEncodeAscii(id, idBuf, out var idUtf8)) { BindUtf8Static(stmt, pStmt, 3, idUtf8); } else { BindText(stmt, pStmt, 3, id); }
            if (!simple)
            {
                BindInt64(stmt, pStmt, 5, due);
                if (lane is not null) { BindText(stmt, pStmt, 6, lane); } else { BindNull(stmt, pStmt, 6); }
            }
            if (TryEncodeBody(queueUtf8, bodyUtf8, out var compressed))
            {
                BindBlob(stmt, pStmt, 4, compressed);
                StepDoneAndReset(stmt, pStmt, ref healthy, ref wasReset);
            }
            else
            {
                fixed (byte* _ = bodyUtf8)
                {
                    BindUtf8Static(stmt, pStmt, 4, bodyUtf8);
                    StepDoneAndReset(stmt, pStmt, ref healthy, ref wasReset);
                }
            }
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private void InsertSendEntries(ReadOnlySpan<byte> queueUtf8, long timestamp, ReadOnlySpan<SendEntry> entries, bool simpleUniform)
    {
        bool prioritized = false, expiring = false, tenants = false, labels = false;
        foreach (ref readonly var item in entries)
        {
            prioritized |= item.Priority > 0;
            expiring |= item.Expires is not null;
            tenants |= item.Tenant is not null;
            labels |= item.AttemptLimit is not null || item.Traceparent is not null || item.GuestKey is not null;
        }
        if (prioritized) { EnablePriority(queueUtf8); }
        if (tenants) { EnsureLabelIndexes(); }
        labels |= tenants;
        var extras = prioritized || expiring || labels;
        InsertRows(queueUtf8, timestamp, entries, simpleUniform && !extras, extras, labels);
    }

    private void InsertRows(ReadOnlySpan<byte> queueUtf8, long timestamp, ReadOnlySpan<SendEntry> entries, bool simpleUniform, bool extras = false, bool labels = false)
    {
        var sqls = labels ? InsertWithLabelsSqls : extras ? InsertWithExtrasSqls : simpleUniform ? InsertSimpleSqls : InsertGeneralSqls;
        var queueDictId = EnsureQueueDictForBatch(queueUtf8, entries);
        var offset = 0;
        var remaining = entries.Length;
        Span<byte> idBuf = stackalloc byte[64];
        var scratch = GetBindScratch();
        for (var c = 0; c < ChunkSizes.Length && remaining > 0; c++)
        {
            var chunkSize = ChunkSizes[c];
            if (remaining < chunkSize) { continue; }
            var repeats = remaining / chunkSize;
            Borrow(sqls[c], out var lease);
            var healthy = false;
            var wasReset = false;
            var maxChunkBytes = 0;
            var usedTransient = false;
            try
            {
                var stmt = lease.Stmt!;
                var pStmt = lease.StmtPtr;
                BindUtf8Static(stmt, pStmt, 1, queueUtf8);
                BindInt64(stmt, pStmt, 2, timestamp);
                for (var r = 0; r < repeats; r++)
                {
                    healthy = wasReset = false;
                    var p = 3;
                    var chunkBytes = 0;
                    if (pStmt != 0)
                    {
                        var scratchPos = 0;
                        for (var i = 0; i < chunkSize; i++)
                        {
                            ref readonly var entry = ref entries[offset + i];
                            if (scratchPos + entry.Id.Length <= scratch.Length
                                && Ascii.FromUtf16(entry.Id, scratch.AsSpan(scratchPos, entry.Id.Length), out var idLen) == OperationStatus.Done)
                            {
                                _ = NativeSqlite.BindUtf8Static(pStmt, p, scratch.AsSpan(scratchPos, idLen));
                                scratchPos += idLen;
                            }
                            else
                            {
                                _ = NativeSqlite.BindUtf8(pStmt, p, EncodeAscii(entry.Id, idBuf));
                                usedTransient = true;
                            }

                            var bodyUtf8 = entry.BodyUtf8Span();
                            if (TryEncodeBodyWithDict(bodyUtf8, queueDictId, out var compressed))
                            {
                                _ = NativeSqlite.BindBlob(pStmt, p + 1, compressed);
                                usedTransient = true;
                            }
                            else if (scratchPos + bodyUtf8.Length <= scratch.Length)
                            {
                                bodyUtf8.CopyTo(scratch.AsSpan(scratchPos));
                                _ = NativeSqlite.BindUtf8Static(pStmt, p + 1, scratch.AsSpan(scratchPos, bodyUtf8.Length));
                                scratchPos += bodyUtf8.Length;
                            }
                            else
                            {
                                _ = NativeSqlite.BindUtf8(pStmt, p + 1, bodyUtf8);
                                usedTransient = true;
                            }

                            chunkBytes += entry.BodyBytes;
                            if (simpleUniform) { p += 2; }
                            else
                            {
                                _ = NativeSqlite.BindInt64(pStmt, p + 2, entry.Due);
                                if (entry.Lane is not null)
                                {
                                    var maxLaneBytes = Encoding.UTF8.GetMaxByteCount(entry.Lane.Length);
                                    if (scratchPos + maxLaneBytes <= scratch.Length)
                                    {
                                        var laneLen = Encoding.UTF8.GetBytes(entry.Lane, scratch.AsSpan(scratchPos));
                                        _ = NativeSqlite.BindUtf8Static(pStmt, p + 3, scratch.AsSpan(scratchPos, laneLen));
                                        scratchPos += laneLen;
                                    }
                                    else
                                    {
                                        _ = NativeSqlite.BindText(pStmt, p + 3, entry.Lane);
                                        usedTransient = true;
                                    }
                                }
                                else { _ = NativeSqlite.BindNull(pStmt, p + 3); }
                                p += 4;
                                if (extras) { BindExtras(stmt, pStmt, ref p, in entry, labels); }
                            }
                        }
                    }
                    else
                    {
                        usedTransient = true;
                        for (var i = 0; i < chunkSize; i++)
                        {
                            ref readonly var entry = ref entries[offset + i];
                            BindUtf8(stmt, pStmt, p, EncodeAscii(entry.Id, idBuf));
                            BindBodyWithDict(stmt, pStmt, p + 1, entry.BodyUtf8Span(), queueDictId);
                            chunkBytes += entry.BodyBytes;
                            if (simpleUniform) { p += 2; }
                            else
                            {
                                BindInt64(stmt, pStmt, p + 2, entry.Due);
                                if (entry.Lane is not null) { BindText(stmt, pStmt, p + 3, entry.Lane); } else { BindNull(stmt, pStmt, p + 3); }
                                p += 4;
                                if (extras) { BindExtras(stmt, pStmt, ref p, in entry, labels); }
                            }
                        }
                    }
                    if (chunkBytes > maxChunkBytes) { maxChunkBytes = chunkBytes; }
                    StepDoneAndReset(stmt, pStmt, ref healthy, ref wasReset);
                    offset += chunkSize;
                }
                if (usedTransient && maxChunkBytes > ClearBindingsThresholdBytes) { _ = ClearBindings(stmt, pStmt); }
            }
            finally { lease.Return(healthy, alreadyReset: wasReset); }
            remaining -= repeats * chunkSize;
        }
    }

    private static void BindExtras(sqlite3_stmt stmt, nint pStmt, ref int p, in SendEntry entry, bool labels)
    {
        BindInt64(stmt, pStmt, p++, entry.Priority);
        if (entry.Expires is { } expires) { BindInt64(stmt, pStmt, p++, expires); }
        else { BindNull(stmt, pStmt, p++); }
        if (!labels) { return; }
        BindText(stmt, pStmt, p++, entry.Tenant ?? string.Empty);
        if (entry.AttemptLimit is { } limit) { BindInt64(stmt, pStmt, p++, limit); }
        else { BindNull(stmt, pStmt, p++); }
        BindOptional(stmt, pStmt, p++, entry.Traceparent);
        BindOptional(stmt, pStmt, p++, entry.GuestKey);
    }

    private void InsertSendKeys(ReadOnlySpan<byte> queueUtf8, long timestamp, ReadOnlySpan<SendEntry> entries, long keyWindowMs)
    {
        Borrow(UpsertKeySql, out var lease);
        var healthy = false;
        var wasReset = false;
        var expires = timestamp + keyWindowMs;
        Span<byte> idBuf = stackalloc byte[64];
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            BindInt64(stmt, pStmt, 4, expires);
            for (var i = 0; i < entries.Length; i++)
            {
                ref readonly var entry = ref entries[i];
                if (entry.Token is null) { continue; }
                healthy = wasReset = false;
                BindText(stmt, pStmt, 2, entry.Token);
                if (TryEncodeAscii(entry.Id, idBuf, out var idUtf8)) { BindUtf8Static(stmt, pStmt, 3, idUtf8); } else { BindText(stmt, pStmt, 3, entry.Id); }
                StepDoneAndReset(stmt, pStmt, ref healthy, ref wasReset);
            }
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private void DeleteKey(ReadOnlySpan<byte> queueUtf8, string token)
    {
        Borrow(DeleteKeySql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            BindText(stmt, pStmt, 2, token);
            StepDoneAndReset(stmt, pStmt, ref healthy, ref wasReset);
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }
}
