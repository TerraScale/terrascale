using System.Buffers.Text;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SQLitePCL;
using TerraScale.Engine.Replication;

namespace TerraScale.Engine;

internal sealed partial class QueueStore
{
    private const string ReceiveSelectSql = $"""
        SELECT j.id,j.body,j.lane,j.attempt,j.created,j.lease FROM _ts_jobs j
        WHERE j.queue=?1 AND j.dead=0 AND j.due<=?2 AND {Head}
        ORDER BY j.due,j.seq LIMIT ?3
        """;

    private const string ReceiveNextDueSql = $"""
        SELECT j.due FROM _ts_jobs j WHERE j.queue=?1 AND j.dead=0 AND {Head} ORDER BY j.due LIMIT 1
        """;

    private const string AckDeleteSql = "DELETE FROM _ts_jobs WHERE queue=?1 AND id=?2 AND lease=?3 AND due>?4 AND dead=0 RETURNING 1";
    private const string ExtendUpdateSql = "UPDATE _ts_jobs SET due=?5 WHERE queue=?1 AND id=?2 AND lease=?3 AND due>?4 AND dead=0 RETURNING attempt";
    private const string SettleFindSql = "SELECT attempt FROM _ts_jobs WHERE queue=?1 AND id=?2 AND lease=?3 AND due>?4 AND dead=0";

    private const string DeadSelectSql = """
        SELECT id,body,lane,attempt,created FROM _ts_jobs
        WHERE queue=?1 AND (dead=1 OR (lease IS NOT NULL AND due<=?2 AND attempt>=?3))
        ORDER BY due,seq LIMIT 100
        """;

    private const string ReplayFindSql = """
        SELECT 1 FROM _ts_jobs WHERE queue=?1 AND id=?2
            AND (dead=1 OR (lease IS NOT NULL AND due<=?3 AND attempt>=?4))
        """;

    private readonly record struct UpdateEntry(string Id, long Due, int Attempt, string? Lease, bool Dead);

    private static string NewLease()
    {
        Span<byte> rawBytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(rawBytes);
        return Convert.ToHexStringLower(rawBytes);
    }

    private QueueOutcome Receive(ReceiveQueueCommand cmd, List<PendingOp> pending)
    {
        if (cmd.Limit is < 1 or > 100 || cmd.VisibilitySeconds is < 1 or > 3600) { return Invalid("Use a limit of 1–100 and visibility of 1–3600 seconds."); }
        Span<byte> queueBuf = stackalloc byte[96];
        var queueUtf8 = EncodeAscii(cmd.Queue, queueBuf);
        if (cmd.WaitOnly) { return new QueueReceived([], ReadNextDue(queueUtf8)); }
        var s = Load(cmd.Queue, queueUtf8);
        if (s.Version == 0) { return new QueueReceived([]); }
        var expires = _now + (cmd.VisibilitySeconds ?? s.Visibility) * 1000L;
        var expiresAt = At(expires);
        List<QueueDelivery> messages = new(cmd.Limit);
        List<UpdateEntry> updates = new(cmd.Limit);
        var bytes = 0L;

        while (true)
        {
            updates.Clear();
            Rent(ReceiveSelectSql, out var lease);
            var healthy = false;
            var wasReset = false;
            try
            {
                var stmt = lease.Stmt!;
                var pStmt = lease.StmtPtr;
                BindUtf8(stmt, pStmt, 1, queueUtf8);
                BindInt64(stmt, pStmt, 2, _now);
                BindInt64(stmt, pStmt, 3, cmd.Limit);
                while (true)
                {
                    var rc = Step(stmt, pStmt);
                    if (rc == raw.SQLITE_DONE) { break; }
                    if (rc != raw.SQLITE_ROW) { ThrowSqliteError(rc); }
                    var id = ColString(stmt, pStmt, 0);
                    var attempt = (int)ColInt64(stmt, pStmt, 3);
                    if (ColType(stmt, pStmt, 5) != raw.SQLITE_NULL && attempt >= s.Attempts)
                    {
                        updates.Add(new UpdateEntry(id, _now, attempt, null, true));
                        continue;
                    }
                    var bodyUtf8 = ColTextSpan(stmt, pStmt, 1);
                    bytes += bodyUtf8.Length;
                    if (bytes > 4 * 1024 * 1024) { break; }
                    var leaseToken = NewLease();
                    var lane = ColType(stmt, pStmt, 2) == raw.SQLITE_NULL ? null : ColString(stmt, pStmt, 2);
                    var created = ColInt64(stmt, pStmt, 4);
                    updates.Add(new UpdateEntry(id, expires, attempt + 1, leaseToken, false));
                    messages.Add(new QueueDelivery(id, ParseBody(bodyUtf8), lane, attempt + 1, At(created), leaseToken, expiresAt));
                }
                var resetRc = Reset(stmt, pStmt);
                if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
                healthy = wasReset = true;
            }
            finally { lease.Return(healthy, alreadyReset: wasReset); }

            if (updates.Count == 0) { break; }
            s = BumpQueue(BumpQueueVersionSql, cmd.Queue, queueUtf8);
            ApplyUpdateBatch(queueUtf8, updates);
            MaybePruneKeys(_now, insertedKeys: false);
            pending.Add(new PendingOp(OpLogKinds.Queue, "ts_queues", null, string.Empty, 0, SerializeUpdateBatchDelta(s, queueUtf8, _now, updates)));
            if (messages.Count != 0) { return new QueueReceived(messages); }
            if (pending.Count >= 32) { return new QueueReceived([], At(_now)); }
        }

        return new QueueReceived([], ReadNextDue(queueUtf8));
    }

