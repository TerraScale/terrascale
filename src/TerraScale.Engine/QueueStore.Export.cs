using System.Buffers;
using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using SQLitePCL;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public readonly record struct QueueExportCounts(long Queues, long Messages, long DedupKeys);

public sealed record QueueImportSettings(string Name, int MaxAttempts = 5, int VisibilitySeconds = 30, QueueOptions? Options = null);

public sealed record QueueImportMessage(
    string Queue,
    string Id,
    string State,
    JsonElement Body,
    string? Group,
    int Attempts,
    string? LastError,
    string? DeadReason,
    DateTimeOffset EnqueuedAt,
    DateTimeOffset DueAt,
    ReadOnlyMemory<byte> RawBodyUtf8 = default,
    IReadOnlyDictionary<string, JsonElement>? ExtraFields = null)
{
    public ReadOnlySpan<byte> BodyUtf8Span() =>
        !RawBodyUtf8.IsEmpty ? RawBodyUtf8.Span : System.Runtime.InteropServices.JsonMarshal.GetRawUtf8Value(Body);
}

public sealed record QueueImportDedup(string Queue, string Key, string MessageId, DateTimeOffset ExpiresAt);

public sealed record QueueImportBatch(
    IReadOnlyList<QueueImportSettings> Queues,
    IReadOnlyList<QueueImportMessage> Messages,
    IReadOnlyList<QueueImportDedup> DedupKeys);

public readonly record struct QueueImportResult(
    long Queues,
    long MessagesImported,
    long MessagesSkipped,
    long DedupKeysImported,
    long DedupKeysSkipped);

public readonly union QueueImportOutcome(QueueImportResult, QueueFailure, StorageFailure);

