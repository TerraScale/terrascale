using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SQLitePCL;
using TerraScale.Engine.Replication;

namespace TerraScale.Engine;

internal readonly partial struct QueueStore
{
    private const int PrioritizedFlag = 1;
    private const int MaxCachedOptions = 4_096;

    private const string TopicsTableSql = """
        CREATE TABLE IF NOT EXISTS _ts_queue_topics (
            topic TEXT NOT NULL, queue TEXT NOT NULL, filter TEXT, PRIMARY KEY(topic,queue)
        ) WITHOUT ROWID;
        """;

    private const string OptionsMigrationSql = $"""
        ALTER TABLE _ts_queues ADD COLUMN config TEXT;
        ALTER TABLE _ts_queues ADD COLUMN flags INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE _ts_queues ADD COLUMN rate_start INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE _ts_queues ADD COLUMN rate_count INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE _ts_jobs ADD COLUMN priority INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE _ts_jobs ADD COLUMN expires INTEGER;
        {TopicsTableSql}
        """;

    internal const string PriorityIndexSql = "CREATE INDEX IF NOT EXISTS _ts_jobs_priority ON _ts_jobs(queue,priority DESC,due) WHERE dead=0 AND lane IS NULL AND priority>0;";
    private const string OptionsCheckSql = "SELECT 1 FROM sqlite_schema WHERE name='_ts_queue_topics' AND type='table'";
    private const string LoadLegacySql = "SELECT version,attempts,visibility,enqueued,acknowledged,deleted,jobs,dead,leased,NULL,0,0,0 FROM _ts_queues WHERE name=?1";
    private const string LoadOptionsSql = "SELECT config FROM _ts_queues WHERE name=?1 AND deleted=0";
    private const string SaveOptionsSql = "UPDATE _ts_queues SET config=?2 WHERE name=?1";
    private const string MarkPrioritizedSql = "UPDATE _ts_queues SET flags=flags|1 WHERE name=?1";
    private const string SaveRateSql = "UPDATE _ts_queues SET rate_start=?2,rate_count=?3 WHERE name=?1";
    private const string DeleteTopicsSql = "DELETE FROM _ts_queue_topics WHERE queue=?1";
    private const string InsertTopicSql = "INSERT OR REPLACE INTO _ts_queue_topics(topic,queue,filter) VALUES(?2,?1,?3)";
    private const string TopicQueuesSql = "SELECT t.queue,t.filter FROM _ts_queue_topics t JOIN _ts_queues q ON q.name=t.queue WHERE t.topic=?1 AND q.deleted=0 ORDER BY t.queue";
    private const string AllTopicsSql = "SELECT t.topic,t.queue,t.filter FROM _ts_queue_topics t JOIN _ts_queues q ON q.name=t.queue WHERE q.deleted=0 ORDER BY t.topic,t.queue LIMIT 2000";
    private const string SetExtrasSql = "UPDATE _ts_jobs SET priority=?3,expires=?4 WHERE queue=?1 AND id=?2";
    private const string ActiveLeasesSql = "SELECT COUNT(*),MIN(due) FROM _ts_jobs WHERE queue=?1 AND due>?2 AND dead=0 AND lease IS NOT NULL";
    private const string ReceivePrioritySql = "SELECT seq,id,body,lane,attempt,created,lease,due,tenant,attempt_limit,expires,traceparent,guest_key,last_error FROM _ts_jobs WHERE queue=?1 AND dead=0 AND lane IS NULL AND priority>0 AND due<=?2 ORDER BY priority DESC,due,seq LIMIT ?3";

    private static readonly ConcurrentDictionary<string, QueueOptions> ParsedOptions = new(StringComparer.Ordinal);

    private bool HasOptionsReadOnly()
    {
        if (_handleState.Verified || _handleState.OptionsVerified) { return true; }
        if (!CheckSchemaQuery(OptionsCheckSql)) { return false; }
        _handleState.OptionsVerified = !SchemaUnsaved;
        return true;
    }

    private static QueueOptions ParseOptions(string? json)
    {
        if (string.IsNullOrEmpty(json)) { return QueueOptions.Default; }
        if (ParsedOptions.TryGetValue(json, out var known)) { return known; }
        QueueOptions parsed;
        try { parsed = JsonSerializer.Deserialize<QueueOptions>(json, EngineJson.Options) ?? QueueOptions.Default; }
        catch (JsonException) { parsed = QueueOptions.Default; }
        if (ParsedOptions.Count >= MaxCachedOptions) { ParsedOptions.Clear(); }
        ParsedOptions[json] = parsed;
        return parsed;
    }

    private QueueOptions LoadOptions(ReadOnlySpan<byte> queueUtf8)
    {
        Borrow(LoadOptionsSql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            var rc = StepStmt(stmt, pStmt);
            if (rc != raw.SQLITE_ROW && rc != raw.SQLITE_DONE) { ThrowSqliteError(rc); }
            var json = rc == raw.SQLITE_ROW ? OptionalText(stmt, pStmt, 0) : null;
            var resetRc = Reset(stmt, pStmt);
            if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
            healthy = wasReset = true;
            return ParseOptions(json);
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private void SaveOptions(ReadOnlySpan<byte> queueUtf8, QueueOptions options)
    {
        RunBound(SaveOptionsSql, queueUtf8, null, options == QueueOptions.Default ? null : JsonSerializer.Serialize(options, EngineJson.Options));
        RunBound(DeleteTopicsSql, queueUtf8);
        foreach (var topic in options.Topics ?? [])
        {
            RunBound(InsertTopicSql, queueUtf8, topic.Topic, topic.Filter is { } filter ? filter.GetRawText() : null);
        }
    }

    private void ClearOptions(ReadOnlySpan<byte> queueUtf8)
    {
        RunBound(SaveOptionsSql, queueUtf8, null, null);
        RunBound(DeleteTopicsSql, queueUtf8);
    }

    private void RunBound(string sql, ReadOnlySpan<byte> queueUtf8, string? second = null, string? third = null)
    {
        Borrow(sql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            if (ReferenceEquals(sql, SaveOptionsSql)) { BindOptional(stmt, pStmt, 2, third); }
            else if (ReferenceEquals(sql, InsertTopicSql))
            {
                BindOptional(stmt, pStmt, 2, second);
                BindOptional(stmt, pStmt, 3, third);
            }
            StepDoneAndReset(stmt, pStmt, ref healthy, ref wasReset);
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private void EnablePriority(ReadOnlySpan<byte> queueUtf8)
    {
        var rc = raw.sqlite3_exec(_db, PriorityIndexSql);
        if (rc != raw.SQLITE_OK) { ThrowSqliteError(rc); }
        RunBound(MarkPrioritizedSql, queueUtf8);
    }

    private void SetExtras(ReadOnlySpan<byte> queueUtf8, string id, int priority, long? expires)
    {
        if (priority <= 0 && expires is null) { return; }
        if (priority > 0) { EnablePriority(queueUtf8); }
        Borrow(SetExtrasSql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            BindText(stmt, pStmt, 2, id);
            BindInt64(stmt, pStmt, 3, priority);
            if (expires is { } at) { BindInt64(stmt, pStmt, 4, at); } else { BindNull(stmt, pStmt, 4); }
            StepDoneAndReset(stmt, pStmt, ref healthy, ref wasReset);
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private static string ContentToken(QueueSend item)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(item.BodyUtf8Span());
        if (item.Group is { } group)
        {
            hash.AppendData("\n"u8);
            hash.AppendData(Encoding.UTF8.GetBytes(group));
        }
        Span<byte> digest = stackalloc byte[32];
        _ = hash.GetHashAndReset(digest);
        return "sha256:" + Convert.ToHexStringLower(digest);
    }

    private readonly record struct Admission(int Limit, DateTimeOffset? OpensAt, long RateStart, long RateCount);

    private Admission Admit(ReadOnlySpan<byte> queueUtf8, in QueueMeta meta, int limit)
    {
        var options = meta.Options;
        if (options is not { LimitsDelivery: true }) { return new Admission(limit, null, 0, 0); }
        if (options.Paused) { return new Admission(0, null, 0, 0); }
        if (options.MaxInFlight is { } most)
        {
            var (active, firstEnds) = CountActiveLeases(queueUtf8);
            if (active >= most) { return new Admission(0, firstEnds is { } ends ? At(ends) : null, 0, 0); }
            limit = (int)Math.Min(limit, most - active);
        }
        if (options.RateLimit is not { } rate) { return new Admission(limit, null, 0, 0); }
        var window = rate.Seconds * 1000L;
        var start = meta.RateStart;
        var count = meta.RateCount;
        if (_now >= start + window || _now < start) { start = _now; count = 0; }
        return count >= rate.Messages
            ? new Admission(0, At(start + window), start, count)
            : new Admission((int)Math.Min(limit, rate.Messages - count), null, start, count);
    }

    private (long Active, long? FirstEnds) CountActiveLeases(ReadOnlySpan<byte> queueUtf8)
    {
        Borrow(ActiveLeasesSql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            BindInt64(stmt, pStmt, 2, _now);
            var rc = StepStmt(stmt, pStmt);
            if (rc != raw.SQLITE_ROW) { ThrowSqliteError(rc == raw.SQLITE_DONE ? raw.SQLITE_ERROR : rc); }
            var active = ColInt64(stmt, pStmt, 0);
            long? first = ColType(stmt, pStmt, 1) == raw.SQLITE_NULL ? null : ColInt64(stmt, pStmt, 1);
            var resetRc = Reset(stmt, pStmt);
            if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
            healthy = wasReset = true;
            return (active, first);
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private void CountDelivered(ReadOnlySpan<byte> queueUtf8, in QueueMeta meta, in Admission admission, int delivered)
    {
        if (delivered == 0 || meta.Options is not { RateLimit: not null }) { return; }
        Borrow(SaveRateSql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            BindInt64(stmt, pStmt, 2, admission.RateStart);
            BindInt64(stmt, pStmt, 3, admission.RateCount + delivered);
            StepDoneAndReset(stmt, pStmt, ref healthy, ref wasReset);
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private DateTimeOffset? NextDeliverable(ReadOnlySpan<byte> queueUtf8, in QueueMeta meta, bool? hasLanes = null)
    {
        if (meta.Options is { LimitsDelivery: true })
        {
            var admission = Admit(queueUtf8, in meta, 1);
            if (admission.Limit == 0) { return admission.OpensAt; }
        }
        return ReadNextDue(queueUtf8, hasLanes: hasLanes);
    }

    private static QueueStats WithOptions(QueueStats stats, QueueOptions options) => ReferenceEquals(options, QueueOptions.Default)
        ? stats
        : stats with
        {
            Paused = options.Paused,
            DeduplicationSeconds = options.DeduplicationSeconds ?? QueueOptions.DefaultDeduplicationSeconds,
            ContentDeduplication = options.ContentDeduplication,
            DropExpired = options.DropExpired,
            MaxInFlight = options.MaxInFlight,
            RateLimit = options.RateLimit,
            Topics = options.Topics is { Count: > 0 } topics ? topics : null,
        };

    private QueueStats WithOptions(QueueStats stats)
    {
        if (!HasOptionsReadOnly()) { return stats; }
        Span<byte> queueBuf = stackalloc byte[96];
        return WithOptions(stats, LoadOptions(EncodeAscii(stats.Name, queueBuf)));
    }

    private byte[] SerializeSettingsDelta(in QueueMeta meta, string queue) => JsonSerializer.SerializeToUtf8Bytes(
        new Delta(new Settings(queue, meta.Version, meta.Attempts, meta.Visibility, meta.Enqueued, meta.Acknowledged, meta.Deleted, meta.Options ?? QueueOptions.Default), _now, []),
        EngineJson.Options);

    private QueueOutcome Cancel(CancelQueueMessageCommand cmd, List<PendingOp>? pending, out bool mutated)
    {
        mutated = false;
        Span<byte> queueBuf = stackalloc byte[96];
        var queueUtf8 = EncodeAscii(cmd.Queue, queueBuf);
        if (string.IsNullOrEmpty(cmd.Id) || LoadJobState(queueUtf8, cmd.Id) is not { } job)
        {
            return new QueueFailure(404, "message_not_found", "The message is not in the queue any more.");
        }
        if (job.Leased && !job.Dead && job.Due > _now)
        {
            return new QueueFailure(409, "message_in_flight", "A worker has the message right now, so it can no longer be cancelled.");
        }
        RemoveWaiting(queueUtf8, cmd.Id, job, pending);
        mutated = true;
        return new QueueMutation(cmd.Id);
    }

    private readonly record struct JobState(long Due, bool Leased, bool Dead);

    private JobState? LoadJobState(ReadOnlySpan<byte> queueUtf8, string id)
    {
        Borrow(LoadJobStateSql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            BindText(stmt, pStmt, 2, id);
            var rc = StepStmt(stmt, pStmt);
            if (rc != raw.SQLITE_ROW && rc != raw.SQLITE_DONE) { ThrowSqliteError(rc); }
            JobState? job = rc == raw.SQLITE_ROW
                ? new JobState(ColInt64(stmt, pStmt, 1), ColType(stmt, pStmt, 3) != raw.SQLITE_NULL, ColInt64(stmt, pStmt, 4) != 0)
                : null;
            var resetRc = Reset(stmt, pStmt);
            if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
            healthy = wasReset = true;
            return job;
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private void RemoveWaiting(ReadOnlySpan<byte> queueUtf8, string id, JobState job, List<PendingOp>? pending)
    {
        _ = DeleteJobIfPresent(queueUtf8, id);
        BumpQueueCountsNoRet(queueUtf8, -1, job.Dead ? -1 : 0, job.Leased && !job.Dead ? -1 : 0);
        if (pending is not null)
        {
            var meta = LoadMeta(queueUtf8);
            pending.Add(new PendingOp(OpLogKinds.Queue, "ts_queues", null, string.Empty, 0, SerializeSingleRemoveDeltaFast(in meta, queueUtf8, _now, id, ack: false)));
        }
    }

    private QueueOutcome Subscribe(SubscribeQueueCommand cmd, List<PendingOp>? pending, out bool mutated)
    {
        mutated = false;
        if (!ValidName(cmd.Topic)) { return Invalid("Use a topic name of 1–96 letters, digits, underscores, colons or hyphens."); }
        if (cmd.Filter is { } filter && QueueFilter.Problem(filter) is { } problem) { return Invalid(problem); }
        Span<byte> queueBuf = stackalloc byte[96];
        var options = LoadOptions(EncodeAscii(cmd.Queue, queueBuf));
        var topics = (options.Topics ?? []).Where(entry => !string.Equals(entry.Topic, cmd.Topic, StringComparison.Ordinal)).ToList();
        if (cmd.Remove)
        {
            if (topics.Count == (options.Topics?.Count ?? 0)) { return new QueueFailure(404, "subscription_not_found", $"Queue '{cmd.Queue}' does not receive topic '{cmd.Topic}'."); }
        }
        else
        {
            if (topics.Count >= QueueOptions.MaxTopics) { return Invalid($"A queue can receive at most {QueueOptions.MaxTopics} topics."); }
            if (ReadTopicQueues(cmd.Topic).Count(entry => entry.Queue != cmd.Queue) >= PublishTopicCommand.MaxQueues) { return Invalid($"A topic can have at most {PublishTopicCommand.MaxQueues} queues."); }
            topics.Add(new QueueSubscription(cmd.Topic, cmd.Filter));
        }
        return Configure(new ConfigureQueueCommand(cmd.Queue), pending, out mutated, options with { Topics = topics.Count == 0 ? null : topics });
    }

    private List<TopicSubscriber> ReadTopicQueues(string topic)
    {
        List<TopicSubscriber> queues = [];
        ReadTopicRows(TopicQueuesSql, topic, (_, queue, filter) => queues.Add(new TopicSubscriber(queue, filter)));
        return queues;
    }

    private void ReadTopicRows(string sql, string? topic, Action<string?, string, JsonElement?> add)
    {
        var offset = topic is null ? 1 : 0;
        Borrow(sql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            if (topic is not null) { BindText(stmt, pStmt, 1, topic); }
            while (true)
            {
                var rc = StepStmt(stmt, pStmt);
                if (rc == raw.SQLITE_DONE) { break; }
                if (rc != raw.SQLITE_ROW) { ThrowSqliteError(rc); }
                add(topic is null ? ColString(stmt, pStmt, 0) : topic, ColString(stmt, pStmt, offset),
                    ColType(stmt, pStmt, offset + 1) == raw.SQLITE_NULL ? null : ParseBody(ColTextSpan(stmt, pStmt, offset + 1)));
            }
            var resetRc = Reset(stmt, pStmt);
            if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
            healthy = wasReset = true;
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private QueueOutcome ListTopics(ListTopicsCommand cmd)
    {
        if (!HasSchemaReadOnly() || !HasOptionsReadOnly()) { return new QueueTopics([]); }
        if (cmd.Topic is { } single)
        {
            if (!ValidName(single)) { return Invalid("Use a topic name of 1–96 letters, digits, underscores, colons or hyphens."); }
            return new QueueTopics([new QueueTopic(single, ReadTopicQueues(single))]);
        }
        List<QueueTopic> topics = [];
        ReadTopicRows(AllTopicsSql, null, (topic, queue, filter) =>
        {
            if (topics.Count == 0 || topics[^1].Topic != topic) { topics.Add(new QueueTopic(topic!, new List<TopicSubscriber>())); }
            ((List<TopicSubscriber>)topics[^1].Queues).Add(new TopicSubscriber(queue, filter));
        });
        return new QueueTopics(topics);
    }

    private QueueOutcome Publish(PublishTopicCommand cmd, List<PendingOp>? pending, out bool mutated)
    {
        mutated = false;
        if (!ValidName(cmd.Topic)) { return Invalid("Use a topic name of 1–96 letters, digits, underscores, colons or hyphens."); }
        if (cmd.Messages is not { Count: > 0 and <= PublishTopicCommand.MaxMessages }) { return Invalid($"Publish 1 to {PublishTopicCommand.MaxMessages} messages at once."); }
        var queues = ReadTopicQueues(cmd.Topic);
        var receipts = new List<TopicDelivery>[cmd.Messages.Count];
        for (var i = 0; i < receipts.Length; i++) { receipts[i] = []; }
        var bodies = new JsonElement[cmd.Messages.Count];
        long copies = 0, bytes = 0;
        for (var i = 0; i < bodies.Length; i++)
        {
            var message = cmd.Messages[i];
            if (SendProblem(message) is { } problem) { return Invalid(problem); }
            if (queues.Exists(static queue => queue.Filter is not null))
            {
                bodies[i] = message.Body.ValueKind != JsonValueKind.Undefined ? message.Body : ParseBody(message.BodyUtf8Span());
            }
        }
        var plan = new List<(string Queue, List<int> Messages)>(queues.Count);
        foreach (var queue in queues)
        {
            List<int> wanted = [];
            for (var i = 0; i < bodies.Length; i++)
            {
                if (queue.Filter is { } filter && !QueueFilter.Matches(filter, bodies[i])) { continue; }
                wanted.Add(i);
                copies++;
                bytes += cmd.Messages[i].BodyUtf8Span().Length;
            }
            if (wanted.Count > 0) { plan.Add((queue.Queue, wanted)); }
        }
        if (copies > PublishTopicCommand.MaxCopies || bytes > PublishTopicCommand.MaxCopiedBytes)
        {
            return Invalid($"One call can create at most {PublishTopicCommand.MaxCopies} messages and {PublishTopicCommand.MaxCopiedBytes / 1024 / 1024} MiB in all queues of the topic together. Publish fewer messages at once.");
        }
        foreach (var (queue, wanted) in plan)
        {
            var sent = Send(new SendQueueCommand(queue, wanted.ConvertAll(index => cmd.Messages[index])), pending, out var added);
            mutated |= added;
            if (sent is not QueueSent { Messages: var made }) { return sent; }
            for (var i = 0; i < wanted.Count; i++) { receipts[wanted[i]].Add(new TopicDelivery(queue, made[i].Id, made[i].Duplicate)); }
        }
        return new TopicPublished(Array.ConvertAll(receipts, static queues => new TopicReceipt(queues)));
    }
}