    private DateTimeOffset? ReadNextDue(ReadOnlySpan<byte> queueUtf8)
    {
        Rent(ReceiveNextDueSql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8(stmt, pStmt, 1, queueUtf8);
            var rc = Step(stmt, pStmt);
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

    private void ApplyUpdateBatch(ReadOnlySpan<byte> queueUtf8, List<UpdateEntry> updates)
    {
        Rent(UpdateJobSql, out var lease);
        var healthy = false;
        var wasReset = false;
        Span<byte> idBuf = stackalloc byte[64];
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8(stmt, pStmt, 1, queueUtf8);
            for (var i = 0; i < updates.Count; i++)
            {
                var item = updates[i];
                healthy = wasReset = false;
                BindInt64(stmt, pStmt, 2, item.Due);
                BindInt64(stmt, pStmt, 3, item.Attempt);
                if (item.Lease is not null) { BindText(stmt, pStmt, 4, item.Lease); } else { BindNull(stmt, pStmt, 4); }
                BindInt64(stmt, pStmt, 5, item.Dead ? 1L : 0L);
                BindUtf8(stmt, pStmt, 6, EncodeAscii(item.Id, idBuf));
                StepDoneAndReset(stmt, pStmt, ref healthy, ref wasReset);
            }
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private void UpdateSingleJob(ReadOnlySpan<byte> queueUtf8, string id, long due, int attempt, string? leaseToken, bool dead)
    {
        Rent(UpdateJobSql, out var lease);
        var healthy = false;
        var wasReset = false;
        Span<byte> idBuf = stackalloc byte[64];
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8(stmt, pStmt, 1, queueUtf8);
            BindInt64(stmt, pStmt, 2, due);
            BindInt64(stmt, pStmt, 3, attempt);
            if (leaseToken is not null) { BindText(stmt, pStmt, 4, leaseToken); } else { BindNull(stmt, pStmt, 4); }
            BindInt64(stmt, pStmt, 5, dead ? 1L : 0L);
            BindUtf8(stmt, pStmt, 6, EncodeAscii(id, idBuf));
            StepDoneAndReset(stmt, pStmt, ref healthy, ref wasReset);
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private QueueOutcome Settle(SettleQueueCommand cmd, List<PendingOp> pending)
    {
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
            var next = BumpQueue(BumpQueueAckSql, cmd.Queue, queueUtf8);
            MaybePruneKeys(_now, insertedKeys: false);
            pending.Add(new PendingOp(OpLogKinds.Queue, "ts_queues", null, string.Empty, 0, SerializeSingleRemoveDelta(next, queueUtf8, _now, cmd.Id)));
            return new QueueMutation(cmd.Id);
        }

        if (cmd.Action == "extend")
        {
            var visibility = cmd.VisibilitySeconds ?? Load(cmd.Queue, queueUtf8).Visibility;
            var expires = _now + visibility * 1000L;
            if (!TryExtendLease(queueUtf8, cmd.Id, cmd.Lease, expires, out var extendAttempt)) { return new QueueFailure(409, "lease_lost", "The message lease is no longer active."); }
            var next = BumpQueue(BumpQueueVersionSql, cmd.Queue, queueUtf8);
            MaybePruneKeys(_now, insertedKeys: false);
            pending.Add(new PendingOp(OpLogKinds.Queue, "ts_queues", null, string.Empty, 0,
                SerializeSingleUpdateDelta(next, queueUtf8, _now, cmd.Id, expires, extendAttempt, cmd.Lease, dead: false)));
            return new QueueMutation(cmd.Id, At(expires));
        }

        var s = Load(cmd.Queue, queueUtf8);
        if (!TryFindActiveLease(queueUtf8, cmd.Id, cmd.Lease, out var attempt)) { return new QueueFailure(409, "lease_lost", "The message lease is no longer active."); }
        var exhausted = attempt >= s.Attempts;
        var cap = Math.Min(300000, 1000 << Math.Min(9, attempt - 1));
        var delay = exhausted ? 0 : cmd.DelayMs ?? Random.Shared.Next(cap / 2, cap + 1);
        var due = _now + delay;
        var updated = BumpQueue(BumpQueueVersionSql, cmd.Queue, queueUtf8);
        UpdateSingleJob(queueUtf8, cmd.Id, due, attempt, leaseToken: null, dead: exhausted);
        MaybePruneKeys(_now, insertedKeys: false);
        pending.Add(new PendingOp(OpLogKinds.Queue, "ts_queues", null, string.Empty, 0,
            SerializeSingleUpdateDelta(updated, queueUtf8, _now, cmd.Id, due, attempt, lease: null, dead: exhausted)));
        return new QueueMutation(cmd.Id);
    }

    private bool TryDeleteAcked(ReadOnlySpan<byte> queueUtf8, string id, string leaseToken)
    {
        Rent(AckDeleteSql, out var lease);
        var healthy = false;
        var wasReset = false;
        Span<byte> idBuf = stackalloc byte[64];
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8(stmt, pStmt, 1, queueUtf8);
            BindUtf8(stmt, pStmt, 2, EncodeAscii(id, idBuf));
            BindText(stmt, pStmt, 3, leaseToken);
            BindInt64(stmt, pStmt, 4, _now);
            var rc = Step(stmt, pStmt);
            var deleted = false;
            if (rc == raw.SQLITE_ROW)
            {
                deleted = true;
                var doneRc = Step(stmt, pStmt);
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
        Rent(ExtendUpdateSql, out var lease);
        var healthy = false;
        var wasReset = false;
        Span<byte> idBuf = stackalloc byte[64];
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8(stmt, pStmt, 1, queueUtf8);
            BindUtf8(stmt, pStmt, 2, EncodeAscii(id, idBuf));
            BindText(stmt, pStmt, 3, leaseToken);
            BindInt64(stmt, pStmt, 4, _now);
            BindInt64(stmt, pStmt, 5, expires);
            var rc = Step(stmt, pStmt);
            attempt = 0;
            var updated = false;
            if (rc == raw.SQLITE_ROW)
            {
                attempt = (int)ColInt64(stmt, pStmt, 0);
                updated = true;
                var doneRc = Step(stmt, pStmt);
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

    private bool TryFindActiveLease(ReadOnlySpan<byte> queueUtf8, string id, string leaseToken, out int attempt)
    {
        Rent(SettleFindSql, out var lease);
        var healthy = false;
        var wasReset = false;
        Span<byte> idBuf = stackalloc byte[64];
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8(stmt, pStmt, 1, queueUtf8);
            BindUtf8(stmt, pStmt, 2, EncodeAscii(id, idBuf));
            BindText(stmt, pStmt, 3, leaseToken);
            BindInt64(stmt, pStmt, 4, _now);
            var rc = Step(stmt, pStmt);
            attempt = 0;
            var found = false;
            if (rc == raw.SQLITE_ROW) { attempt = (int)ColInt64(stmt, pStmt, 0); found = true; }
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
        var s = Load(name, queueUtf8);
        Rent(DeadSelectSql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8(stmt, pStmt, 1, queueUtf8);
            BindInt64(stmt, pStmt, 2, _now);
            BindInt64(stmt, pStmt, 3, s.Attempts);
            List<QueueDeadMessage> messages = [];
            while (true)
            {
                var rc = Step(stmt, pStmt);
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

    private void ReplaySingleJob(ReadOnlySpan<byte> queueUtf8, string id, long due)
    {
        Rent(ReplayJobSql, out var lease);
        var healthy = false;
        var wasReset = false;
        Span<byte> idBuf = stackalloc byte[64];
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8(stmt, pStmt, 1, queueUtf8);
            BindInt64(stmt, pStmt, 2, due);
            BindUtf8(stmt, pStmt, 3, EncodeAscii(id, idBuf));
            StepDoneAndReset(stmt, pStmt, ref healthy, ref wasReset);
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private QueueOutcome Replay(ReplayQueueCommand cmd, List<PendingOp> pending)
    {
        Span<byte> queueBuf = stackalloc byte[96];
        var queueUtf8 = EncodeAscii(cmd.Queue, queueBuf);
        var s = Load(cmd.Queue, queueUtf8);
        if (!ExistsDeadLetter(queueUtf8, cmd.Id, s.Attempts)) { return new QueueFailure(404, "message_not_found", "No dead letter matches that message ID."); }
        var next = BumpQueue(BumpQueueVersionSql, cmd.Queue, queueUtf8);
        ReplaySingleJob(queueUtf8, cmd.Id, _now);
        MaybePruneKeys(_now, insertedKeys: false);
        pending.Add(new PendingOp(OpLogKinds.Queue, "ts_queues", null, string.Empty, 0,
            SerializeSingleUpdateDelta(next, queueUtf8, _now, cmd.Id, _now, attempt: 0, lease: null, dead: false)));
        return new QueueMutation(cmd.Id);
    }

    private bool ExistsDeadLetter(ReadOnlySpan<byte> queueUtf8, string id, int maxAttempts)
    {
        Rent(ReplayFindSql, out var lease);
        var healthy = false;
        var wasReset = false;
        Span<byte> idBuf = stackalloc byte[64];
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8(stmt, pStmt, 1, queueUtf8);
            BindUtf8(stmt, pStmt, 2, EncodeAscii(id, idBuf));
            BindInt64(stmt, pStmt, 3, _now);
            BindInt64(stmt, pStmt, 4, maxAttempts);
            var rc = Step(stmt, pStmt);
            if (rc != raw.SQLITE_ROW && rc != raw.SQLITE_DONE) { ThrowSqliteError(rc); }
            var found = rc == raw.SQLITE_ROW;
            var resetRc = Reset(stmt, pStmt);
            if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
            healthy = wasReset = true;
            return found;
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private QueueOutcome Configure(ConfigureQueueCommand cmd, List<PendingOp> pending)
    {
        if (cmd.VisibilitySeconds is < 1 or > 3600 || cmd.MaxAttempts is < 1 or > 100) { return Invalid("Use 1–100 attempts and a visibility timeout of 1–3600 seconds."); }
        Span<byte> queueBuf = stackalloc byte[96];
        var queueUtf8 = EncodeAscii(cmd.Queue, queueBuf);
        var s = Load(cmd.Queue, queueUtf8);
        var next = s with { Version = s.Version + 1, Attempts = cmd.MaxAttempts ?? s.Attempts, Visibility = cmd.VisibilitySeconds ?? s.Visibility };
        UpsertQueueMeta(queueUtf8, next);
        pending.Add(new PendingOp(OpLogKinds.Queue, "ts_queues", null, string.Empty, 0, SerializeEmptyDelta(next, queueUtf8, _now)));
        return Stats(cmd.Queue).Queues[0];
    }

    private QueueList Stats(string? queue)
    {
        Rent(queue is null ? StatsAllSql : StatsOneSql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindInt64(stmt, pStmt, 1, _now);
            if (queue is not null)
            {
                Span<byte> queueBuf = stackalloc byte[96];
                BindUtf8(stmt, pStmt, 2, EncodeAscii(queue, queueBuf));
            }
            List<QueueStats> list = [];
            while (true)
            {
                var rc = Step(stmt, pStmt);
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

    private static byte[] SerializeSendDeltaFast(Settings s, ReadOnlySpan<byte> queueUtf8, long timestamp, ReadOnlySpan<SendEntry> entries, int totalBodyBytes)
    {
        ReadOnlySpan<byte> p0 = "{\"settings\":{\"name\":\""u8, p1 = "\",\"version\":"u8, p2 = ",\"attempts\":"u8, p3 = ",\"visibility\":"u8;
        ReadOnlySpan<byte> p4 = ",\"enqueued\":"u8, p5 = ",\"acknowledged\":"u8, p6 = "},\"timestamp\":"u8, p7 = ",\"changes\":["u8;
        ReadOnlySpan<byte> c0 = "{\"id\":\""u8, c1 = "\",\"due\":"u8, c2 = ",\"body\":"u8, c3 = ",\"insert\":true}"u8, end = "]}"u8;

        Span<byte> verBuf = stackalloc byte[20], attBuf = stackalloc byte[12], visBuf = stackalloc byte[12];
        Span<byte> enqBuf = stackalloc byte[20], ackBuf = stackalloc byte[20], tsBuf = stackalloc byte[20];
        _ = Utf8Formatter.TryFormat(s.Version, verBuf, out var verLen);
        _ = Utf8Formatter.TryFormat(s.Attempts, attBuf, out var attLen);
        _ = Utf8Formatter.TryFormat(s.Visibility, visBuf, out var visLen);
        _ = Utf8Formatter.TryFormat(s.Enqueued, enqBuf, out var enqLen);
        _ = Utf8Formatter.TryFormat(s.Acknowledged, ackBuf, out var ackLen);
        _ = Utf8Formatter.TryFormat(timestamp, tsBuf, out var tsLen);

        var idTotalLen = 0;
        for (var i = 0; i < entries.Length; i++) { idTotalLen += entries[i].Id.Length; }

        var totalLen = p0.Length + queueUtf8.Length + p1.Length + verLen + p2.Length + attLen
            + p3.Length + visLen + p4.Length + enqLen + p5.Length + ackLen + p6.Length + tsLen + p7.Length
            + entries.Length * (c0.Length + c1.Length + tsLen + c2.Length + c3.Length)
            + (entries.Length - 1) + idTotalLen + totalBodyBytes + end.Length;

        var output = GC.AllocateUninitializedArray<byte>(totalLen);
        var dst = output.AsSpan();
        var pos = 0;
        Copy(p0, dst, ref pos); Copy(queueUtf8, dst, ref pos); Copy(p1, dst, ref pos); Copy(verBuf[..verLen], dst, ref pos);
        Copy(p2, dst, ref pos); Copy(attBuf[..attLen], dst, ref pos); Copy(p3, dst, ref pos); Copy(visBuf[..visLen], dst, ref pos);
        Copy(p4, dst, ref pos); Copy(enqBuf[..enqLen], dst, ref pos); Copy(p5, dst, ref pos); Copy(ackBuf[..ackLen], dst, ref pos);
        Copy(p6, dst, ref pos); Copy(tsBuf[..tsLen], dst, ref pos); Copy(p7, dst, ref pos);

        var tsSlice = tsBuf[..tsLen];
        for (var i = 0; i < entries.Length; i++)
        {
            if (i > 0) { dst[pos++] = (byte)','; }
            ref readonly var entry = ref entries[i];
            Copy(c0, dst, ref pos);
            _ = Ascii.FromUtf16(entry.Id, dst.Slice(pos, entry.Id.Length), out var idLen);
            pos += idLen;
            Copy(c1, dst, ref pos);
            Copy(tsSlice, dst, ref pos);
            Copy(c2, dst, ref pos);
            Copy(JsonMarshal.GetRawUtf8Value(entry.Body), dst, ref pos);
            Copy(c3, dst, ref pos);
        }

        Copy(end, dst, ref pos);
        return output;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Copy(ReadOnlySpan<byte> src, Span<byte> dst, ref int pos)
    {
        src.CopyTo(dst[pos..]);
        pos += src.Length;
    }

    private static byte[] SerializeSendDeltaWriter(Settings s, ReadOnlySpan<byte> queueUtf8, long timestamp, ReadOnlySpan<SendEntry> entries)
    {
        var buffer = EngineJson.AcquireBuffer();
        var writer = EngineJson.AcquireFastWriter(buffer);
        Span<byte> idBuf = stackalloc byte[32];
        try
        {
            WriteDeltaHeader(writer, s, queueUtf8, timestamp);
            for (var i = 0; i < entries.Length; i++)
            {
                ref readonly var entry = ref entries[i];
                writer.WriteStartObject();
                writer.WriteString("id"u8, EncodeAscii(entry.Id, idBuf));
                writer.WriteNumber("due"u8, entry.Due);
                writer.WritePropertyName("body"u8);
                writer.WriteRawValue(JsonMarshal.GetRawUtf8Value(entry.Body), skipInputValidation: true);
                if (entry.Lane is not null) { writer.WriteString("lane"u8, entry.Lane); }
                if (entry.Token is not null) { writer.WriteString("token"u8, entry.Token); }
                writer.WriteBoolean("insert"u8, true);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.Flush();
            return buffer.WrittenSpan.ToArray();
        }
        finally
        {
            EngineJson.ReleaseFastWriter(writer);
            EngineJson.ReleaseBuffer(buffer);
        }
    }

    private static byte[] SerializeEmptyDelta(Settings s, ReadOnlySpan<byte> queueUtf8, long timestamp)
    {
        var buffer = EngineJson.AcquireBuffer();
        var writer = EngineJson.AcquireFastWriter(buffer);
        try
        {
            WriteDeltaHeader(writer, s, queueUtf8, timestamp);
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.Flush();
            return buffer.WrittenSpan.ToArray();
        }
        finally
        {
            EngineJson.ReleaseFastWriter(writer);
            EngineJson.ReleaseBuffer(buffer);
        }
    }

    private static byte[] SerializeUpdateBatchDelta(Settings s, ReadOnlySpan<byte> queueUtf8, long timestamp, List<UpdateEntry> updates)
    {
        var buffer = EngineJson.AcquireBuffer();
        var writer = EngineJson.AcquireFastWriter(buffer);
        try
        {
            WriteDeltaHeader(writer, s, queueUtf8, timestamp);
            for (var i = 0; i < updates.Count; i++)
            {
                var item = updates[i];
                writer.WriteStartObject();
                writer.WriteString("id"u8, item.Id);
                writer.WriteNumber("due"u8, item.Due);
                if (item.Attempt != 0) { writer.WriteNumber("attempt"u8, item.Attempt); }
                if (item.Lease is not null) { writer.WriteString("lease"u8, item.Lease); }
                if (item.Dead) { writer.WriteBoolean("dead"u8, true); }
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.Flush();
            return buffer.WrittenSpan.ToArray();
        }
        finally
        {
            EngineJson.ReleaseFastWriter(writer);
            EngineJson.ReleaseBuffer(buffer);
        }
    }

    private static byte[] SerializeSingleRemoveDelta(Settings s, ReadOnlySpan<byte> queueUtf8, long timestamp, string id)
    {
        var buffer = EngineJson.AcquireBuffer();
        var writer = EngineJson.AcquireFastWriter(buffer);
        try
        {
            WriteDeltaHeader(writer, s, queueUtf8, timestamp);
            writer.WriteStartObject();
            writer.WriteString("id"u8, id);
            writer.WriteNumber("due"u8, timestamp);
            writer.WriteBoolean("remove"u8, true);
            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.Flush();
            return buffer.WrittenSpan.ToArray();
        }
        finally
        {
            EngineJson.ReleaseFastWriter(writer);
            EngineJson.ReleaseBuffer(buffer);
        }
    }

    private static byte[] SerializeSingleUpdateDelta(Settings s, ReadOnlySpan<byte> queueUtf8, long timestamp, string id, long due, int attempt, string? lease, bool dead)
    {
        var buffer = EngineJson.AcquireBuffer();
        var writer = EngineJson.AcquireFastWriter(buffer);
        try
        {
            WriteDeltaHeader(writer, s, queueUtf8, timestamp);
            writer.WriteStartObject();
            writer.WriteString("id"u8, id);
            writer.WriteNumber("due"u8, due);
            if (attempt != 0) { writer.WriteNumber("attempt"u8, attempt); }
            if (lease is not null) { writer.WriteString("lease"u8, lease); }
            if (dead) { writer.WriteBoolean("dead"u8, true); }
            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.Flush();
            return buffer.WrittenSpan.ToArray();
        }
        finally
        {
            EngineJson.ReleaseFastWriter(writer);
            EngineJson.ReleaseBuffer(buffer);
        }
    }

    private static void WriteDeltaHeader(Utf8JsonWriter writer, Settings s, ReadOnlySpan<byte> queueUtf8, long timestamp)
    {
        writer.WriteStartObject();
        writer.WriteStartObject("settings"u8);
        writer.WriteString("name"u8, queueUtf8);
        writer.WriteNumber("version"u8, s.Version);
        writer.WriteNumber("attempts"u8, s.Attempts);
        writer.WriteNumber("visibility"u8, s.Visibility);
        writer.WriteNumber("enqueued"u8, s.Enqueued);
        writer.WriteNumber("acknowledged"u8, s.Acknowledged);
        writer.WriteEndObject();
        writer.WriteNumber("timestamp"u8, timestamp);
        writer.WriteStartArray("changes"u8);
    }
}