internal readonly partial struct QueueStore
{
    private const int ExportFlushThresholdBytes = 64 * 1024;
    private const string JobTableInfoSql = "SELECT name FROM pragma_table_info('_ts_jobs')";
    private const string BaseExportJobColumns = "j.queue,j.id,j.body,j.created,j.due,j.lane,j.attempt,j.lease IS NOT NULL,j.dead";
    private const string ExportQueuesSql = "SELECT name,attempts,visibility,enqueued,acknowledged FROM _ts_queues WHERE deleted=0 ORDER BY name";
    private const string ExportQueueOptionsSql = "SELECT name,attempts,visibility,enqueued,acknowledged,config FROM _ts_queues WHERE deleted=0 ORDER BY name";
    private const string ExportQueuesLegacySql = "SELECT name,attempts,visibility,enqueued,acknowledged FROM _ts_queues ORDER BY name";
    private const string ExportDedupSql = "SELECT k.queue,k.token,k.id,k.expires FROM _ts_job_keys k JOIN _ts_queues q ON q.name=k.queue WHERE k.expires>?1 AND q.deleted=0";
    private const string ExportDedupLegacySql = "SELECT k.queue,k.token,k.id,k.expires FROM _ts_job_keys k WHERE k.expires>?1";
    private const string ImportJobSql = "INSERT OR IGNORE INTO _ts_jobs(queue,id,body,created,due,lane,attempt,lease,dead,last_error,dead_reason) VALUES(?1,?2,?3,?4,?5,?6,?7,NULL,?8,?9,?10)";
    private const string ImportDedupSql = "INSERT OR IGNORE INTO _ts_job_keys(queue,token,id,expires) VALUES(?1,?2,?3,?4)";

    private static readonly HashSet<string> ReservedJobColumns = new(StringComparer.Ordinal)
    {
        "seq", "queue", "id", "body", "created", "due", "lane", "attempt", "lease", "dead", "last_error", "dead_reason",
    };

    private List<string> ReadExtraJobColumns()
    {
        var extras = new List<string>();
        Borrow(JobTableInfoSql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            while (true)
            {
                var rc = StepStmt(stmt, pStmt);
                if (rc == raw.SQLITE_DONE) { break; }
                if (rc != raw.SQLITE_ROW) { ThrowSqliteError(rc); }
                var name = ColString(stmt, pStmt, 0);
                if (!ReservedJobColumns.Contains(name))
                {
                    extras.Add(name);
                }
            }
            var resetRc = Reset(stmt, pStmt);
            if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
            healthy = wasReset = true;
            return extras;
        }
        finally
        {
            lease.Return(healthy, alreadyReset: wasReset);
        }
    }

    private static string BuildExportJobsSql(bool hasDeleted, bool hasMsgMeta, List<string> extraColumns)
    {
        var sb = new StringBuilder(256);
        sb.Append("SELECT ").Append(BaseExportJobColumns);
        sb.Append(hasMsgMeta ? ",j.last_error,j.dead_reason" : ",NULL,NULL");
        for (var i = 0; i < extraColumns.Count; i++)
        {
            sb.Append(",j.\"").Append(extraColumns[i].Replace("\"", "\"\"", StringComparison.Ordinal)).Append('"');
        }
        sb.Append(" FROM _ts_jobs j");
        if (hasDeleted)
        {
            sb.Append(" JOIN _ts_queues q ON q.name=j.queue WHERE q.deleted=0");
        }
        sb.Append(" ORDER BY j.seq ASC");
        return sb.ToString();
    }

    private static string BuildUpdateExtraJobSql(List<string> columns)
    {
        var sb = new StringBuilder(128);
        sb.Append("UPDATE _ts_jobs SET ");
        for (var i = 0; i < columns.Count; i++)
        {
            if (i > 0) { sb.Append(','); }
            sb.Append('"').Append(columns[i].Replace("\"", "\"\"", StringComparison.Ordinal)).Append("\"=?" ).Append(i + 3);
        }
        sb.Append(" WHERE queue=?1 AND id=?2");
        return sb.ToString();
    }

    internal async ValueTask<(QueueExportCounts Counts, StorageFailure? Error)> ExportSnapshotAsync(
        PipeWriter destination,
        CancellationToken cancellationToken)
    {
        if (!HasSchemaReadOnly())
        {
            return (new QueueExportCounts(0, 0, 0), null);
        }

        var hasDeleted = HasMetaDeletedColumnReadOnly();
        var hasMsgMeta = HasMessageMetaColumnsReadOnly();
        var maxAttemptsByQueue = new Dictionary<string, int>(StringComparer.Ordinal);
        long queueCount = 0;
        long messageCount = 0;
        long dedupCount = 0;

        var buffer = new ArrayBufferWriter<byte>(ExportFlushThresholdBytes);
        using var writer = new Utf8JsonWriter(buffer);

        var hasOptions = hasDeleted && HasOptionsReadOnly();
        Borrow(hasOptions ? ExportQueueOptionsSql : hasDeleted ? ExportQueuesSql : ExportQueuesLegacySql, out var qLease);
        var qHealthy = false;
        var qReset = false;
        try
        {
            var stmt = qLease.Stmt!;
            var pStmt = qLease.StmtPtr;
            while (true)
            {
                var rc = StepStmt(stmt, pStmt);
                if (rc == raw.SQLITE_DONE) { break; }
                if (rc != raw.SQLITE_ROW) { ThrowSqliteError(rc); }
                var name = ColString(stmt, pStmt, 0);
                var attempts = (int)ColInt64(stmt, pStmt, 1);
                var visibility = (int)ColInt64(stmt, pStmt, 2);
                var enqueued = ColInt64(stmt, pStmt, 3);
                var acknowledged = ColInt64(stmt, pStmt, 4);
                maxAttemptsByQueue[name] = attempts;
                writer.Reset(buffer);
                writer.WriteStartObject();
                writer.WriteString("type"u8, "queue"u8);
                writer.WriteString("name"u8, name);
                writer.WriteNumber("maxAttempts"u8, attempts);
                writer.WriteNumber("visibilitySeconds"u8, visibility);
                writer.WriteNumber("enqueued"u8, enqueued);
                writer.WriteNumber("acknowledged"u8, acknowledged);
                if (hasOptions && OptionalText(stmt, pStmt, 5) is { Length: > 0 } options)
                {
                    writer.WritePropertyName("options"u8);
                    writer.WriteRawValue(options, skipInputValidation: true);
                }
                writer.WriteEndObject();
                writer.Flush();
                buffer.Write("\n"u8);
                queueCount++;
                if (buffer.WrittenCount >= ExportFlushThresholdBytes)
                {
                    if (await FlushBufferAsync(buffer, destination, cancellationToken).ConfigureAwait(false) is { } fail)
                    {
                        return (default, fail);
                    }
                }
            }
            var resetRc = Reset(stmt, pStmt);
            if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
            qHealthy = qReset = true;
        }
        finally
        {
            qLease.Return(qHealthy, alreadyReset: qReset);
        }

        if (maxAttemptsByQueue.Count == 0)
        {
            if (buffer.WrittenCount > 0 && await FlushBufferAsync(buffer, destination, cancellationToken).ConfigureAwait(false) is { } flushFail)
            {
                return (default, flushFail);
            }
            return (new QueueExportCounts(0, 0, 0), null);
        }

        var extraColumns = ReadExtraJobColumns();
        var attemptLimitIndex = -1;
        for (var i = 0; i < extraColumns.Count; i++)
        {
            if (string.Equals(extraColumns[i], "attempt_limit", StringComparison.Ordinal))
            {
                attemptLimitIndex = 11 + i;
                break;
            }
        }
        var jobsSql = BuildExportJobsSql(hasDeleted, hasMsgMeta, extraColumns);
        var tsBuf = new byte[28];
        byte[] lastQueueBytes = [];
        var lastMaxAttempts = 0;
        var lastQueueMatched = false;
        Borrow(jobsSql, out var jLease);
        var jHealthy = false;
        var jReset = false;
        try
        {
            var stmt = jLease.Stmt!;
            var pStmt = jLease.StmtPtr;
            while (true)
            {
                var rc = StepStmt(stmt, pStmt);
                if (rc == raw.SQLITE_DONE) { break; }
                if (rc != raw.SQLITE_ROW) { ThrowSqliteError(rc); }
                var queueSpan = ColTextSpan(stmt, pStmt, 0);
                int maxAttempts;
                if (lastQueueBytes.Length > 0 && queueSpan.SequenceEqual(lastQueueBytes))
                {
                    if (!lastQueueMatched) { continue; }
                    maxAttempts = lastMaxAttempts;
                }
                else
                {
                    var queueName = Encoding.UTF8.GetString(queueSpan);
                    lastQueueBytes = queueSpan.ToArray();
                    lastQueueMatched = maxAttemptsByQueue.TryGetValue(queueName, out maxAttempts);
                    lastMaxAttempts = maxAttempts;
                    if (!lastQueueMatched) { continue; }
                }
                var idSpan = ColTextSpan(stmt, pStmt, 1);
                var bodySpan = ReadBodySpan(stmt, pStmt, 2);
                var created = ColInt64(stmt, pStmt, 3);
                var due = ColInt64(stmt, pStmt, 4);
                var hasLane = ColType(stmt, pStmt, 5) != raw.SQLITE_NULL;
                var laneSpan = hasLane ? ColTextSpan(stmt, pStmt, 5) : default;
                var attempt = (int)ColInt64(stmt, pStmt, 6);
                var hasLease = ColInt64(stmt, pStmt, 7) != 0;
                var dead = ColInt64(stmt, pStmt, 8) != 0;
                var hasError = hasMsgMeta && ColType(stmt, pStmt, 9) != raw.SQLITE_NULL;
                var errorSpan = hasError ? ColTextSpan(stmt, pStmt, 9) : default;
                var hasReason = hasMsgMeta && ColType(stmt, pStmt, 10) != raw.SQLITE_NULL;
                var reasonSpan = hasReason ? ColTextSpan(stmt, pStmt, 10) : default;

                var effectiveMaxAttempts = attemptLimitIndex >= 0 && ColType(stmt, pStmt, attemptLimitIndex) == raw.SQLITE_INTEGER
                    ? (int)ColInt64(stmt, pStmt, attemptLimitIndex)
                    : maxAttempts;
                var isDead = dead || (hasLease && attempt >= effectiveMaxAttempts && due <= _now);
                var state = isDead ? "dead"u8 : (!hasLease && due > _now ? "delayed"u8 : "waiting"u8);
                var exportDue = !isDead && hasLease && due > _now ? _now : due;

                writer.Reset(buffer);
                writer.WriteStartObject();
                writer.WriteString("type"u8, "queueMessage"u8);
                writer.WriteString("queue"u8, queueSpan);
                writer.WriteString("id"u8, idSpan);
                writer.WriteString("state"u8, state);
                writer.WritePropertyName("body"u8);
                writer.WriteRawValue(bodySpan.IsEmpty ? "null"u8 : bodySpan, skipInputValidation: true);
                if (hasLane)
                {
                    writer.WriteString("group"u8, laneSpan);
                }
                writer.WriteNumber("attempts"u8, attempt);
                if (hasError)
                {
                    writer.WriteString("lastError"u8, errorSpan);
                }
                if (hasReason)
                {
                    writer.WriteString("deadReason"u8, reasonSpan);
                }
                else if (isDead)
                {
                    writer.WriteString("deadReason"u8, DeadReasonMaxAttempts);
                }
                var createdLen = StoredDocumentJsonConverter.WriteUtcTimestampIsoZ(At(created), tsBuf);
                writer.WriteString("enqueuedAt"u8, tsBuf.AsSpan(0, createdLen));
                var dueLen = StoredDocumentJsonConverter.WriteUtcTimestampIsoZ(At(exportDue), tsBuf);
                writer.WriteString("dueAt"u8, tsBuf.AsSpan(0, dueLen));
                if (extraColumns.Count > 0)
                {
                    var wroteExtraHeader = false;
                    for (var c = 0; c < extraColumns.Count; c++)
                    {
                        var colIdx = 11 + c;
                        var colType = ColType(stmt, pStmt, colIdx);
                        if (colType == raw.SQLITE_NULL) { continue; }
                        if (colType == raw.SQLITE_TEXT && ColTextSpan(stmt, pStmt, colIdx).IsEmpty) { continue; }
                        if (!wroteExtraHeader)
                        {
                            writer.WriteStartObject("extra"u8);
                            wroteExtraHeader = true;
                        }
                        writer.WritePropertyName(extraColumns[c]);
                        switch (colType)
                        {
                            case raw.SQLITE_INTEGER:
                                writer.WriteNumberValue(ColInt64(stmt, pStmt, colIdx));
                                break;
                            case raw.SQLITE_FLOAT:
                                writer.WriteNumberValue(pStmt != 0 ? NativeSqlite.ColumnDouble(pStmt, colIdx) : raw.sqlite3_column_double(stmt, colIdx));
                                break;
                            default:
                                writer.WriteStringValue(ColTextSpan(stmt, pStmt, colIdx));
                                break;
                        }
                    }
                    if (wroteExtraHeader)
                    {
                        writer.WriteEndObject();
                    }
                }
                writer.WriteEndObject();
                writer.Flush();
                buffer.Write("\n"u8);
                messageCount++;
                if (buffer.WrittenCount >= ExportFlushThresholdBytes)
                {
                    if (await FlushBufferAsync(buffer, destination, cancellationToken).ConfigureAwait(false) is { } fail)
                    {
                        return (default, fail);
                    }
                }
            }
            var resetRc = Reset(stmt, pStmt);
            if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
            jHealthy = jReset = true;
        }
        finally
        {
            jLease.Return(jHealthy, alreadyReset: jReset);
        }

        Borrow(hasDeleted ? ExportDedupSql : ExportDedupLegacySql, out var kLease);
        var kHealthy = false;
        var kReset = false;
        try
        {
            var stmt = kLease.Stmt!;
            var pStmt = kLease.StmtPtr;
            BindInt64(stmt, pStmt, 1, _now);
            while (true)
            {
                var rc = StepStmt(stmt, pStmt);
                if (rc == raw.SQLITE_DONE) { break; }
                if (rc != raw.SQLITE_ROW) { ThrowSqliteError(rc); }
                var queueSpan = ColTextSpan(stmt, pStmt, 0);
                if (!hasDeleted && !maxAttemptsByQueue.ContainsKey(Encoding.UTF8.GetString(queueSpan)))
                {
                    continue;
                }
                var tokenSpan = ColTextSpan(stmt, pStmt, 1);
                var msgIdSpan = ColTextSpan(stmt, pStmt, 2);
                var expires = ColInt64(stmt, pStmt, 3);
                writer.Reset(buffer);
                writer.WriteStartObject();
                writer.WriteString("type"u8, "queueDedup"u8);
                writer.WriteString("queue"u8, queueSpan);
                writer.WriteString("key"u8, tokenSpan);
                writer.WriteString("messageId"u8, msgIdSpan);
                var expLen = StoredDocumentJsonConverter.WriteUtcTimestampIsoZ(At(expires), tsBuf);
                writer.WriteString("expiresAt"u8, tsBuf.AsSpan(0, expLen));
                writer.WriteEndObject();
                writer.Flush();
                buffer.Write("\n"u8);
                dedupCount++;
                if (buffer.WrittenCount >= ExportFlushThresholdBytes)
                {
                    if (await FlushBufferAsync(buffer, destination, cancellationToken).ConfigureAwait(false) is { } fail)
                    {
                        return (default, fail);
                    }
                }
            }
            var resetRc = Reset(stmt, pStmt);
            if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
            kHealthy = kReset = true;
        }
        finally
        {
            kLease.Return(kHealthy, alreadyReset: kReset);
        }

        if (buffer.WrittenCount > 0 && await FlushBufferAsync(buffer, destination, cancellationToken).ConfigureAwait(false) is { } finalFail)
        {
            return (default, finalFail);
        }

        return (new QueueExportCounts(queueCount, messageCount, dedupCount), null);
    }

    private static async ValueTask<StorageFailure?> FlushBufferAsync(
        ArrayBufferWriter<byte> buffer,
        PipeWriter destination,
        CancellationToken cancellationToken)
    {
        destination.Write(buffer.WrittenSpan);
        buffer.ResetWrittenCount();
        var flushed = await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return flushed.IsCanceled || flushed.IsCompleted
            ? new StorageFailure("The export destination stopped accepting data.")
            : null;
    }
}
