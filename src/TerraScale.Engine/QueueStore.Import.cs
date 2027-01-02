using System.Text;
using System.Text.Json;
using SQLitePCL;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

internal readonly partial struct QueueStore
{

    private bool TryInsertImportedJob(
        ReadOnlySpan<byte> queueUtf8,
        string id,
        ReadOnlySpan<byte> bodyUtf8,
        long created,
        long due,
        string? lane,
        int attempt,
        bool dead,
        string? lastError,
        string? deadReason)
    {
        Borrow(ImportJobSql, out var lease);
        var healthy = false;
        var wasReset = false;
        Span<byte> idBuf = stackalloc byte[64];
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            if (TryEncodeAscii(id, idBuf, out var idUtf8)) { BindUtf8Static(stmt, pStmt, 2, idUtf8); } else { BindText(stmt, pStmt, 2, id); }
            BindBody(stmt, pStmt, 3, queueUtf8, bodyUtf8.IsEmpty ? "null"u8 : bodyUtf8);
            BindInt64(stmt, pStmt, 4, created);
            BindInt64(stmt, pStmt, 5, due);
            if (lane is not null) { BindText(stmt, pStmt, 6, lane); } else { BindNull(stmt, pStmt, 6); }
            BindInt64(stmt, pStmt, 7, attempt);
            BindInt64(stmt, pStmt, 8, dead ? 1L : 0L);
            if (lastError is not null) { BindText(stmt, pStmt, 9, TruncateError(lastError)!); } else { BindNull(stmt, pStmt, 9); }
            if (deadReason is not null) { BindText(stmt, pStmt, 10, deadReason); }
            else if (dead) { BindText(stmt, pStmt, 10, DeadReasonMaxAttempts); }
            else { BindNull(stmt, pStmt, 10); }
            StepDoneAndReset(stmt, pStmt, ref healthy, ref wasReset);
            if (bodyUtf8.Length > ClearBindingsThresholdBytes) { BindNull(stmt, pStmt, 3); }
            return raw.sqlite3_changes(_db) > 0;
        }
        finally
        {
            lease.Return(healthy, alreadyReset: wasReset);
        }
    }

    private bool TryInsertImportedDedup(ReadOnlySpan<byte> queueUtf8, string token, string id, long expires)
    {
        Borrow(ImportDedupSql, out var lease);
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
            return raw.sqlite3_changes(_db) > 0;
        }
        finally
        {
            lease.Return(healthy, alreadyReset: wasReset);
        }
    }

    private void ApplyDedupKeys(ReadOnlySpan<byte> queueUtf8, IReadOnlyList<DedupKeyEntry>? keys, long timestamp)
    {
        if (keys is null || keys.Count == 0) { return; }
        var insertedAny = false;
        for (var i = 0; i < keys.Count; i++)
        {
            var entry = keys[i];
            if (entry is not null && !string.IsNullOrEmpty(entry.Token) && entry.Expires > timestamp)
            {
                if (TryInsertImportedDedup(queueUtf8, entry.Token, entry.Id, entry.Expires))
                {
                    insertedAny = true;
                }
            }
        }
        if (insertedAny)
        {
            MaybePruneKeys(timestamp, insertedKeys: true);
        }
    }

    internal QueueImportOutcome ImportBatch(QueueImportBatch batch, List<PendingOp>? pending, out bool mutated)
    {
        mutated = false;
        EnsureSchema();
        long queuesCount = 0;
        long messagesImported = 0;
        long messagesSkipped = 0;
        long dedupImported = 0;
        long dedupSkipped = 0;
        Span<byte> queueBuf = stackalloc byte[96];

        for (var i = 0; i < batch.Queues.Count; i++)
        {
            var q = batch.Queues[i];
            if (!ValidName(q.Name)) { return Invalid("Use a queue name of 1–96 letters, digits, underscores, colons or hyphens."); }
            if (q.MaxAttempts is < 1 or > 100 || q.VisibilitySeconds is < 1 or > 3600)
            {
                return Invalid("Use 1–100 attempts and a visibility timeout of 1–3600 seconds.");
            }
            if (q.Options?.Problem() is { } optionsProblem) { return Invalid(optionsProblem); }
            var qUtf8 = EncodeAscii(q.Name, queueBuf);
            var prior = LoadMeta(qUtf8);
            queuesCount++;
            if (prior.Version == 0 || prior.Deleted)
            {
                var next = new QueueMeta(prior.Version + 1, q.MaxAttempts, q.VisibilitySeconds, 0, 0, Deleted: false, Jobs: 0, Dead: 0, Leased: 0) { Options = q.Options };
                UpsertQueueMeta(qUtf8, in next);
                if (q.Options is not null) { SaveOptions(qUtf8, q.Options); }
                mutated = true;
                if (pending is not null)
                {
                    pending.Add(new PendingOp(OpLogKinds.Queue, "ts_queues", null, string.Empty, 0, next.Options is null ? SerializeEmptyDeltaFast(in next, qUtf8, _now) : SerializeSettingsDelta(in next, q.Name)));
                }
            }
            else if (prior.Attempts != q.MaxAttempts || prior.Visibility != q.VisibilitySeconds || q.Options is not null)
            {
                var next = prior with { Version = prior.Version + 1, Attempts = q.MaxAttempts, Visibility = q.VisibilitySeconds, Options = q.Options ?? prior.Options };
                UpsertQueueMeta(qUtf8, in next);
                if (q.Options is not null) { SaveOptions(qUtf8, q.Options); }
                mutated = true;
                if (pending is not null)
                {
                    pending.Add(new PendingOp(OpLogKinds.Queue, "ts_queues", null, string.Empty, 0, next.Options is null ? SerializeEmptyDeltaFast(in next, qUtf8, _now) : SerializeSettingsDelta(in next, q.Name)));
                }
            }
        }

        Dictionary<string, List<QueueImportMessage>>? insertedByQueue = null;
        HashSet<string>? availableExtraCols = null;
        if (batch.Messages.Count > 0)
        {
            var extras = ReadExtraJobColumns();
            if (extras.Count > 0) { availableExtraCols = new HashSet<string>(extras, StringComparer.Ordinal); }
        }
        for (var i = 0; i < batch.Messages.Count; i++)
        {
            var m = batch.Messages[i];
            if (!ValidName(m.Queue)) { return Invalid("Use a queue name of 1–96 letters, digits, underscores, colons or hyphens."); }
            if (!Identifiers.IsValidDocumentId(m.Id)) { return Invalid("Invalid message id."); }
            if (m.State is not ("waiting" or "delayed" or "dead")) { return Invalid("Message state must be waiting, delayed or dead."); }
            if (m.Attempts < 0) { return Invalid("Message attempts must be non-negative."); }
            var bodyUtf8 = m.BodyUtf8Span();
            if (bodyUtf8.Length > MaxBodyBytes) { return Invalid("Message body must be at most 256 KiB."); }
            if (m.Group is not null && !IsValidScopedValue(m.Group, _compactStorage))
            {
                return Invalid(_compactStorage
                    ? "Message group must be at most 257 characters, or a valid compact tenant-scoped value up to 262 characters."
                    : "Message group must be at most 257 characters.");
            }
            if (!TryReadImportedLabels(m, _compactStorage, out var labels)) { return Invalid("Message extra fields tenant, attempt_limit, traceparent or guest_key are invalid."); }
            if (m.ExtraFields is { Count: > 0 } extraFields
                && extraFields.TryGetValue("tenant", out var tenantVal)
                && tenantVal.ValueKind == JsonValueKind.String
                && tenantVal.GetString() is { Length: > 0 }
                && (availableExtraCols is null || !availableExtraCols.Contains("tenant")))
            {
                return Invalid("This server does not support the 'tenant' column required by an imported queue message.");
            }

            var qUtf8 = EncodeAscii(m.Queue, queueBuf);
            var isDead = m.State == "dead";
            var createdMs = m.EnqueuedAt.ToUnixTimeMilliseconds();
            var dueMs = m.DueAt.ToUnixTimeMilliseconds();
            if (m.State == "waiting" && dueMs > _now) { dueMs = _now; }
            if (!TryInsertImportedJob(qUtf8, m.Id, bodyUtf8, createdMs, dueMs, m.Group, m.Attempts, isDead, m.LastError, isDead ? (m.DeadReason ?? DeadReasonMaxAttempts) : null))
            {
                messagesSkipped++;
                continue;
            }
            if (availableExtraCols is not null && m.ExtraFields is { Count: > 0 } extraToWrite)
            {
                WriteExtraJobColumns(qUtf8, m.Id, extraToWrite, availableExtraCols);
                SetExtras(qUtf8, m.Id, ImportedPriority(m), ImportedExpiry(m));
                if (availableExtraCols.Contains("tenant"))
                {
                    SetLabels(qUtf8, m.Id, labels.Tenant, labels.AttemptLimit, labels.Traceparent, labels.GuestKey);
                }
            }
            var prior = LoadMeta(qUtf8);
            var next = prior.Version == 0 || prior.Deleted
                ? new QueueMeta(prior.Version + 1, 5, 30, 1, 0, Deleted: false, Jobs: 1, Dead: isDead ? 1 : 0, Leased: 0)
                : prior with { Version = prior.Version + 1, Enqueued = prior.Enqueued + 1, Jobs = prior.Jobs + 1, Dead = prior.Dead + (isDead ? 1 : 0) };
            UpsertQueueMeta(qUtf8, in next);
            mutated = true;
            messagesImported++;
            if (pending is not null)
            {
                insertedByQueue ??= new Dictionary<string, List<QueueImportMessage>>(StringComparer.Ordinal);
                if (!insertedByQueue.TryGetValue(m.Queue, out var list))
                {
                    list = [];
                    insertedByQueue[m.Queue] = list;
                }
                list.Add(m);
            }
        }

        if (pending is not null && insertedByQueue is not null)
        {
            foreach (var (queueName, items) in insertedByQueue)
            {
                var qUtf8 = EncodeAscii(queueName, queueBuf);
                var current = LoadMeta(qUtf8);
                var needsFollowUp = items.Any(static x => x.Attempts > 0 || x.State == "dead");
                var insertVer = needsFollowUp ? current.Version - items.Count : current.Version - items.Count + 1;
                var insertMeta = current with { Version = insertVer > 0 ? insertVer : current.Version };
                var updateList = new List<QueueImportMessage>();
                var insertChanges = new List<Change>(items.Count);
                for (var i = 0; i < items.Count; i++)
                {
                    var m = items[i];
                    var isDead = m.State == "dead";
                    var dueMs = m.DueAt.ToUnixTimeMilliseconds();
                    if (m.State == "waiting" && dueMs > _now) { dueMs = _now; }
                    var body = m.Body.ValueKind != JsonValueKind.Undefined ? m.Body : ParseBody(m.BodyUtf8Span());
                    _ = TryReadImportedLabels(m, _compactStorage, out var labels);
                    insertChanges.Add(new Change(
                        m.Id,
                        dueMs,
                        Attempt: 0,
                        Lease: null,
                        Dead: false,
                        Body: body,
                        Lane: m.Group,
                        Insert: true,
                        Error: m.LastError,
                        DeadReason: isDead ? (m.DeadReason ?? DeadReasonMaxAttempts) : null,
                        Tenant: labels.Tenant,
                        AttemptLimit: labels.AttemptLimit,
                        Traceparent: labels.Traceparent,
                        GuestKey: labels.GuestKey,
                        Created: m.EnqueuedAt.ToUnixTimeMilliseconds(),
                        Priority: ImportedPriority(m),
                        Expires: ImportedExpiry(m)));
                    if (m.Attempts > 0 || isDead)
                    {
                        updateList.Add(m);
                    }
                }
                var finalMeta = current;
                if (updateList.Count == 0)
                {
                    var singleVersion = finalMeta with { Version = finalMeta.Version - (items.Count - 1) };
                    UpsertQueueMeta(qUtf8, in singleVersion);
                    pending.Add(new PendingOp(OpLogKinds.Queue, "ts_queues", null, string.Empty, 0, SerializeDelta(in singleVersion, qUtf8, _now, insertChanges, null)));
                }
                else
                {
                    var baseVersion = finalMeta.Version - items.Count;
                    var v1 = finalMeta with { Version = baseVersion + 1 };
                    var v2 = finalMeta with { Version = baseVersion + 2 };
                    UpsertQueueMeta(qUtf8, in v2);
                    pending.Add(new PendingOp(OpLogKinds.Queue, "ts_queues", null, string.Empty, 0, SerializeDelta(in v1, qUtf8, _now, insertChanges, null)));
                    var updateChanges = new List<Change>(updateList.Count);
                    for (var i = 0; i < updateList.Count; i++)
                    {
                        var m = updateList[i];
                        var isDead = m.State == "dead";
                        var dueMs = m.DueAt.ToUnixTimeMilliseconds();
                        if (m.State == "waiting" && dueMs > _now) { dueMs = _now; }
                        updateChanges.Add(new Change(
                            m.Id,
                            dueMs,
                            Attempt: m.Attempts,
                            Lease: null,
                            Dead: isDead,
                            Error: m.LastError,
                            DeadReason: isDead ? (m.DeadReason ?? DeadReasonMaxAttempts) : null));
                    }
                    pending.Add(new PendingOp(OpLogKinds.Queue, "ts_queues", null, string.Empty, 0, SerializeDelta(in v2, qUtf8, _now, updateChanges, null)));
                }
            }
        }

        Dictionary<string, List<DedupKeyEntry>>? dedupByQueue = null;
        for (var i = 0; i < batch.DedupKeys.Count; i++)
        {
            var k = batch.DedupKeys[i];
            if (!ValidName(k.Queue)) { return Invalid("Use a queue name of 1–96 letters, digits, underscores, colons or hyphens."); }
            if (string.IsNullOrEmpty(k.Key) || !IsValidScopedValue(k.Key, _compactStorage))
            {
                return Invalid(_compactStorage
                    ? "Deduplication key must be 1–257 characters, or a valid compact tenant-scoped value up to 262 characters."
                    : "Deduplication key must be 1–257 characters.");
            }
            if (!Identifiers.IsValidDocumentId(k.MessageId)) { return Invalid("Invalid message id."); }
            var expiresMs = k.ExpiresAt.ToUnixTimeMilliseconds();
            if (expiresMs <= _now)
            {
                dedupSkipped++;
                continue;
            }
            var qUtf8 = EncodeAscii(k.Queue, queueBuf);
            if (!TryInsertImportedDedup(qUtf8, k.Key, k.MessageId, expiresMs))
            {
                dedupSkipped++;
                continue;
            }
            dedupImported++;
            mutated = true;
            if (pending is not null)
            {
                dedupByQueue ??= new Dictionary<string, List<DedupKeyEntry>>(StringComparer.Ordinal);
                if (!dedupByQueue.TryGetValue(k.Queue, out var list))
                {
                    list = [];
                    dedupByQueue[k.Queue] = list;
                }
                list.Add(new DedupKeyEntry(k.Key, k.MessageId, expiresMs));
            }
        }

        if (dedupImported > 0)
        {
            MaybePruneKeys(_now, insertedKeys: true);
        }

        if (pending is not null && dedupByQueue is not null)
        {
            foreach (var (queueName, keys) in dedupByQueue)
            {
                var qUtf8 = EncodeAscii(queueName, queueBuf);
                var prior = LoadMeta(qUtf8);
                var next = prior.Version == 0 || prior.Deleted
                    ? new QueueMeta(prior.Version + 1, 5, 30, 0, 0, Deleted: false, Jobs: 0, Dead: 0, Leased: 0)
                    : prior with { Version = prior.Version + 1 };
                UpsertQueueMeta(qUtf8, in next);
                pending.Add(new PendingOp(OpLogKinds.Queue, "ts_queues", null, string.Empty, 0, SerializeDelta(in next, qUtf8, _now, [], keys)));
            }
        }

        return new QueueImportResult(queuesCount, messagesImported, messagesSkipped, dedupImported, dedupSkipped);
    }

    private const int MaxLegacyScopedLength = 257;
    private const int MaxCompactScopedLength = 262;
    private const int MaxTenantLength = 128;
    private const int MaxScopePartLength = 128;

    private static bool IsValidScopedValue(string value, bool allowCompact) =>
        value.Length <= MaxLegacyScopedLength
        || (allowCompact && value.Length <= MaxCompactScopedLength && IsCompactScopedValue(value));

    private static bool IsCompactScopedValue(string value)
    {
        if (value.Length == 0 || value[0] != CompactScopePrefix) { return false; }
        var colon = value.IndexOf(':', 1);
        if (colon <= 1
            || !int.TryParse(value.AsSpan(1, colon - 1), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var tenantLen)
            || tenantLen is < 1 or > MaxTenantLength)
        {
            return false;
        }
        var sep = colon + 1 + tenantLen;
        return sep < value.Length && value[sep] == '|' && (value.Length - sep - 1) <= MaxScopePartLength;
    }

    private readonly record struct ImportedLabels(string? Tenant, int? AttemptLimit, string? Traceparent, string? GuestKey);

    private static bool TryReadImportedLabels(QueueImportMessage message, bool allowCompact, out ImportedLabels labels)
    {
        labels = default;
        if (message.ExtraFields is not { Count: > 0 } fields) { return true; }
        if (!TryReadLabel(fields, "tenant", MaxTenantLength, out var tenant)
            || !TryReadLabel(fields, "traceparent", 256, out var traceparent)
            || !TryReadLabel(fields, "guest_key", allowCompact ? MaxCompactScopedLength : MaxLegacyScopedLength, out var guestKey)
            || (guestKey is not null && !IsValidScopedValue(guestKey, allowCompact)))
        {
            return false;
        }
        int? attemptLimit = null;
        if (fields.TryGetValue("attempt_limit", out var value) && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var limit) || limit < 1) { return false; }
            attemptLimit = limit;
        }
        labels = new ImportedLabels(tenant, attemptLimit, traceparent, guestKey);
        return true;
    }

    private static bool TryReadLabel(IReadOnlyDictionary<string, JsonElement> fields, string name, int maxLength, out string? text)
    {
        text = null;
        if (!fields.TryGetValue(name, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) { return true; }
        if (value.ValueKind != JsonValueKind.String) { return false; }
        text = value.GetString() is { Length: > 0 } present ? present : null;
        return text is null || text.Length <= maxLength;
    }

    private static int ImportedPriority(QueueImportMessage message) =>
        message.Group is null && message.ExtraFields is { } fields && fields.TryGetValue("priority", out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var priority)
            ? Math.Clamp(priority, 0, QueueSend.MaxPriority)
            : 0;

    private static long? ImportedExpiry(QueueImportMessage message) =>
        message.ExtraFields is { } fields && fields.TryGetValue("expires", out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var expires) ? expires : null;

    private void WriteExtraJobColumns(
        ReadOnlySpan<byte> queueUtf8,
        string id,
        IReadOnlyDictionary<string, JsonElement> extraFields,
        HashSet<string> availableCols)
    {
        List<string>? cols = null;
        List<JsonElement>? vals = null;
        foreach (var (key, value) in extraFields)
        {
            if (!availableCols.Contains(key) || key is "tenant" or "attempt_limit" or "traceparent" or "guest_key" || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            {
                continue;
            }
            (cols ??= []).Add(key);
            (vals ??= []).Add(value);
        }
        if (cols is null) { return; }

        var sql = BuildUpdateExtraJobSql(cols);
        Borrow(sql, out var lease);
        var healthy = false;
        var wasReset = false;
        Span<byte> idBuf = stackalloc byte[64];
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            if (TryEncodeAscii(id, idBuf, out var idUtf8)) { BindUtf8Static(stmt, pStmt, 2, idUtf8); } else { BindText(stmt, pStmt, 2, id); }
            for (var i = 0; i < vals!.Count; i++)
            {
                var v = vals[i];
                var idx = i + 3;
                switch (v.ValueKind)
                {
                    case JsonValueKind.String:
                        BindText(stmt, pStmt, idx, v.GetString()!);
                        break;
                    case JsonValueKind.Number when v.TryGetInt64(out var i64):
                        BindInt64(stmt, pStmt, idx, i64);
                        break;
                    case JsonValueKind.Number:
                        _ = pStmt != 0 ? NativeSqlite.BindDouble(pStmt, idx, v.GetDouble()) : raw.sqlite3_bind_double(stmt, idx, v.GetDouble());
                        break;
                    case JsonValueKind.True:
                        BindInt64(stmt, pStmt, idx, 1L);
                        break;
                    case JsonValueKind.False:
                        BindInt64(stmt, pStmt, idx, 0L);
                        break;
                    default:
                        BindUtf8(stmt, pStmt, idx, System.Runtime.InteropServices.JsonMarshal.GetRawUtf8Value(v));
                        break;
                }
            }
            StepDoneAndReset(stmt, pStmt, ref healthy, ref wasReset);
        }
        finally
        {
            lease.Return(healthy, alreadyReset: wasReset);
        }
    }

    private static byte[] SerializeDelta(in QueueMeta meta, ReadOnlySpan<byte> queueUtf8, long timestamp, List<Change> changes, List<DedupKeyEntry>? dedupKeys)
    {
        var buffer = EngineJson.AcquireBuffer();
        var writer = EngineJson.AcquireFastWriter(buffer);
        try
        {
            WriteDeltaHeader(writer, in meta, queueUtf8, timestamp);
            for (var i = 0; i < changes.Count; i++)
            {
                var c = changes[i];
                writer.WriteStartObject();
                writer.WriteString("id"u8, c.Id);
                writer.WriteNumber("due"u8, c.Due);
                if (c.Attempt != 0) { writer.WriteNumber("attempt"u8, c.Attempt); }
                if (c.Lease is not null) { writer.WriteString("lease"u8, c.Lease); }
                if (c.Dead) { writer.WriteBoolean("dead"u8, true); }
                if (c.Body is { ValueKind: not JsonValueKind.Undefined } b)
                {
                    writer.WritePropertyName("body"u8);
                    writer.WriteRawValue(System.Runtime.InteropServices.JsonMarshal.GetRawUtf8Value(b), skipInputValidation: true);
                }
                if (c.Lane is not null) { writer.WriteString("lane"u8, c.Lane); }
                if (c.Token is not null) { writer.WriteString("token"u8, c.Token); }
                if (c.Remove) { writer.WriteBoolean("remove"u8, true); }
                if (c.Insert) { writer.WriteBoolean("insert"u8, true); }
                if (c.Error is not null) { writer.WriteString("error"u8, c.Error); }
                if (c.DeadReason is not null) { writer.WriteString("deadReason"u8, c.DeadReason); }
                if (c.Tenant is not null) { writer.WriteString("tenant"u8, c.Tenant); }
                if (c.AttemptLimit is { } limit) { writer.WriteNumber("attemptLimit"u8, limit); }
                if (c.Traceparent is not null) { writer.WriteString("traceparent"u8, c.Traceparent); }
                if (c.GuestKey is not null) { writer.WriteString("guestKey"u8, c.GuestKey); }
                if (c.Created is { } created) { writer.WriteNumber("created"u8, created); }
                if (c.Priority != 0) { writer.WriteNumber("priority"u8, c.Priority); }
                if (c.Expires is { } expires) { writer.WriteNumber("expires"u8, expires); }
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            if (dedupKeys is { Count: > 0 })
            {
                writer.WriteStartArray("dedupKeys"u8);
                for (var i = 0; i < dedupKeys.Count; i++)
                {
                    var k = dedupKeys[i];
                    writer.WriteStartObject();
                    writer.WriteString("token"u8, k.Token);
                    writer.WriteString("id"u8, k.Id);
                    writer.WriteNumber("expires"u8, k.Expires);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
            }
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
}
