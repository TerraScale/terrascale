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
    private const long DedupWindowMs = 86_400_000L;
    private const long PruneCheckIntervalMs = 60_000L;
    private const int ClearBindingsThresholdBytes = 65_536;
    private const int BindScratchSize = 262_144;

    private const string Schema = """
        CREATE TABLE IF NOT EXISTS _ts_queues (
            name TEXT PRIMARY KEY, version INTEGER NOT NULL, attempts INTEGER NOT NULL, visibility INTEGER NOT NULL,
            enqueued INTEGER NOT NULL, acknowledged INTEGER NOT NULL
        ) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS _ts_jobs (
            seq INTEGER PRIMARY KEY, queue TEXT NOT NULL, id TEXT NOT NULL, body TEXT NOT NULL, created INTEGER NOT NULL,
            due INTEGER NOT NULL, lane TEXT, attempt INTEGER NOT NULL, lease TEXT, dead INTEGER NOT NULL,
            broker_state INTEGER NOT NULL DEFAULT 0, dispatch_gen INTEGER NOT NULL DEFAULT 1, broker_seq INTEGER NOT NULL DEFAULT 0
        );
        CREATE INDEX IF NOT EXISTS _ts_jobs_due ON _ts_jobs(queue,dead,due);
        CREATE UNIQUE INDEX IF NOT EXISTS _ts_jobs_id ON _ts_jobs(queue,id);
        CREATE UNIQUE INDEX IF NOT EXISTS _ts_jobs_active ON _ts_jobs(queue,id) WHERE lease IS NOT NULL OR dead=1;
        CREATE INDEX IF NOT EXISTS _ts_jobs_lane ON _ts_jobs(queue,lane,seq) WHERE dead=0 AND lane IS NOT NULL;
        CREATE INDEX IF NOT EXISTS _ts_jobs_outbox ON _ts_jobs(queue,broker_state,due,seq) WHERE dead=0 AND broker_state=0;
        CREATE INDEX IF NOT EXISTS _ts_jobs_outbox_all ON _ts_jobs(broker_state,due) WHERE dead=0 AND broker_state=0;
        CREATE TABLE IF NOT EXISTS _ts_job_keys (
            queue TEXT NOT NULL, token TEXT NOT NULL, id TEXT NOT NULL, expires INTEGER NOT NULL, PRIMARY KEY(queue,token)
        ) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS _ts_job_expiry ON _ts_job_keys(expires);
        """;

    private const string Head = """
        (j.lane IS NULL OR NOT EXISTS (
            SELECT 1 FROM _ts_jobs p WHERE p.queue=j.queue AND p.dead=0 AND p.lane=j.lane AND p.seq<j.seq
        ))
        """;

    private const string SchemaCheckSql = "SELECT 1 FROM sqlite_schema WHERE name='_ts_queues' AND type='table'";
    private const string BrokerColumnCheckSql = "SELECT 1 FROM pragma_table_info('_ts_jobs') WHERE name='broker_state'";
    private const string BrokerMigrationSql = """
        ALTER TABLE _ts_jobs ADD COLUMN broker_state INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE _ts_jobs ADD COLUMN dispatch_gen INTEGER NOT NULL DEFAULT 1;
        ALTER TABLE _ts_jobs ADD COLUMN broker_seq INTEGER NOT NULL DEFAULT 0;
        CREATE UNIQUE INDEX IF NOT EXISTS _ts_jobs_id ON _ts_jobs(queue,id);
        CREATE INDEX IF NOT EXISTS _ts_jobs_outbox ON _ts_jobs(queue,broker_state,due,seq) WHERE dead=0 AND broker_state=0;
        CREATE INDEX IF NOT EXISTS _ts_jobs_outbox_all ON _ts_jobs(broker_state,due) WHERE dead=0 AND broker_state=0;
        """;
    private const string JobIdIndexCheckSql = "SELECT 1 FROM sqlite_schema WHERE tbl_name='_ts_jobs' AND type='index' AND (name='_ts_jobs_id' OR name LIKE 'sqlite_autoindex__ts_jobs_%')";
    private const string ReplicaIdIndexSql = "CREATE UNIQUE INDEX IF NOT EXISTS _ts_jobs_id ON _ts_jobs(queue,id);";
    private const string LoadSql = "SELECT version,attempts,visibility,enqueued,acknowledged FROM _ts_queues WHERE name=?1";
    private const string UpsertQueueSql = "INSERT OR REPLACE INTO _ts_queues(name,version,attempts,visibility,enqueued,acknowledged) VALUES(?1,?2,?3,?4,?5,?6)";
    private const string BumpQueueEnqueuedSql = "INSERT INTO _ts_queues(name,version,attempts,visibility,enqueued,acknowledged) VALUES(?1,1,5,30,?2,0) ON CONFLICT(name) DO UPDATE SET version=version+1,enqueued=enqueued+excluded.enqueued RETURNING version,attempts,visibility,enqueued,acknowledged";
    private const string BumpQueueEnqueuedNoRetSql = "INSERT INTO _ts_queues(name,version,attempts,visibility,enqueued,acknowledged) VALUES(?1,1,5,30,?2,0) ON CONFLICT(name) DO UPDATE SET version=version+1,enqueued=enqueued+excluded.enqueued";
    private const string BumpQueueAckSql = "UPDATE _ts_queues SET version=version+1,acknowledged=acknowledged+1 WHERE name=?1 RETURNING version,attempts,visibility,enqueued,acknowledged";
    private const string BumpQueueAckNoRetSql = "UPDATE _ts_queues SET version=version+1,acknowledged=acknowledged+1 WHERE name=?1";
    private const string BumpQueueVersionSql = "UPDATE _ts_queues SET version=version+1 WHERE name=?1 RETURNING version,attempts,visibility,enqueued,acknowledged";
    private const string BumpQueueVersionNoRetSql = "UPDATE _ts_queues SET version=version+1 WHERE name=?1";
    private const string UpdateJobSql = "UPDATE _ts_jobs SET due=?2,attempt=?3,lease=?4,dead=?5 WHERE queue=?1 AND id=?6";
    private const string UpdateJobBySeqSql = "UPDATE _ts_jobs SET due=?2,attempt=?3,lease=?4,dead=?5 WHERE seq=?1";
    private const string ReplayJobSql = "UPDATE _ts_jobs SET due=?2,attempt=0,lease=NULL,dead=0,broker_state=0,dispatch_gen=dispatch_gen+1,broker_seq=0,seq=(SELECT MAX(seq)+1 FROM _ts_jobs) WHERE queue=?1 AND id=?3";
    private const string ReplayJobBySeqSql = "UPDATE _ts_jobs SET due=?2,attempt=0,lease=NULL,dead=0,broker_state=0,dispatch_gen=dispatch_gen+1,broker_seq=0,seq=(SELECT MAX(seq)+1 FROM _ts_jobs) WHERE seq=?1";
    private const string DeleteJobSql = "DELETE FROM _ts_jobs WHERE queue=?1 AND id=?2";
    private const string FindKeySql = "SELECT id FROM _ts_job_keys WHERE queue=?1 AND token=?2 AND expires>?3";
    private const string UpsertKeySql = "INSERT OR REPLACE INTO _ts_job_keys(queue,token,id,expires) VALUES(?1,?2,?3,?4)";
    private const string MinKeyExpirySql = "SELECT MIN(expires) FROM _ts_job_keys";
    private const string PruneKeysSql = "DELETE FROM _ts_job_keys WHERE (queue,token) IN (SELECT queue,token FROM _ts_job_keys WHERE expires<=?1 LIMIT 250)";

    private const string StatsAllSql = """
        SELECT q.name,q.attempts,q.visibility,q.enqueued,q.acknowledged,
            COUNT(*) FILTER(WHERE j.dead=0 AND j.due<=?1 AND (j.lease IS NULL OR j.attempt<q.attempts)),
            COUNT(*) FILTER(WHERE j.dead=0 AND j.due>?1 AND j.lease IS NULL),
            COUNT(*) FILTER(WHERE j.dead=0 AND j.due>?1 AND j.lease IS NOT NULL),
            COUNT(*) FILTER(WHERE j.dead=1 OR (j.lease IS NOT NULL AND j.attempt>=q.attempts AND j.due<=?1)),
            MIN(j.created) FILTER(WHERE j.dead=0 AND (j.lease IS NULL OR j.attempt<q.attempts OR j.due>?1))
        FROM _ts_queues q LEFT JOIN _ts_jobs j ON j.queue=q.name
        GROUP BY q.name ORDER BY q.name
        """;

    private const string StatsOneSql = """
        SELECT q.name,q.attempts,q.visibility,q.enqueued,q.acknowledged,
            COUNT(*) FILTER(WHERE j.dead=0 AND j.due<=?1 AND (j.lease IS NULL OR j.attempt<q.attempts)),
            COUNT(*) FILTER(WHERE j.dead=0 AND j.due>?1 AND j.lease IS NULL),
            COUNT(*) FILTER(WHERE j.dead=0 AND j.due>?1 AND j.lease IS NOT NULL),
            COUNT(*) FILTER(WHERE j.dead=1 OR (j.lease IS NOT NULL AND j.attempt>=q.attempts AND j.due<=?1)),
            MIN(j.created) FILTER(WHERE j.dead=0 AND (j.lease IS NULL OR j.attempt<q.attempts OR j.due>?1))
        FROM _ts_queues q LEFT JOIN _ts_jobs j ON j.queue=q.name
        WHERE q.name=?2 GROUP BY q.name
        """;

    private static readonly SearchValues<char> NameChars = SearchValues.Create("0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz_:-");
    private static readonly int[] ChunkSizes = [100, 50, 25, 10, 5, 1];
    private static readonly string[] InsertSimpleSqls = BuildInsertSqls(simple: true);
    private static readonly string[] InsertGeneralSqls = BuildInsertSqls(simple: false);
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

    internal QueueStore(SqliteConnection connection, SqliteTransaction transaction, long now)
    {
        _transaction = transaction;
        _now = now;
        _db = SqliteRaw.GetHandle(connection);
        _rawState = SqliteAdapter.GetPooledHandleState(_db);
        _handleState = HandleStates.GetOrCreateValue(_db);
        _exclusive = _rawState is { IsExclusiveHot: true };
        _fastStep = _rawState is { IsExclusiveHot: true, HasProgressHandler: false };
    }

    internal QueueStore(sqlite3 db, RawHandleState? rawState, long now)
    {
        _transaction = null;
        _now = now;
        _db = db;
        _rawState = rawState;
        _handleState = HandleStates.GetOrCreateValue(db);
        _exclusive = rawState is { IsExclusiveHot: true };
        _fastStep = rawState is { IsExclusiveHot: true, HasProgressHandler: false };
    }

    internal sealed record Settings(string Name, long Version = 0, int Attempts = 5, int Visibility = 30, long Enqueued = 0, long Acknowledged = 0);
    internal sealed record Change(string Id, long Due, int Attempt = 0, string? Lease = null, bool Dead = false,
        JsonElement? Body = null, string? Lane = null, string? Token = null, bool Remove = false, bool Insert = false);
    internal sealed record Delta(Settings Settings, long Timestamp, IReadOnlyList<Change> Changes);

    private readonly record struct QueueMeta(long Version, int Attempts, int Visibility, long Enqueued, long Acknowledged);
    private readonly record struct SendEntry(string Id, long Due, JsonElement Body, string? Lane, string? Token, int BodyBytes);

    private sealed class HandleState
    {
        public bool Verified;
        public bool BaseSchemaVerified;
        public WeakReference<SqliteTransaction>? CreatedInTx;
        public bool CreatedInRawTx;
        public bool HasIdIndex;
        public WeakReference<SqliteTransaction>? CreatedIdIndexInTx;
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

    public static bool ValidName(string? name) =>
        name is { Length: > 0 and <= 96 } && !name.AsSpan().ContainsAnyExcept(NameChars);

    private static QueueFailure Invalid(string message) => new(400, "validation_error", message);
    private static DateTimeOffset At(long ms) => DateTimeOffset.FromUnixTimeMilliseconds(ms);
    private static JsonElement ParseBody(ReadOnlySpan<byte> utf8) => JsonElement.Parse(utf8);

    private static string[] BuildInsertSqls(bool simple)
    {
        var sqls = new string[ChunkSizes.Length];
        var sb = new StringBuilder(4096);
        for (var c = 0; c < ChunkSizes.Length; c++)
        {
            var n = ChunkSizes[c];
            sb.Clear();
            sb.Append("INSERT INTO _ts_jobs(queue,id,body,created,due,lane,attempt,lease,dead) VALUES ");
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
                    sb.Append("(?1,?").Append(p).Append(",?").Append(p + 1).Append(",?2,?").Append(p + 2).Append(",?").Append(p + 3).Append(",0,NULL,0)");
                    p += 4;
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
        if (_handleState.CreatedInRawTx)
        {
            _handleState.Verified = true;
            _handleState.BaseSchemaVerified = true;
            _handleState.HasIdIndex = true;
            _handleState.CreatedInRawTx = false;
        }
    }

    internal void MarkRolledBack()
    {
        _handleState.CreatedInRawTx = false;
    }

    internal void EnsureSchema()
    {
        if (_handleState.Verified) { return; }
        if (_transaction is not null && _handleState.CreatedInTx is { } txRef && txRef.TryGetTarget(out var createdTx) && ReferenceEquals(createdTx, _transaction)) { return; }
        if (_transaction is null && _handleState.CreatedInRawTx) { return; }
        if (CheckSchemaQuery(SchemaCheckSql))
        {
            _handleState.BaseSchemaVerified = true;
            if (CheckSchemaQuery(BrokerColumnCheckSql))
            {
                _handleState.Verified = true;
                _handleState.HasIdIndex = true;
                _handleState.CreatedInTx = null;
                _handleState.CreatedInRawTx = false;
                return;
            }
            var migRc = raw.sqlite3_exec(_db, BrokerMigrationSql);
            if (migRc != raw.SQLITE_OK) { ThrowSqliteError(migRc); }
            if (_transaction is not null) { _handleState.CreatedInTx = new WeakReference<SqliteTransaction>(_transaction); }
            else { _handleState.CreatedInRawTx = true; }
            return;
        }
        var rc = raw.sqlite3_exec(_db, Schema);
        if (rc != raw.SQLITE_OK) { ThrowSqliteError(rc); }
        if (_transaction is not null) { _handleState.CreatedInTx = new WeakReference<SqliteTransaction>(_transaction); }
        else { _handleState.CreatedInRawTx = true; }
    }

    private bool HasSchemaReadOnly()
    {
        if (_handleState.BaseSchemaVerified || _handleState.Verified) { return true; }
        if (!CheckSchemaQuery(SchemaCheckSql)) { return false; }
        _handleState.BaseSchemaVerified = true;
        return true;
    }

    private bool HasBrokerSchemaReadOnly()
    {
        if (_handleState.Verified) { return true; }
        if (!HasSchemaReadOnly()) { return false; }
        if (!CheckSchemaQuery(BrokerColumnCheckSql)) { return false; }
        _handleState.Verified = true;
        _handleState.HasIdIndex = true;
        return true;
    }

    private void EnsureReplicaIdIndex()
    {
        if (_handleState.HasIdIndex) { return; }
        if (_transaction is not null && _handleState.CreatedIdIndexInTx is { } txRef && txRef.TryGetTarget(out var createdTx) && ReferenceEquals(createdTx, _transaction)) { return; }
        if (CheckSchemaQuery(JobIdIndexCheckSql))
        {
            _handleState.HasIdIndex = true;
            _handleState.CreatedIdIndexInTx = null;
            return;
        }
        var rc = raw.sqlite3_exec(_db, ReplicaIdIndexSql);
        if (rc != raw.SQLITE_OK) { ThrowSqliteError(rc); }
        if (_transaction is not null) { _handleState.CreatedIdIndexInTx = new WeakReference<SqliteTransaction>(_transaction); }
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
        return new Settings(name, m.Version, m.Attempts, m.Visibility, m.Enqueued, m.Acknowledged);
    }

    private QueueMeta LoadMeta(ReadOnlySpan<byte> queueUtf8)
    {
        Borrow(LoadSql, out var lease);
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
                    (int)ColInt64(stmt, pStmt, 2), ColInt64(stmt, pStmt, 3), ColInt64(stmt, pStmt, 4))
                : new QueueMeta(0, 5, 30, 0, 0);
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

    private QueueMeta ReadReturningMeta(sqlite3_stmt stmt, nint pStmt, ref bool healthy, ref bool wasReset)
    {
        var rc = StepStmt(stmt, pStmt);
        if (rc != raw.SQLITE_ROW) { ThrowSqliteError(rc == raw.SQLITE_DONE ? raw.SQLITE_ERROR : rc); }
        var result = new QueueMeta(ColInt64(stmt, pStmt, 0), (int)ColInt64(stmt, pStmt, 1),
            (int)ColInt64(stmt, pStmt, 2), ColInt64(stmt, pStmt, 3), ColInt64(stmt, pStmt, 4));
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

    private void MaybePruneKeys(long timestamp, bool insertedKeys)
    {
        if (insertedKeys)
        {
            var newExpiry = timestamp + DedupWindowMs;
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
            case ListQueues:
                return HasSchemaReadOnly() ? Stats(null) : new QueueList([]);
            case DeadQueueCommand d:
                if (!ValidName(d.Queue)) { return Invalid("Use a queue name of 1–96 letters, digits, underscores, colons or hyphens."); }
                return HasSchemaReadOnly() ? Dead(d.Queue) : new QueueDead([]);
            case ReceiveQueueCommand r when r.WaitOnly:
                if (!ValidName(r.Queue)) { return Invalid("Use a queue name of 1–96 letters, digits, underscores, colons or hyphens."); }
                if (r.Limit is < 1 or > 100 || r.VisibilitySeconds is < 1 or > 3600) { return Invalid("Use a limit of 1–100 and visibility of 1–3600 seconds."); }
                if (!HasSchemaReadOnly()) { return new QueueReceived([]); }
                Span<byte> queueBuf = stackalloc byte[96];
                return new QueueReceived([], ReadNextDue(EncodeAscii(r.Queue, queueBuf)));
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
            ConfigureQueueCommand c => c.Queue,
            SendQueueCommand s => s.Queue,
            ReceiveQueueCommand r => r.Queue,
            SettleQueueCommand s => s.Queue,
            DeadQueueCommand d => d.Queue,
            ReplayQueueCommand r => r.Queue,
        };
        if (command is not ListQueues && !ValidName(name)) { return Invalid("Use a queue name of 1–96 letters, digits, underscores, colons or hyphens."); }
        EnsureSchema();
        return command switch
        {
            ListQueues => Stats(null),
            ConfigureQueueCommand c => Configure(c, pending, out mutated),
            SendQueueCommand s => Send(s, pending, out mutated),
            ReceiveQueueCommand r => Receive(r, pending, out mutated),
            SettleQueueCommand s => Settle(s, pending, out mutated),
            DeadQueueCommand d => Dead(d.Queue),
            ReplayQueueCommand r => Replay(r, pending, out mutated),
        };
    }
}
