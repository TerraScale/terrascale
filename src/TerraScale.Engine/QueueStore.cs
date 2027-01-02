using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

internal readonly partial struct QueueStore
{
    private const int MaxBodyBytes = 262_144;
    private const int MaxBatchMessages = 250;
    private const int MaxReceiveMessages = 250;
    private const long DedupWindowMs = 86_400_000L;
    private const int MaxDelayMs = 7 * 86_400_000;
    private const long MaxExpiryMs = 14L * 86_400_000;
    private const int MaxErrorLength = 2000;
    private const int MaxReplayIds = 100;
    private const int MaxAdminChunkSize = 250;
    private const string DeadReasonMaxAttempts = "max_attempts";
    private const string DeadReasonExpired = "expired";
    private const long PruneCheckIntervalMs = 60_000L;
    private const int ClearBindingsThresholdBytes = 65_536;
    private const int BindScratchSize = 262_144;

    private const string Schema = $"""
        CREATE TABLE IF NOT EXISTS _ts_queues (
            name TEXT PRIMARY KEY, version INTEGER NOT NULL, attempts INTEGER NOT NULL, visibility INTEGER NOT NULL,
            enqueued INTEGER NOT NULL, acknowledged INTEGER NOT NULL, deleted INTEGER NOT NULL DEFAULT 0,
            jobs INTEGER NOT NULL DEFAULT 0, dead INTEGER NOT NULL DEFAULT 0, leased INTEGER NOT NULL DEFAULT 0,
            config TEXT, flags INTEGER NOT NULL DEFAULT 0, rate_start INTEGER NOT NULL DEFAULT 0, rate_count INTEGER NOT NULL DEFAULT 0
        ) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS _ts_jobs (
            seq INTEGER PRIMARY KEY AUTOINCREMENT, queue TEXT NOT NULL, id TEXT NOT NULL, body TEXT NOT NULL, created INTEGER NOT NULL,
            due INTEGER NOT NULL, lane TEXT, attempt INTEGER NOT NULL, lease TEXT, dead INTEGER NOT NULL,
            last_error TEXT, dead_reason TEXT, tenant TEXT NOT NULL DEFAULT '', attempt_limit INTEGER, traceparent TEXT, guest_key TEXT,
            priority INTEGER NOT NULL DEFAULT 0, expires INTEGER
        );
        CREATE INDEX IF NOT EXISTS _ts_jobs_due ON _ts_jobs(queue,due) WHERE dead=0 AND lane IS NULL;
        CREATE INDEX IF NOT EXISTS _ts_jobs_lane ON _ts_jobs(queue,lane,seq) WHERE dead=0 AND lane IS NOT NULL;
        CREATE INDEX IF NOT EXISTS _ts_jobs_due_grouped ON _ts_jobs(queue,due,seq) WHERE dead=0 AND lane IS NOT NULL;
        CREATE UNIQUE INDEX IF NOT EXISTS _ts_jobs_id ON _ts_jobs(queue,id);
        CREATE INDEX IF NOT EXISTS _ts_jobs_leased ON _ts_jobs(queue,due,attempt) WHERE dead=0 AND lease IS NOT NULL;
        CREATE INDEX IF NOT EXISTS _ts_jobs_dead ON _ts_jobs(queue,due) WHERE dead=1;
        CREATE TABLE IF NOT EXISTS _ts_job_keys (
            queue TEXT NOT NULL, token TEXT NOT NULL, id TEXT NOT NULL, expires INTEGER NOT NULL, PRIMARY KEY(queue,token)
        ) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS _ts_job_expiry ON _ts_job_keys(expires);
        {TopicsTableSql}
        """;

    private const string Head = """
        (j.lane IS NULL OR NOT EXISTS (
            SELECT 1 FROM _ts_jobs p WHERE p.queue=j.queue AND p.dead=0 AND p.lane=j.lane AND p.seq<j.seq
        ))
        """;

    private const string SchemaCheckSql = "SELECT 1 FROM sqlite_schema WHERE name='_ts_queues' AND type='table'";
    private const string JobsIdIndexCheckSql = "SELECT 1 FROM sqlite_schema WHERE name='_ts_jobs_id' AND type='index'";
    private const string JobsIdIndexSql = "CREATE UNIQUE INDEX IF NOT EXISTS _ts_jobs_id ON _ts_jobs(queue,id);";
    private const string JobsLeasedIndexCheckSql = "SELECT 1 FROM sqlite_schema WHERE name='_ts_jobs_leased' AND type='index'";
    private const string JobsLeasedIndexSql = "CREATE INDEX IF NOT EXISTS _ts_jobs_leased ON _ts_jobs(queue,due,attempt) WHERE dead=0 AND lease IS NOT NULL;";
    private const string JobsDeadIndexCheckSql = "SELECT 1 FROM sqlite_schema WHERE name='_ts_jobs_dead' AND type='index'";
    private const string JobsDeadIndexSql = "CREATE INDEX IF NOT EXISTS _ts_jobs_dead ON _ts_jobs(queue,due) WHERE dead=1;";
    private const string JobsDueGroupedIndexCheckSql = "SELECT 1 FROM sqlite_schema WHERE name='_ts_jobs_due_grouped' AND type='index'";
    private const string JobsDueGroupedIndexSql = "CREATE INDEX IF NOT EXISTS _ts_jobs_due_grouped ON _ts_jobs(queue,due,seq) WHERE dead=0 AND lane IS NOT NULL;";
    private const string MetaDeletedCheckSql = "SELECT 1 FROM pragma_table_info('_ts_queues') WHERE name='deleted'";
    private const string MetaDeletedMigrationSql = "ALTER TABLE _ts_queues ADD COLUMN deleted INTEGER NOT NULL DEFAULT 0;";
    private const string MetaCountsCheckSql = "SELECT 1 FROM pragma_table_info('_ts_queues') WHERE name='jobs'";
    private const string MetaCountsMigrationSql = """
        ALTER TABLE _ts_queues ADD COLUMN jobs INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE _ts_queues ADD COLUMN dead INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE _ts_queues ADD COLUMN leased INTEGER NOT NULL DEFAULT 0;
        """;
    private const string MessageMetaCheckSql = "SELECT 1 FROM pragma_table_info('_ts_jobs') WHERE name='last_error'";
    private const string MessageMetaMigrationSql = """
        ALTER TABLE _ts_jobs ADD COLUMN last_error TEXT;
        ALTER TABLE _ts_jobs ADD COLUMN dead_reason TEXT;
        """;
    private const string LoadSql = "SELECT version,attempts,visibility,enqueued,acknowledged,deleted,jobs,dead,leased,config,flags,rate_start,rate_count FROM _ts_queues WHERE name=?1";
    private const string UpsertQueueSql = "INSERT INTO _ts_queues(name,version,attempts,visibility,enqueued,acknowledged,deleted,jobs,dead,leased) VALUES(?1,?2,?3,?4,?5,?6,?7,?8,?9,?10) ON CONFLICT(name) DO UPDATE SET version=excluded.version,attempts=excluded.attempts,visibility=excluded.visibility,enqueued=excluded.enqueued,acknowledged=excluded.acknowledged,deleted=excluded.deleted,jobs=excluded.jobs,dead=excluded.dead,leased=excluded.leased";
    private const string BumpQueueEnqueuedSql = "INSERT INTO _ts_queues(name,version,attempts,visibility,enqueued,acknowledged,deleted,jobs,dead,leased) VALUES(?1,1,5,30,?2,0,0,?2,0,0) ON CONFLICT(name) DO UPDATE SET version=version+1,enqueued=enqueued+excluded.enqueued,jobs=jobs+excluded.jobs,deleted=0 RETURNING version,attempts,visibility,enqueued,acknowledged,jobs,dead,leased";
    private const string BumpQueueEnqueuedNoRetSql = "INSERT INTO _ts_queues(name,version,attempts,visibility,enqueued,acknowledged,deleted,jobs,dead,leased) VALUES(?1,1,5,30,?2,0,0,?2,0,0) ON CONFLICT(name) DO UPDATE SET version=version+1,enqueued=enqueued+excluded.enqueued,jobs=jobs+excluded.jobs,deleted=0";
    private const string BumpQueueAckSql = "UPDATE _ts_queues SET version=version+1,acknowledged=acknowledged+1,jobs=MAX(0,jobs-1),leased=MAX(0,leased-1) WHERE name=?1 RETURNING version,attempts,visibility,enqueued,acknowledged,jobs,dead,leased";
    private const string BumpQueueAckNoRetSql = "UPDATE _ts_queues SET version=version+1,acknowledged=acknowledged+1,jobs=MAX(0,jobs-1),leased=MAX(0,leased-1) WHERE name=?1";
    private const string BumpQueueAckBatchSql = "UPDATE _ts_queues SET version=version+1,acknowledged=acknowledged+?2,jobs=MAX(0,jobs-?2),leased=MAX(0,leased-?2) WHERE name=?1 RETURNING version,attempts,visibility,enqueued,acknowledged,jobs,dead,leased";
    private const string BumpQueueAckBatchNoRetSql = "UPDATE _ts_queues SET version=version+1,acknowledged=acknowledged+?2,jobs=MAX(0,jobs-?2),leased=MAX(0,leased-?2) WHERE name=?1";
    private const string BumpQueueVersionSql = "UPDATE _ts_queues SET version=version+1 WHERE name=?1 RETURNING version,attempts,visibility,enqueued,acknowledged,jobs,dead,leased";
    private const string BumpQueueVersionNoRetSql = "UPDATE _ts_queues SET version=version+1 WHERE name=?1";
    private const string BumpQueueCountsNoRetSql = "UPDATE _ts_queues SET version=version+1,jobs=MAX(0,jobs+?2),dead=MAX(0,dead+?3),leased=MAX(0,leased+?4) WHERE name=?1";
    private const string UpdateJobSql = "UPDATE _ts_jobs SET due=?2,attempt=?3,lease=?4,dead=?5 WHERE queue=?1 AND id=?6";
    private const string UpdateJobWithMetaSql = "UPDATE _ts_jobs SET due=?2,attempt=?3,lease=?4,dead=?5,last_error=COALESCE(?7,last_error),dead_reason=?8 WHERE queue=?1 AND id=?6";
    private const string UpdateJobBySeqSql = "UPDATE _ts_jobs SET due=?2,attempt=?3,lease=?4,dead=?5 WHERE seq=?1";
    private const string UpdateDeadJobBySeqSql = "UPDATE _ts_jobs SET due=?2,attempt=?3,lease=NULL,dead=1,dead_reason=?4 WHERE seq=?1";
    private const string RetryJobBySeqSql = "UPDATE _ts_jobs SET due=?2,attempt=?3,lease=NULL,dead=?4,last_error=COALESCE(?5,last_error),dead_reason=?6 WHERE seq=?1";
    private const string ReplayTakeByIdSql = "DELETE FROM _ts_jobs WHERE queue=?1 AND id=?2 RETURNING queue,id,body,created,lane,last_error,tenant,attempt_limit,traceparent,guest_key,priority";
    private const string ReplayTakeBySeqSql = "DELETE FROM _ts_jobs WHERE seq=?1 RETURNING queue,id,body,created,lane,last_error,tenant,attempt_limit,traceparent,guest_key,priority";
    private const string ReplayReinsertSql = "INSERT INTO _ts_jobs(queue,id,body,created,due,lane,attempt,lease,dead,last_error,dead_reason,tenant,attempt_limit,traceparent,guest_key,priority) VALUES(?1,?2,?3,?4,?5,?6,0,NULL,0,?7,NULL,?8,?9,?10,?11,?12)";
    private const string DeleteJobSql = "DELETE FROM _ts_jobs WHERE queue=?1 AND id=?2";
    private const string DeleteKeysForQueueSql = "DELETE FROM _ts_job_keys WHERE queue=?1";
    private const string DeleteKeySql = "DELETE FROM _ts_job_keys WHERE queue=?1 AND token=?2";
    private const string FindKeySql = "SELECT id FROM _ts_job_keys WHERE queue=?1 AND token=?2 AND expires>?3";
    private const string UpsertKeySql = "INSERT OR REPLACE INTO _ts_job_keys(queue,token,id,expires) VALUES(?1,?2,?3,?4)";
    private const string MinKeyExpirySql = "SELECT MIN(expires) FROM _ts_job_keys";
    private const string PruneKeysSql = "DELETE FROM _ts_job_keys WHERE (queue,token) IN (SELECT queue,token FROM _ts_job_keys WHERE expires<=?1 LIMIT 1000)";

    private const string StatsAllSql = """
        SELECT q.name,q.attempts,q.visibility,q.enqueued,q.acknowledged,
            COUNT(*) FILTER(WHERE j.dead=0 AND j.due<=?1 AND (j.lease IS NULL OR j.attempt<COALESCE(j.attempt_limit,q.attempts))),
            COUNT(*) FILTER(WHERE j.dead=0 AND j.due>?1 AND j.lease IS NULL),
            COUNT(*) FILTER(WHERE j.dead=0 AND j.due>?1 AND j.lease IS NOT NULL),
            COUNT(*) FILTER(WHERE j.dead=1 OR (j.lease IS NOT NULL AND j.attempt>=COALESCE(j.attempt_limit,q.attempts) AND j.due<=?1)),
            COUNT(*) FILTER(WHERE j.dead=0 AND j.lease IS NOT NULL AND j.due<=?1 AND j.attempt<COALESCE(j.attempt_limit,q.attempts)),
            MIN(j.due) FILTER(WHERE j.dead=0 AND j.due<=?1 AND (j.lease IS NULL OR j.attempt<COALESCE(j.attempt_limit,q.attempts))),
            MIN(j.due) FILTER(WHERE j.dead=0 AND j.lease IS NOT NULL AND j.due<=?1 AND j.attempt<COALESCE(j.attempt_limit,q.attempts))
        FROM _ts_queues q LEFT JOIN _ts_jobs j ON j.queue=q.name
        WHERE q.deleted=0
        GROUP BY q.name ORDER BY q.name LIMIT ?2
        """;

    private const string StatsPageSql = """
        SELECT q.name,q.attempts,q.visibility,q.enqueued,q.acknowledged,
            COUNT(*) FILTER(WHERE j.dead=0 AND j.due<=?1 AND (j.lease IS NULL OR j.attempt<COALESCE(j.attempt_limit,q.attempts))),
            COUNT(*) FILTER(WHERE j.dead=0 AND j.due>?1 AND j.lease IS NULL),
            COUNT(*) FILTER(WHERE j.dead=0 AND j.due>?1 AND j.lease IS NOT NULL),
            COUNT(*) FILTER(WHERE j.dead=1 OR (j.lease IS NOT NULL AND j.attempt>=COALESCE(j.attempt_limit,q.attempts) AND j.due<=?1)),
            COUNT(*) FILTER(WHERE j.dead=0 AND j.lease IS NOT NULL AND j.due<=?1 AND j.attempt<COALESCE(j.attempt_limit,q.attempts)),
            MIN(j.due) FILTER(WHERE j.dead=0 AND j.due<=?1 AND (j.lease IS NULL OR j.attempt<COALESCE(j.attempt_limit,q.attempts))),
            MIN(j.due) FILTER(WHERE j.dead=0 AND j.lease IS NOT NULL AND j.due<=?1 AND j.attempt<COALESCE(j.attempt_limit,q.attempts))
        FROM _ts_queues q LEFT JOIN _ts_jobs j ON j.queue=q.name
        WHERE q.deleted=0 AND q.name>?3
        GROUP BY q.name ORDER BY q.name LIMIT ?2
        """;

    private const string StatsOneSql = """
        SELECT q.name,q.attempts,q.visibility,q.enqueued,q.acknowledged,
            COUNT(*) FILTER(WHERE j.dead=0 AND j.due<=?1 AND (j.lease IS NULL OR j.attempt<COALESCE(j.attempt_limit,q.attempts))),
            COUNT(*) FILTER(WHERE j.dead=0 AND j.due>?1 AND j.lease IS NULL),
            COUNT(*) FILTER(WHERE j.dead=0 AND j.due>?1 AND j.lease IS NOT NULL),
            COUNT(*) FILTER(WHERE j.dead=1 OR (j.lease IS NOT NULL AND j.attempt>=COALESCE(j.attempt_limit,q.attempts) AND j.due<=?1)),
            COUNT(*) FILTER(WHERE j.dead=0 AND j.lease IS NOT NULL AND j.due<=?1 AND j.attempt<COALESCE(j.attempt_limit,q.attempts)),
            MIN(j.due) FILTER(WHERE j.dead=0 AND j.due<=?1 AND (j.lease IS NULL OR j.attempt<COALESCE(j.attempt_limit,q.attempts))),
            MIN(j.due) FILTER(WHERE j.dead=0 AND j.lease IS NOT NULL AND j.due<=?1 AND j.attempt<COALESCE(j.attempt_limit,q.attempts)),
            MIN(j.due) FILTER(WHERE j.dead=0 AND j.due>?1)
        FROM _ts_queues q LEFT JOIN _ts_jobs j ON j.queue=q.name
        WHERE q.name=?2 AND q.deleted=0 GROUP BY q.name
        """;

    private const string ListNamesSql = "SELECT name FROM _ts_queues WHERE deleted=0 ORDER BY name LIMIT ?1";
    private const string ListNamesPageSql = "SELECT name FROM _ts_queues WHERE deleted=0 AND name>?2 ORDER BY name LIMIT ?1";

    private static readonly int[] ChunkSizes = [100, 50, 25, 10, 5, 1];
    private static readonly string[] InsertSimpleSqls = BuildInsertSqls(simple: true);
    private static readonly string[] InsertGeneralSqls = BuildInsertSqls(simple: false);
    private static readonly string[] InsertWithExtrasSqls = BuildInsertSqls(simple: false, extras: true);
    private static readonly string[] InsertWithLabelsSqls = BuildInsertSqls(simple: false, extras: true, labels: true);
    private static readonly ConditionalWeakTable<sqlite3, HandleState> HandleStates = new();

    [ThreadStatic]
    private static SendEntry[]? _sendBuffer;

    [ThreadStatic]
    private static byte[]? _bindScratch;

    private readonly sqlite3 _db;
    private readonly RawHandleState? _rawState;
    private readonly HandleState _handleState;
    private readonly SqliteTransaction? _transaction;
    private readonly long _now;
    private readonly bool _exclusive;
    private readonly bool _fastStep;
    private readonly bool _compactStorage;

    internal QueueStore(SqliteConnection connection, SqliteTransaction transaction, long now, bool compactStorage = false)
    {
        _transaction = transaction;
        _now = now;
        _db = SqliteRaw.GetHandle(connection);
        _rawState = SqliteAdapter.GetPooledHandleState(_db);
        _handleState = HandleStates.GetOrCreateValue(_db);
        _exclusive = _rawState is { IsExclusiveHot: true };
        _fastStep = _rawState is { IsExclusiveHot: true, HasProgressHandler: false };
        _compactStorage = compactStorage;
    }

    internal QueueStore(sqlite3 db, RawHandleState? rawState, long now, bool compactStorage = false)
    {
        _transaction = null;
        _now = now;
        _db = db;
        _rawState = rawState;
        _handleState = HandleStates.GetOrCreateValue(db);
        _exclusive = rawState is { IsExclusiveHot: true };
        _fastStep = rawState is { IsExclusiveHot: true, HasProgressHandler: false };
        _compactStorage = compactStorage;
    }

    internal sealed record Settings(string Name, long Version = 0, int Attempts = 5, int Visibility = 30, long Enqueued = 0, long Acknowledged = 0, bool Deleted = false, QueueOptions? Config = null);
    internal sealed record DedupKeyEntry(string Token, string Id, long Expires);
    internal sealed record Change(string Id, long Due, int Attempt = 0, string? Lease = null, bool Dead = false,
        JsonElement? Body = null, string? Lane = null, string? Token = null, bool Remove = false, bool Insert = false,
        string? Error = null, string? DeadReason = null, string? Tenant = null, int? AttemptLimit = null, string? Traceparent = null, string? GuestKey = null, long? Created = null, bool Ack = false, int Priority = 0, long? Expires = null, long? KeyExpires = null, bool Released = false);
    internal sealed record Delta(Settings Settings, long Timestamp, IReadOnlyList<Change> Changes, IReadOnlyList<DedupKeyEntry>? DedupKeys = null);

    private readonly record struct QueueMeta(long Version, int Attempts, int Visibility, long Enqueued, long Acknowledged, bool Deleted = false, long Jobs = 0, long Dead = 0, long Leased = 0, QueueOptions? Options = null, int Flags = 0, long RateStart = 0, long RateCount = 0);
    private readonly record struct SendEntry(string Id, long Due, JsonElement Body, string? Lane, string? Token, int BodyBytes, ReadOnlyMemory<byte> RawBodyUtf8 = default, string? Tenant = null, int? AttemptLimit = null, string? Traceparent = null, string? GuestKey = null, int Priority = 0, long? Expires = null)
    {
        public ReadOnlySpan<byte> BodyUtf8Span() =>
            !RawBodyUtf8.IsEmpty ? RawBodyUtf8.Span : System.Runtime.InteropServices.JsonMarshal.GetRawUtf8Value(Body);
    }

    private sealed partial class HandleState
    {
        public bool Verified;
        public bool BaseSchemaVerified;
        public WeakReference<SqliteTransaction>? CreatedInTx;
        public bool CreatedInRawTx;
        public bool MetaDeletedColumnVerified;
        public bool MetaCountsColumnsVerified;
        public bool MessageMetaColumnsVerified;
        public bool OptionsVerified;
        public long NextPruneCheckMs;
    }

    private struct StmtLease
    {
        private readonly RawHandleState? _exclusiveState;
        private readonly string? _sql;
        private CachedStatementLease _cached;
        public readonly sqlite3_stmt? Stmt;
        public readonly nint StmtPtr;

        public StmtLease(RawHandleState state, string sql, sqlite3_stmt stmt, nint ptr)
        {
            _exclusiveState = state;
            _sql = sql;
            _cached = default;
            Stmt = stmt;
            StmtPtr = ptr;
        }

        public StmtLease(CachedStatementLease cached)
        {
            _exclusiveState = null;
            _sql = null;
            _cached = cached;
            Stmt = cached.Stmt;
            StmtPtr = cached.StmtPtr;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Return(bool healthy, bool alreadyReset)
        {
            if (_exclusiveState is not null)
            {
                if (healthy && alreadyReset) { return; }
                if (!healthy || (StmtPtr != 0 ? NativeSqlite.Reset(StmtPtr) : raw.sqlite3_reset(Stmt!)) != raw.SQLITE_OK)
                {
                    SqliteRaw.EvictExclusiveStatement(_exclusiveState, _sql!);
                }
                return;
            }
            _cached.Return(healthy, alreadyReset: alreadyReset);
        }
    }

    public static bool ValidName(string? name) => QueueNames.IsValid(name);

    private static QueueFailure Invalid(string message) => new(400, "validation_error", message);
    private static DateTimeOffset At(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms);
    private static JsonElement ParseBody(ReadOnlySpan<byte> utf8) => JsonElement.Parse(utf8);

    internal const string JobInsertColumns = "queue,id,body,created,due,lane,attempt,lease,dead";

    private static string[] BuildInsertSqls(bool simple, bool extras = false, bool labels = false)
    {
        var sqls = new string[ChunkSizes.Length];
        var sb = new StringBuilder(4096);
        for (var c = 0; c < ChunkSizes.Length; c++)
        {
            var n = ChunkSizes[c];
            sb.Clear();
            sb.Append("INSERT INTO _ts_jobs(").Append(JobInsertColumns);
            if (extras) { sb.Append(",priority,expires"); }
            if (labels) { sb.Append(",tenant,attempt_limit,traceparent,guest_key"); }
            sb.Append(") VALUES ");
            var p = 3;
            for (var i = 0; i < n; i++)
            {
                if (i > 0) { sb.Append(','); }
                if (simple)
                {
                    sb.Append("(?1,?").Append(p).Append(",?").Append(p + 1).Append(",?2,?2,NULL,0,NULL,0)");
                    p += 2;
                }
                else
                {
                    sb.Append("(?1,?").Append(p).Append(",?").Append(p + 1).Append(",?2,?").Append(p + 2).Append(",?").Append(p + 3).Append(",0,NULL,0");
                    if (extras) { sb.Append(",?").Append(p + 4).Append(",?").Append(p + 5); }
                    p += extras ? 6 : 4;
                    if (labels)
                    {
                        sb.Append(",?").Append(p).Append(",?").Append(p + 1).Append(",?").Append(p + 2).Append(",?").Append(p + 3);
                        p += 4;
                    }
                    sb.Append(')');
                }
            }
            sqls[c] = sb.ToString();
        }
        return sqls;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool TryEncodeAscii(string text, Span<byte> buffer, out ReadOnlySpan<byte> utf8)
    {
        if (text.Length <= buffer.Length && Ascii.FromUtf16(text, buffer, out var written) == OperationStatus.Done)
        {
            utf8 = buffer[..written];
            return true;
        }
        utf8 = default;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ReadOnlySpan<byte> EncodeAscii(string text, Span<byte> buffer) =>
        TryEncodeAscii(text, buffer, out var utf8) ? utf8 : Encoding.UTF8.GetBytes(text);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Borrow(string sql, out StmtLease lease)
    {
        if (_exclusive)
        {
            if (SqliteRaw.BorrowExclusiveStatement(_db, _rawState!, sql, out var stmt, out var ptr, skipClearBindings: true) is { } err) { ThrowPrepareError(err); }
            lease = new StmtLease(_rawState!, sql, stmt, ptr);
            return;
        }
        if (SqliteRaw.RentStatement(_db, _rawState, sql, out var cached, skipClearBindings: true) is { } rentErr) { ThrowPrepareError(rentErr); }
        lease = new StmtLease(cached);
    }

    [DoesNotReturn]
    private void ThrowPrepareError(SqliteWriteOutcome err)
    {
        var rc = raw.sqlite3_errcode(_db);
        throw new SqliteException(SqliteRaw.ExtractErrorDetail(err), rc == raw.SQLITE_OK ? raw.SQLITE_ERROR : rc, raw.sqlite3_extended_errcode(_db));
    }

    [DoesNotReturn]
    private void ThrowSqliteError(int rc) =>
        throw new SqliteException(raw.sqlite3_errmsg(_db).utf8_to_string(), rc, raw.sqlite3_extended_errcode(_db));

    [MethodImpl(MethodImplOptions.AggressiveInlining)] private int StepStmt(sqlite3_stmt stmt, nint pStmt) => pStmt != 0 ? (_fastStep ? NativeSqlite.StepFast(pStmt) : NativeSqlite.Step(pStmt)) : raw.sqlite3_step(stmt);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static int Reset(sqlite3_stmt stmt, nint pStmt) => pStmt != 0 ? NativeSqlite.Reset(pStmt) : raw.sqlite3_reset(stmt);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static int ClearBindings(sqlite3_stmt stmt, nint pStmt) => pStmt != 0 ? NativeSqlite.ClearBindings(pStmt) : raw.sqlite3_clear_bindings(stmt);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static void BindUtf8(sqlite3_stmt stmt, nint pStmt, int idx, ReadOnlySpan<byte> utf8) { if (pStmt != 0) { _ = NativeSqlite.BindUtf8(pStmt, idx, utf8); } else { SqliteRaw.BindUtf8(stmt, idx, utf8); } }
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static void BindUtf8Static(sqlite3_stmt stmt, nint pStmt, int idx, ReadOnlySpan<byte> utf8) { if (pStmt != 0) { _ = NativeSqlite.BindUtf8Static(pStmt, idx, utf8); } else { SqliteRaw.BindUtf8(stmt, idx, utf8); } }
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static void BindText(sqlite3_stmt stmt, nint pStmt, int idx, string value) { if (pStmt != 0) { _ = NativeSqlite.BindText(pStmt, idx, value); } else { _ = raw.sqlite3_bind_text(stmt, idx, value); } }
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static void BindInt64(sqlite3_stmt stmt, nint pStmt, int idx, long value) { if (pStmt != 0) { _ = NativeSqlite.BindInt64(pStmt, idx, value); } else { _ = raw.sqlite3_bind_int64(stmt, idx, value); } }
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static void BindNull(sqlite3_stmt stmt, nint pStmt, int idx) { if (pStmt != 0) { _ = NativeSqlite.BindNull(pStmt, idx); } else { _ = raw.sqlite3_bind_null(stmt, idx); } }
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static int ColType(sqlite3_stmt stmt, nint pStmt, int col) => pStmt != 0 ? NativeSqlite.ColumnType(pStmt, col) : raw.sqlite3_column_type(stmt, col);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static long ColInt64(sqlite3_stmt stmt, nint pStmt, int col) => pStmt != 0 ? NativeSqlite.ColumnInt64(pStmt, col) : raw.sqlite3_column_int64(stmt, col);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static ReadOnlySpan<byte> ColTextSpan(sqlite3_stmt stmt, nint pStmt, int col) => pStmt != 0 ? NativeSqlite.ColumnTextSpan(pStmt, col) : raw.sqlite3_column_blob(stmt, col);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static string ColString(sqlite3_stmt stmt, nint pStmt, int col) => pStmt != 0 ? Encoding.UTF8.GetString(NativeSqlite.ColumnTextSpan(pStmt, col)) : raw.sqlite3_column_text(stmt, col).utf8_to_string();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void StepDoneAndReset(sqlite3_stmt stmt, nint pStmt, ref bool healthy, ref bool wasReset)
    {
        var rc = StepStmt(stmt, pStmt);
        if (rc != raw.SQLITE_DONE) { ThrowSqliteError(rc); }
        var resetRc = Reset(stmt, pStmt);
        if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
        healthy = true;
        wasReset = true;
    }

    internal void MarkCommitted()
    {
        PublishPendingDicts();
        if (!_handleState.CreatedInRawTx) { return; }
        _handleState.Verified = true;
        _handleState.BaseSchemaVerified = true;
        _handleState.CreatedInRawTx = false;
    }

    internal bool MarkRolledBack()
    {
        DiscardPendingDicts();
        var lost = SchemaUnsaved;
        _handleState.CreatedInRawTx = false;
        _handleState.CreatedInTx = null;
        return lost;
    }

    private bool SchemaUnsaved => _transaction is null
        ? _handleState.CreatedInRawTx
        : _handleState.CreatedInTx is { } created && created.TryGetTarget(out var tx) && ReferenceEquals(tx, _transaction);

    internal bool EnsureSchema()
    {
        if (_handleState.Verified || SchemaUnsaved) { return false; }
        var sql = Schema;
        if (HasSchemaReadOnly())
        {
            var hasLabels = HasLabels();
            var legacyTenantIndex = hasLabels && CheckSchemaQuery("SELECT 1 FROM sqlite_schema WHERE name='_ts_jobs_tenant' AND (instr(sql,'tenant<>')=0 OR NOT EXISTS (SELECT 1 FROM sqlite_schema WHERE name='_ts_jobs_unlabeled'))");
            var hasDeleted = HasMetaDeletedColumnReadOnly();
            var hasCounts = HasMetaCountsColumnsReadOnly();
            var hasMsgMeta = HasMessageMetaColumnsReadOnly();
            var hasIndex = CheckSchemaQuery(JobsIdIndexCheckSql);
            var hasLeasedIndex = CheckSchemaQuery(JobsLeasedIndexCheckSql);
            var hasDeadIndex = CheckSchemaQuery(JobsDeadIndexCheckSql);
            var hasDueGroupedIndex = CheckSchemaQuery(JobsDueGroupedIndexCheckSql);
            var hasOptions = CheckSchemaQuery(OptionsCheckSql);
            if (hasOptions && hasLabels && !legacyTenantIndex && hasDeleted && hasCounts && hasMsgMeta && hasIndex && hasLeasedIndex && hasDeadIndex && hasDueGroupedIndex)
            {
                _handleState.Verified = true;
                _handleState.CreatedInTx = null;
                _handleState.CreatedInRawTx = false;
                return false;
            }
            var sb = new StringBuilder();
            if (!hasLabels) { sb.Append(LabelMigration); }
            if (legacyTenantIndex) { sb.Append("DROP INDEX _ts_jobs_tenant;"); if (CheckSchemaQuery("SELECT 1 FROM _ts_jobs WHERE tenant<>'' LIMIT 1")) { sb.Append(LabelIndexes); } }
            if (!hasIndex) { sb.Append(JobsIdIndexSql); }
            if (!hasLeasedIndex) { sb.Append(JobsLeasedIndexSql); }
            if (!hasDeadIndex) { sb.Append(JobsDeadIndexSql); }
            if (!hasDueGroupedIndex) { sb.Append(JobsDueGroupedIndexSql); }
            if (!hasDeleted) { sb.Append(MetaDeletedMigrationSql); }
            if (!hasCounts) { sb.Append(MetaCountsMigrationSql); }
            if (!hasMsgMeta) { sb.Append(MessageMetaMigrationSql); }
            if (!hasOptions) { sb.Append(OptionsMigrationSql); }
            sql = sb.ToString();
        }
        var rc = raw.sqlite3_exec(_db, sql);
        if (rc != raw.SQLITE_OK) { ThrowSqliteError(rc); }
        if (_transaction is not null) { _handleState.CreatedInTx = new WeakReference<SqliteTransaction>(_transaction); }
        else { _handleState.CreatedInRawTx = true; }
        return true;
    }

    private bool HasSchemaReadOnly()
    {
        if (_handleState.BaseSchemaVerified || _handleState.Verified) { return true; }
        if (!CheckSchemaQuery(SchemaCheckSql)) { return false; }
        _handleState.BaseSchemaVerified = !SchemaUnsaved;
        return true;
    }

    private bool HasMetaDeletedColumnReadOnly()
    {
        if (_handleState.Verified || _handleState.MetaDeletedColumnVerified) { return true; }
        if (!HasSchemaReadOnly() || !CheckSchemaQuery(MetaDeletedCheckSql)) { return false; }
        _handleState.MetaDeletedColumnVerified = !SchemaUnsaved;
        return true;
    }

    private bool HasMetaCountsColumnsReadOnly()
    {
        if (_handleState.Verified || _handleState.MetaCountsColumnsVerified) { return true; }
        if (!HasSchemaReadOnly() || !CheckSchemaQuery(MetaCountsCheckSql)) { return false; }
        _handleState.MetaCountsColumnsVerified = !SchemaUnsaved;
        return true;
    }

    private bool HasMessageMetaColumnsReadOnly()
    {
        if (_handleState.Verified || _handleState.MessageMetaColumnsVerified) { return true; }
        if (!HasSchemaReadOnly() || !CheckSchemaQuery(MessageMetaCheckSql)) { return false; }
        _handleState.MessageMetaColumnsVerified = !SchemaUnsaved;
        return true;
    }

    private bool CheckSchemaQuery(string sql)
    {
        Borrow(sql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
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

    internal Settings Load(string name)
    {
        Span<byte> queueBuf = stackalloc byte[96];
        var m = LoadMeta(EncodeAscii(name, queueBuf));
        return new Settings(name, m.Version, m.Attempts, m.Visibility, m.Enqueued, m.Acknowledged, m.Deleted);
    }

    private QueueMeta LoadMeta(ReadOnlySpan<byte> queueUtf8)
    {
        Borrow(HasOptionsReadOnly() ? LoadSql : LoadLegacySql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            var rc = StepStmt(stmt, pStmt);
            if (rc != raw.SQLITE_ROW && rc != raw.SQLITE_DONE) { ThrowSqliteError(rc); }
            var result = rc == raw.SQLITE_ROW
                ? new QueueMeta(ColInt64(stmt, pStmt, 0), (int)ColInt64(stmt, pStmt, 1),
                    (int)ColInt64(stmt, pStmt, 2), ColInt64(stmt, pStmt, 3), ColInt64(stmt, pStmt, 4),
                    ColInt64(stmt, pStmt, 5) != 0, ColInt64(stmt, pStmt, 6), ColInt64(stmt, pStmt, 7), ColInt64(stmt, pStmt, 8),
                    ColType(stmt, pStmt, 9) == raw.SQLITE_NULL ? null : ParseOptions(ColString(stmt, pStmt, 9)), (int)ColInt64(stmt, pStmt, 10), ColInt64(stmt, pStmt, 11), ColInt64(stmt, pStmt, 12))
                : new QueueMeta(0, 5, 30, 0, 0, false, 0, 0, 0);
            var resetRc = Reset(stmt, pStmt);
            if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
            healthy = wasReset = true;
            return result;
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private void UpsertQueueMeta(ReadOnlySpan<byte> queueUtf8, in QueueMeta m)
    {
        Borrow(UpsertQueueSql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            BindInt64(stmt, pStmt, 2, m.Version);
            BindInt64(stmt, pStmt, 3, m.Attempts);
            BindInt64(stmt, pStmt, 4, m.Visibility);
            BindInt64(stmt, pStmt, 5, m.Enqueued);
            BindInt64(stmt, pStmt, 6, m.Acknowledged);
            BindInt64(stmt, pStmt, 7, m.Deleted ? 1L : 0L);
            BindInt64(stmt, pStmt, 8, m.Jobs);
            BindInt64(stmt, pStmt, 9, m.Dead);
            BindInt64(stmt, pStmt, 10, m.Leased);
            StepDoneAndReset(stmt, pStmt, ref healthy, ref wasReset);
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private QueueMeta BumpQueueEnqueued(ReadOnlySpan<byte> queueUtf8, int count, bool needMeta)
    {
        Borrow(needMeta ? BumpQueueEnqueuedSql : BumpQueueEnqueuedNoRetSql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            BindInt64(stmt, pStmt, 2, count);
            if (!needMeta)
            {
                StepDoneAndReset(stmt, pStmt, ref healthy, ref wasReset);
                return default;
            }
            return ReadReturningMeta(stmt, pStmt, ref healthy, ref wasReset);
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private QueueMeta BumpQueueRet(string sql, ReadOnlySpan<byte> queueUtf8)
    {
        Borrow(sql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            return ReadReturningMeta(stmt, pStmt, ref healthy, ref wasReset);
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private void BumpQueueNoRet(string sql, ReadOnlySpan<byte> queueUtf8)
    {
        Borrow(sql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            StepDoneAndReset(stmt, pStmt, ref healthy, ref wasReset);
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private void BumpQueueCountsNoRet(ReadOnlySpan<byte> queueUtf8, long jobsDelta, long deadDelta, long leasedDelta)
    {
        Borrow(BumpQueueCountsNoRetSql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8Static(stmt, pStmt, 1, queueUtf8);
            BindInt64(stmt, pStmt, 2, jobsDelta);
            BindInt64(stmt, pStmt, 3, deadDelta);
            BindInt64(stmt, pStmt, 4, leasedDelta);
            StepDoneAndReset(stmt, pStmt, ref healthy, ref wasReset);
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private QueueMeta ReadReturningMeta(sqlite3_stmt stmt, nint pStmt, ref bool healthy, ref bool wasReset)
    {
        var rc = StepStmt(stmt, pStmt);
        if (rc != raw.SQLITE_ROW) { ThrowSqliteError(rc == raw.SQLITE_DONE ? raw.SQLITE_ERROR : rc); }
        var result = new QueueMeta(ColInt64(stmt, pStmt, 0), (int)ColInt64(stmt, pStmt, 1),
            (int)ColInt64(stmt, pStmt, 2), ColInt64(stmt, pStmt, 3), ColInt64(stmt, pStmt, 4),
            false, ColInt64(stmt, pStmt, 5), ColInt64(stmt, pStmt, 6), ColInt64(stmt, pStmt, 7));
        var doneRc = StepStmt(stmt, pStmt);
        if (doneRc != raw.SQLITE_DONE) { ThrowSqliteError(doneRc); }
        var resetRc = Reset(stmt, pStmt);
        if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
        healthy = wasReset = true;
        return result;
    }

    private static SendEntry[] RentSendBuffer()
    {
        var buffer = _sendBuffer;
        if (buffer is not null) { _sendBuffer = null; return buffer; }
        return new SendEntry[SendQueueCommand.MaxCommitMessages];
    }

    private static void ReturnSendBuffer(SendEntry[] buffer, int clearCount)
    {
        if (clearCount > 0) { Array.Clear(buffer, 0, clearCount); }
        _sendBuffer = buffer;
    }

    private static byte[] GetBindScratch() =>
        _bindScratch ??= GC.AllocateUninitializedArray<byte>(BindScratchSize, pinned: true);

    private void MaybePruneKeys(long timestamp, bool insertedKeys, long keyWindowMs = DedupWindowMs)
    {
        if (insertedKeys)
        {
            var newExpiry = timestamp + keyWindowMs;
            if (_handleState.NextPruneCheckMs > newExpiry) { _handleState.NextPruneCheckMs = newExpiry; }
        }
        if (timestamp < _handleState.NextPruneCheckMs) { return; }

        var minExpiry = ReadMinKeyExpiry();
        if (minExpiry is null) { _handleState.NextPruneCheckMs = timestamp + PruneCheckIntervalMs; return; }
        if (minExpiry.Value > timestamp)
        {
            var cap = timestamp + PruneCheckIntervalMs;
            _handleState.NextPruneCheckMs = minExpiry.Value < cap ? minExpiry.Value : cap;
            return;
        }

        Borrow(PruneKeysSql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            BindInt64(lease.Stmt!, lease.StmtPtr, 1, timestamp);
            StepDoneAndReset(lease.Stmt!, lease.StmtPtr, ref healthy, ref wasReset);
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }

        var nextMin = ReadMinKeyExpiry();
        if (nextMin is null) { _handleState.NextPruneCheckMs = timestamp + PruneCheckIntervalMs; }
        else if (nextMin.Value <= timestamp) { _handleState.NextPruneCheckMs = timestamp; }
        else
        {
            var cap = timestamp + PruneCheckIntervalMs;
            _handleState.NextPruneCheckMs = nextMin.Value < cap ? nextMin.Value : cap;
        }
    }

    private long? ReadMinKeyExpiry()
    {
        Borrow(MinKeyExpirySql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            var rc = StepStmt(stmt, pStmt);
            long? result = null;
            if (rc == raw.SQLITE_ROW) { if (ColType(stmt, pStmt, 0) != raw.SQLITE_NULL) { result = ColInt64(stmt, pStmt, 0); } }
            else if (rc != raw.SQLITE_DONE) { ThrowSqliteError(rc); }
            var resetRc = Reset(stmt, pStmt);
            if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
            healthy = wasReset = true;
            return result;
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    internal QueueOutcome RunReadOnly(QueueCommand command)
    {
        switch (command)
        {
            case ListQueues l:
                if (l.Limit is < 1 or > 100) { return Invalid("limit must be an integer between 1 and 100."); }
                if (!HasSchemaReadOnly() || !HasMetaDeletedColumnReadOnly() || !HasMetaCountsColumnsReadOnly()) { return new QueueList([]); }
                return ListQueuesPaged(l);
            case GetQueueCommand g:
                if (!ValidName(g.Queue)) { return Invalid("Use a queue name of 1–96 letters, digits, underscores, colons or hyphens."); }
                if (!HasSchemaReadOnly() || !HasMetaDeletedColumnReadOnly() || !HasMetaCountsColumnsReadOnly()) { return new QueueFailure(404, "queue_not_found", $"Queue '{g.Queue}' was not found."); }
                return GetQueue(g);
            case BrowseQueueMessagesCommand b:
                if (!ValidName(b.Queue)) { return Invalid("Use a queue name of 1–96 letters, digits, underscores, colons or hyphens."); }
                if (b.Limit is < 1 or > 100) { return Invalid("limit must be an integer between 1 and 100."); }
                if (!IsValidMessageState(b.State)) { return Invalid("state must be one of ready, delayed, in_flight or dead."); }
                if (!HasSchemaReadOnly() || !HasMetaDeletedColumnReadOnly() || !HasMessageMetaColumnsReadOnly()) { return new QueueFailure(404, "queue_not_found", $"Queue '{b.Queue}' was not found."); }
                return BrowseMessages(b);
            case GetQueueMessageCommand m:
                if (!ValidName(m.Queue)) { return Invalid("Use a queue name of 1–96 letters, digits, underscores, colons or hyphens."); }
                if (string.IsNullOrEmpty(m.Id)) { return Invalid("Message ID is required."); }
                if (!HasSchemaReadOnly() || !HasMetaDeletedColumnReadOnly() || !HasMessageMetaColumnsReadOnly()) { return new QueueFailure(404, "queue_not_found", $"Queue '{m.Queue}' was not found."); }
                return GetMessage(m);
            case ReceiveQueueCommand r when r.WaitOnly:
                if (!ValidName(r.Queue)) { return Invalid("Use a queue name of 1–96 letters, digits, underscores, colons or hyphens."); }
                if (r.Limit is < 1 or > MaxReceiveMessages || r.VisibilitySeconds is < 1 or > 3600) { return Invalid("Use a limit of 1–250 and visibility of 1–3600 seconds."); }
                if (!HasSchemaReadOnly() || !HasMetaDeletedColumnReadOnly()) { return new QueueReceived([]); }
                Span<byte> queueBuf = stackalloc byte[96];
                var meta = LoadMeta(EncodeAscii(r.Queue, queueBuf));
                if (meta.Version == 0 || meta.Deleted) { return new QueueReceived([]); }
                return new QueueReceived([], NextDeliverable(EncodeAscii(r.Queue, queueBuf), in meta));
            case ListTopicsCommand t:
                return ListTopics(t);
            default:
                return Invalid("Command is not read-only.");
        }
    }

    internal QueueOutcome Run(QueueCommand command, List<PendingOp>? pending, out bool mutated)
    {
        mutated = false;
        var name = command switch
        {
            ListQueues => null,
            GetQueueCommand g => g.Queue,
            ConfigureQueueCommand c => c.Queue,
            DeleteQueueCommand d => d.Queue,
            SendQueueCommand s => s.Queue,
            ReceiveQueueCommand r => r.Queue,
            SettleQueueCommand s => s.Queue,
            BrowseQueueMessagesCommand b => b.Queue,
            GetQueueMessageCommand m => m.Queue,
            ReplayQueueCommand r => r.Queue,
            PurgeQueueCommand p => p.Queue,
            SubscribeQueueCommand s => s.Queue,
            CancelQueueMessageCommand c => c.Queue,
            ReleaseQueueMessagesCommand r => r.Queue,
            PublishTopicCommand or ListTopicsCommand => null,
        };
        if (command is not (ListQueues or PublishTopicCommand or ListTopicsCommand) && !ValidName(name)) { return Invalid("Use a queue name of 1–96 letters, digits, underscores, colons or hyphens."); }
        EnsureSchema();
        return command switch
        {
            ListQueues l => ListQueuesPaged(l),
            GetQueueCommand g => GetQueue(g),
            ConfigureQueueCommand c => Configure(c, pending, out mutated),
            DeleteQueueCommand d => DeleteQueue(d, pending, out mutated),
            SendQueueCommand s => Send(s, pending, out mutated),
            ReceiveQueueCommand r => Receive(r, pending, out mutated),
            SettleQueueCommand s => Settle(s, pending, out mutated),
            BrowseQueueMessagesCommand b => BrowseMessages(b),
            GetQueueMessageCommand m => GetMessage(m),
            ReplayQueueCommand r => Replay(r, pending, out mutated),
            PurgeQueueCommand p => Purge(p, pending, out mutated),
            SubscribeQueueCommand s => Subscribe(s, pending, out mutated),
            CancelQueueMessageCommand c => Cancel(c, pending, out mutated),
            ReleaseQueueMessagesCommand r => Release(r, pending, out mutated),
            PublishTopicCommand p => Publish(p, pending, out mutated),
            ListTopicsCommand t => ListTopics(t),
        };
    }
}
