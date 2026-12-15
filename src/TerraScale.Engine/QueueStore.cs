using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

internal sealed partial class QueueStore
{
    private const int MaxBodyBytes = 262_144;
    private const int MaxBatchMessages = 250;
    private const long DedupWindowMs = 86_400_000L;
    private const long PruneCheckIntervalMs = 60_000L;
    private const int ClearBindingsThresholdBytes = 65_536;

    private const string Schema = """
        CREATE TABLE IF NOT EXISTS _ts_queues (
            name TEXT PRIMARY KEY, version INTEGER NOT NULL, attempts INTEGER NOT NULL, visibility INTEGER NOT NULL,
            enqueued INTEGER NOT NULL, acknowledged INTEGER NOT NULL
        ) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS _ts_jobs (
            seq INTEGER PRIMARY KEY, queue TEXT NOT NULL, id TEXT NOT NULL, body TEXT NOT NULL, created INTEGER NOT NULL,
            due INTEGER NOT NULL, lane TEXT, attempt INTEGER NOT NULL, lease TEXT, dead INTEGER NOT NULL, UNIQUE(queue,id)
        );
        CREATE INDEX IF NOT EXISTS _ts_jobs_due ON _ts_jobs(queue,dead,due);
        CREATE INDEX IF NOT EXISTS _ts_jobs_lane ON _ts_jobs(queue,lane,seq) WHERE dead=0 AND lane IS NOT NULL;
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
    private const string LoadSql = "SELECT version,attempts,visibility,enqueued,acknowledged FROM _ts_queues WHERE name=?1";
    private const string UpsertQueueSql = "INSERT OR REPLACE INTO _ts_queues(name,version,attempts,visibility,enqueued,acknowledged) VALUES(?1,?2,?3,?4,?5,?6)";
    private const string BumpQueueEnqueuedSql = "INSERT INTO _ts_queues(name,version,attempts,visibility,enqueued,acknowledged) VALUES(?1,1,5,30,?2,0) ON CONFLICT(name) DO UPDATE SET version=version+1,enqueued=enqueued+excluded.enqueued RETURNING version,attempts,visibility,enqueued,acknowledged";
    private const string BumpQueueAckSql = "UPDATE _ts_queues SET version=version+1,acknowledged=acknowledged+1 WHERE name=?1 RETURNING version,attempts,visibility,enqueued,acknowledged";
    private const string BumpQueueVersionSql = "UPDATE _ts_queues SET version=version+1 WHERE name=?1 RETURNING version,attempts,visibility,enqueued,acknowledged";
    private const string UpdateJobSql = "UPDATE _ts_jobs SET due=?2,attempt=?3,lease=?4,dead=?5 WHERE queue=?1 AND id=?6";
    private const string ReplayJobSql = "UPDATE _ts_jobs SET due=?2,attempt=0,lease=NULL,dead=0,seq=(SELECT MAX(seq)+1 FROM _ts_jobs) WHERE queue=?1 AND id=?3";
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

    private readonly SqliteTransaction _transaction;
    private readonly long _now;
    private readonly sqlite3 _db;
    private readonly RawHandleState? _rawState;

    internal QueueStore(SqliteConnection connection, SqliteTransaction transaction, long now)
    {
        _transaction = transaction;
        _now = now;
        _db = SqliteRaw.GetHandle(connection);
        _rawState = SqliteAdapter.GetPooledHandleState(_db);
    }

    internal sealed record Settings(string Name, long Version = 0, int Attempts = 5, int Visibility = 30, long Enqueued = 0, long Acknowledged = 0);
    internal sealed record Change(string Id, long Due, int Attempt = 0, string? Lease = null, bool Dead = false,
        JsonElement? Body = null, string? Lane = null, string? Token = null, bool Remove = false, bool Insert = false);
    internal sealed record Delta(Settings Settings, long Timestamp, IReadOnlyList<Change> Changes);

    private readonly record struct SendEntry(string Id, long Due, JsonElement Body, string? Lane, string? Token, int BodyBytes);

    private sealed class HandleState
    {
        public bool Verified;
        public WeakReference<SqliteTransaction>? CreatedInTx;
        public long NextPruneCheckMs;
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
    private static ReadOnlySpan<byte> EncodeAscii(string text, Span<byte> buffer) =>
        text.Length <= buffer.Length && Ascii.FromUtf16(text, buffer, out var written) == OperationStatus.Done
            ? buffer[..written]
            : Encoding.UTF8.GetBytes(text);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Rent(string sql, out CachedStatementLease lease)
    {
        if (SqliteRaw.RentStatement(_db, _rawState, sql, out lease, skipClearBindings: true) is { } err) { ThrowPrepareError(err); }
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static int Step(sqlite3_stmt stmt, nint pStmt) => pStmt != 0 ? NativeSqlite.Step(pStmt) : raw.sqlite3_step(stmt);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static int Reset(sqlite3_stmt stmt, nint pStmt) => pStmt != 0 ? NativeSqlite.Reset(pStmt) : raw.sqlite3_reset(stmt);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static int ClearBindings(sqlite3_stmt stmt, nint pStmt) => pStmt != 0 ? NativeSqlite.ClearBindings(pStmt) : raw.sqlite3_clear_bindings(stmt);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static void BindUtf8(sqlite3_stmt stmt, nint pStmt, int idx, ReadOnlySpan<byte> utf8) { if (pStmt != 0) { _ = NativeSqlite.BindUtf8(pStmt, idx, utf8); } else { SqliteRaw.BindUtf8(stmt, idx, utf8); } }
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static void BindText(sqlite3_stmt stmt, nint pStmt, int idx, string value) { if (pStmt != 0) { _ = NativeSqlite.BindText(pStmt, idx, value); } else { _ = raw.sqlite3_bind_text(stmt, idx, value); } }
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static void BindInt64(sqlite3_stmt stmt, nint pStmt, int idx, long value) { if (pStmt != 0) { _ = NativeSqlite.BindInt64(pStmt, idx, value); } else { _ = raw.sqlite3_bind_int64(stmt, idx, value); } }
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static void BindNull(sqlite3_stmt stmt, nint pStmt, int idx) { if (pStmt != 0) { _ = NativeSqlite.BindNull(pStmt, idx); } else { _ = raw.sqlite3_bind_null(stmt, idx); } }
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static int ColType(sqlite3_stmt stmt, nint pStmt, int col) => pStmt != 0 ? NativeSqlite.ColumnType(pStmt, col) : raw.sqlite3_column_type(stmt, col);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static long ColInt64(sqlite3_stmt stmt, nint pStmt, int col) => pStmt != 0 ? NativeSqlite.ColumnInt64(pStmt, col) : raw.sqlite3_column_int64(stmt, col);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static ReadOnlySpan<byte> ColTextSpan(sqlite3_stmt stmt, nint pStmt, int col) => pStmt != 0 ? NativeSqlite.ColumnTextSpan(pStmt, col) : raw.sqlite3_column_blob(stmt, col);
    [MethodImpl(MethodImplOptions.AggressiveInlining)] private static string ColString(sqlite3_stmt stmt, nint pStmt, int col) => pStmt != 0 ? Encoding.UTF8.GetString(NativeSqlite.ColumnTextSpan(pStmt, col)) : raw.sqlite3_column_text(stmt, col).utf8_to_string();

    private void StepDoneAndReset(sqlite3_stmt stmt, nint pStmt, ref bool healthy, ref bool wasReset)
    {
        var rc = Step(stmt, pStmt);
        if (rc != raw.SQLITE_DONE) { ThrowSqliteError(rc); }
        var resetRc = Reset(stmt, pStmt);
        if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
        healthy = true;
        wasReset = true;
    }

    internal void EnsureSchema()
    {
        var state = HandleStates.GetOrCreateValue(_db);
        if (state.Verified) { return; }
        if (state.CreatedInTx is { } txRef && txRef.TryGetTarget(out var createdTx) && ReferenceEquals(createdTx, _transaction)) { return; }
        if (HasQueueSchema())
        {
            state.Verified = true;
            state.CreatedInTx = null;
            return;
        }
        var rc = raw.sqlite3_exec(_db, Schema);
        if (rc != raw.SQLITE_OK) { ThrowSqliteError(rc); }
        state.CreatedInTx = new WeakReference<SqliteTransaction>(_transaction);
    }

    private bool HasQueueSchema()
    {
        Rent(SchemaCheckSql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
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

    internal Settings Load(string name)
    {
        Span<byte> queueBuf = stackalloc byte[96];
        return Load(name, EncodeAscii(name, queueBuf));
    }

    private Settings Load(string name, ReadOnlySpan<byte> queueUtf8)
    {
        Rent(LoadSql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8(stmt, pStmt, 1, queueUtf8);
            var rc = Step(stmt, pStmt);
            if (rc != raw.SQLITE_ROW && rc != raw.SQLITE_DONE) { ThrowSqliteError(rc); }
            var result = rc == raw.SQLITE_ROW
                ? new Settings(name, ColInt64(stmt, pStmt, 0), (int)ColInt64(stmt, pStmt, 1),
                    (int)ColInt64(stmt, pStmt, 2), ColInt64(stmt, pStmt, 3), ColInt64(stmt, pStmt, 4))
                : new Settings(name);
            var resetRc = Reset(stmt, pStmt);
            if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
            healthy = wasReset = true;
            return result;
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private void UpsertQueueMeta(ReadOnlySpan<byte> queueUtf8, Settings s)
    {
        Rent(UpsertQueueSql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8(stmt, pStmt, 1, queueUtf8);
            BindInt64(stmt, pStmt, 2, s.Version);
            BindInt64(stmt, pStmt, 3, s.Attempts);
            BindInt64(stmt, pStmt, 4, s.Visibility);
            BindInt64(stmt, pStmt, 5, s.Enqueued);
            BindInt64(stmt, pStmt, 6, s.Acknowledged);
            StepDoneAndReset(stmt, pStmt, ref healthy, ref wasReset);
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private Settings BumpQueueEnqueued(string name, ReadOnlySpan<byte> queueUtf8, int count)
    {
        Rent(BumpQueueEnqueuedSql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8(stmt, pStmt, 1, queueUtf8);
            BindInt64(stmt, pStmt, 2, count);
            return ReadReturningSettings(name, stmt, pStmt, ref healthy, ref wasReset);
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private Settings BumpQueue(string sql, string name, ReadOnlySpan<byte> queueUtf8)
    {
        Rent(sql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8(stmt, pStmt, 1, queueUtf8);
            return ReadReturningSettings(name, stmt, pStmt, ref healthy, ref wasReset);
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private Settings ReadReturningSettings(string name, sqlite3_stmt stmt, nint pStmt, ref bool healthy, ref bool wasReset)
    {
        var rc = Step(stmt, pStmt);
        if (rc != raw.SQLITE_ROW) { ThrowSqliteError(rc == raw.SQLITE_DONE ? raw.SQLITE_ERROR : rc); }
        var result = new Settings(name, ColInt64(stmt, pStmt, 0), (int)ColInt64(stmt, pStmt, 1),
            (int)ColInt64(stmt, pStmt, 2), ColInt64(stmt, pStmt, 3), ColInt64(stmt, pStmt, 4));
        var doneRc = Step(stmt, pStmt);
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
        return new SendEntry[MaxBatchMessages];
    }

    private static void ReturnSendBuffer(SendEntry[] buffer, int clearCount)
    {
        if (clearCount > 0) { Array.Clear(buffer, 0, clearCount); }
        _sendBuffer = buffer;
    }

    internal void Apply(Delta delta)
    {
        var s = delta.Settings;
        Span<byte> queueBuf = stackalloc byte[96];
        var queueUtf8 = EncodeAscii(s.Name, queueBuf);
        UpsertQueueMeta(queueUtf8, s);
        var changes = delta.Changes;
        if (changes.Count == 0) { return; }

        var allInsert = changes.Count <= MaxBatchMessages;
        var simpleUniform = true;
        var hasAnyToken = false;
        for (var i = 0; i < changes.Count; i++)
        {
            var item = changes[i];
            if (item.Remove || !item.Insert)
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
            try
            {
                for (var i = 0; i < changes.Count; i++)
                {
                    var item = changes[i];
                    var body = item.Body is { ValueKind: not JsonValueKind.Undefined } b ? b : EngineJson.NullElement;
                    buffer[i] = new SendEntry(item.Id, item.Due, body, item.Lane, item.Token, JsonMarshal.GetRawUtf8Value(body).Length);
                }
                var entries = buffer.AsSpan(0, changes.Count);
                InsertSendEntries(queueUtf8, delta.Timestamp, entries, simpleUniform);
                if (hasAnyToken) { InsertSendKeys(queueUtf8, delta.Timestamp, entries); }
            }
            finally { ReturnSendBuffer(buffer, changes.Count); }
            MaybePruneKeys(delta.Timestamp, hasAnyToken);
            return;
        }

        ApplyMixedChanges(queueUtf8, delta.Timestamp, changes, hasAnyToken);
    }

    private void ApplyMixedChanges(ReadOnlySpan<byte> queueUtf8, long timestamp, IReadOnlyList<Change> changes, bool hasAnyToken)
    {
        CachedStatementLease removeLease = default, insertLease = default, updateLease = default, keyLease = default;
        bool removeRented = false, insertRented = false, updateRented = false, keyRented = false;
        bool removeHealthy = false, insertHealthy = false, updateHealthy = false, keyHealthy = false;
        bool removeReset = false, insertReset = false, updateReset = false, keyReset = false;
        var expires = timestamp + DedupWindowMs;
        Span<byte> idBuf = stackalloc byte[64];

        try
        {
            for (var i = 0; i < changes.Count; i++)
            {
                var item = changes[i];
                var idUtf8 = EncodeAscii(item.Id, idBuf);
                if (item.Remove)
                {
                    if (!removeRented) { Rent(DeleteJobSql, out removeLease); removeRented = true; BindUtf8(removeLease.Stmt!, removeLease.StmtPtr, 1, queueUtf8); }
                    removeHealthy = removeReset = false;
                    BindUtf8(removeLease.Stmt!, removeLease.StmtPtr, 2, idUtf8);
                    StepDoneAndReset(removeLease.Stmt!, removeLease.StmtPtr, ref removeHealthy, ref removeReset);
                }
                else if (item.Insert)
                {
                    if (!insertRented)
                    {
                        Rent(InsertGeneralSqls[^1], out insertLease);
                        insertRented = true;
                        BindUtf8(insertLease.Stmt!, insertLease.StmtPtr, 1, queueUtf8);
                        BindInt64(insertLease.Stmt!, insertLease.StmtPtr, 2, timestamp);
                    }
                    insertHealthy = insertReset = false;
                    var iStmt = insertLease.Stmt!;
                    var iPtr = insertLease.StmtPtr;
                    BindUtf8(iStmt, iPtr, 3, idUtf8);
                    var bodyUtf8 = item.Body is { ValueKind: not JsonValueKind.Undefined } b ? JsonMarshal.GetRawUtf8Value(b) : "null"u8;
                    BindUtf8(iStmt, iPtr, 4, bodyUtf8);
                    BindInt64(iStmt, iPtr, 5, item.Due);
                    if (item.Lane is not null) { BindText(iStmt, iPtr, 6, item.Lane); } else { BindNull(iStmt, iPtr, 6); }
                    StepDoneAndReset(iStmt, iPtr, ref insertHealthy, ref insertReset);
                    if (bodyUtf8.Length > ClearBindingsThresholdBytes) { _ = ClearBindings(iStmt, iPtr); }
                    if (item.Token is not null)
                    {
                        if (!keyRented)
                        {
                            Rent(UpsertKeySql, out keyLease);
                            keyRented = true;
                            BindUtf8(keyLease.Stmt!, keyLease.StmtPtr, 1, queueUtf8);
                            BindInt64(keyLease.Stmt!, keyLease.StmtPtr, 4, expires);
                        }
                        keyHealthy = keyReset = false;
                        BindText(keyLease.Stmt!, keyLease.StmtPtr, 2, item.Token);
                        BindUtf8(keyLease.Stmt!, keyLease.StmtPtr, 3, idUtf8);
                        StepDoneAndReset(keyLease.Stmt!, keyLease.StmtPtr, ref keyHealthy, ref keyReset);
                    }
                }
                else if (item.Attempt == 0 && item.Lease is null && !item.Dead)
                {
                    ReplaySingleJob(queueUtf8, item.Id, item.Due);
                }
                else
                {
                    if (!updateRented) { Rent(UpdateJobSql, out updateLease); updateRented = true; BindUtf8(updateLease.Stmt!, updateLease.StmtPtr, 1, queueUtf8); }
                    updateHealthy = updateReset = false;
                    var uStmt = updateLease.Stmt!;
                    var uPtr = updateLease.StmtPtr;
                    BindInt64(uStmt, uPtr, 2, item.Due);
                    BindInt64(uStmt, uPtr, 3, item.Attempt);
                    if (item.Lease is not null) { BindText(uStmt, uPtr, 4, item.Lease); } else { BindNull(uStmt, uPtr, 4); }
                    BindInt64(uStmt, uPtr, 5, item.Dead ? 1L : 0L);
                    BindUtf8(uStmt, uPtr, 6, idUtf8);
                    StepDoneAndReset(uStmt, uPtr, ref updateHealthy, ref updateReset);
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

        MaybePruneKeys(timestamp, hasAnyToken);
    }

    private void MaybePruneKeys(long timestamp, bool insertedKeys)
    {
        var state = HandleStates.GetOrCreateValue(_db);
        if (insertedKeys)
        {
            var newExpiry = timestamp + DedupWindowMs;
            if (state.NextPruneCheckMs > newExpiry) { state.NextPruneCheckMs = newExpiry; }
        }
        if (timestamp < state.NextPruneCheckMs) { return; }

        var minExpiry = ReadMinKeyExpiry();
        if (minExpiry is null) { state.NextPruneCheckMs = timestamp + PruneCheckIntervalMs; return; }
        if (minExpiry.Value > timestamp)
        {
            var cap = timestamp + PruneCheckIntervalMs;
            state.NextPruneCheckMs = minExpiry.Value < cap ? minExpiry.Value : cap;
            return;
        }

        Rent(PruneKeysSql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            BindInt64(lease.Stmt!, lease.StmtPtr, 1, timestamp);
            StepDoneAndReset(lease.Stmt!, lease.StmtPtr, ref healthy, ref wasReset);
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }

        var nextMin = ReadMinKeyExpiry();
        if (nextMin is null) { state.NextPruneCheckMs = timestamp + PruneCheckIntervalMs; }
        else if (nextMin.Value <= timestamp) { state.NextPruneCheckMs = timestamp; }
        else
        {
            var cap = timestamp + PruneCheckIntervalMs;
            state.NextPruneCheckMs = nextMin.Value < cap ? nextMin.Value : cap;
        }
    }

    private long? ReadMinKeyExpiry()
    {
        Rent(MinKeyExpirySql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            var rc = Step(stmt, pStmt);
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

    internal QueueOutcome Run(QueueCommand command, List<PendingOp> pending)
    {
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
            ConfigureQueueCommand c => Configure(c, pending),
            SendQueueCommand s => Send(s, pending),
            ReceiveQueueCommand r => Receive(r, pending),
            SettleQueueCommand s => Settle(s, pending),
            DeadQueueCommand d => Dead(d.Queue),
            ReplayQueueCommand r => Replay(r, pending),
        };
    }

    private QueueOutcome Send(SendQueueCommand cmd, List<PendingOp> pending)
    {
        var messages = cmd.Messages;
        if (messages is not { Count: > 0 and <= SendQueueCommand.MaxCommitMessages }) { return Invalid("Invalid number of messages in the queue commit."); }
        var count = messages.Count;
        for (var i = 0; i < count; i++)
        {
            var item = messages[i];
            if (item is null || item.Body.ValueKind == JsonValueKind.Undefined || item.DelayMs is < 0
                || (item.DeliverAt.HasValue && item.DelayMs.HasValue) || item.Group is { Length: 0 or > 128 }
                || item.DeduplicationId is { Length: 0 or > 128 })
            {
                return Invalid("Supply a body, optional group and deduplication ID of 1–128 characters, and either delayMs or deliverAt.");
            }
            if (JsonMarshal.GetRawUtf8Value(item.Body).Length > MaxBodyBytes) { return Invalid("Message bodies cannot exceed 256 KiB."); }
        }

        Span<byte> queueBuf = stackalloc byte[96];
        var queueUtf8 = EncodeAscii(cmd.Queue, queueBuf);
        List<QueueReceipt> receipts = new(count);
        var buffer = RentSendBuffer();
        Dictionary<string, string>? seen = null;
        CachedStatementLease findKeyLease = default;
        bool findKeyRented = false, findKeyHealthy = false, findKeyReset = false;
        int batchCount = 0, maxUsed = 0, size = 0;
        bool chunkHasLane = false, chunkHasDelay = false, chunkHasToken = false;

        try
        {
            for (var i = 0; i < count; i++)
            {
                var item = messages[i];
                var bytes = JsonMarshal.GetRawUtf8Value(item.Body).Length;
                var token = item.DeduplicationId;
                if (token is not null)
                {
                    seen ??= new(StringComparer.Ordinal);
                    if (!seen.TryGetValue(token, out var existing))
                    {
                        if (!findKeyRented)
                        {
                            Rent(FindKeySql, out findKeyLease);
                            findKeyRented = true;
                            BindUtf8(findKeyLease.Stmt!, findKeyLease.StmtPtr, 1, queueUtf8);
                            BindInt64(findKeyLease.Stmt!, findKeyLease.StmtPtr, 3, _now);
                        }
                        findKeyHealthy = findKeyReset = false;
                        var fStmt = findKeyLease.Stmt!;
                        var fPtr = findKeyLease.StmtPtr;
                        BindText(fStmt, fPtr, 2, token);
                        var fRc = Step(fStmt, fPtr);
                        if (fRc == raw.SQLITE_ROW) { existing = ColString(fStmt, fPtr, 0); }
                        else if (fRc != raw.SQLITE_DONE) { ThrowSqliteError(fRc); }
                        var fReset = Reset(fStmt, fPtr);
                        if (fReset != raw.SQLITE_OK) { ThrowSqliteError(fReset); }
                        findKeyHealthy = findKeyReset = true;
                        if (existing is not null) { seen[token] = existing; }
                    }
                    if (existing is not null)
                    {
                        receipts.Add(new QueueReceipt(existing, true));
                        continue;
                    }
                }

                if (batchCount == MaxBatchMessages || (size + bytes > MaxBodyBytes && batchCount > 0))
                {
                    CommitSend(cmd.Queue, queueUtf8, buffer.AsSpan(0, batchCount), size, !chunkHasLane && !chunkHasDelay, chunkHasToken, pending);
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
                if (item.Group is not null) { chunkHasLane = true; }

                buffer[batchCount++] = new SendEntry(id, due, item.Body, item.Group, token, bytes);
                if (batchCount > maxUsed) { maxUsed = batchCount; }
                receipts.Add(new QueueReceipt(id, false));
            }

            if (batchCount > 0)
            {
                CommitSend(cmd.Queue, queueUtf8, buffer.AsSpan(0, batchCount), size, !chunkHasLane && !chunkHasDelay, chunkHasToken, pending);
            }
        }
        finally
        {
            if (findKeyRented) { findKeyLease.Return(findKeyHealthy, alreadyReset: findKeyReset); }
            ReturnSendBuffer(buffer, maxUsed);
        }

        return new QueueSent(receipts);
    }

    private void CommitSend(string name, ReadOnlySpan<byte> queueUtf8, ReadOnlySpan<SendEntry> entries, int totalBodyBytes, bool simpleUniform, bool hasAnyToken, List<PendingOp> pending)
    {
        var next = BumpQueueEnqueued(name, queueUtf8, entries.Length);
        InsertSendEntries(queueUtf8, _now, entries, simpleUniform);
        if (hasAnyToken) { InsertSendKeys(queueUtf8, _now, entries); }
        MaybePruneKeys(_now, hasAnyToken);
        var payloadUtf8 = simpleUniform && !hasAnyToken
            ? SerializeSendDeltaFast(next, queueUtf8, _now, entries, totalBodyBytes)
            : SerializeSendDeltaWriter(next, queueUtf8, _now, entries);
        pending.Add(new PendingOp(OpLogKinds.Queue, "ts_queues", null, string.Empty, 0, payloadUtf8));
    }

    private void InsertSendEntries(ReadOnlySpan<byte> queueUtf8, long timestamp, ReadOnlySpan<SendEntry> entries, bool simpleUniform)
    {
        var offset = 0;
        var remaining = entries.Length;
        Span<byte> idBuf = stackalloc byte[64];
        for (var c = 0; c < ChunkSizes.Length && remaining > 0; c++)
        {
            var chunkSize = ChunkSizes[c];
            if (remaining < chunkSize) { continue; }
            var repeats = remaining / chunkSize;
            Rent(simpleUniform ? InsertSimpleSqls[c] : InsertGeneralSqls[c], out var lease);
            var healthy = false;
            var wasReset = false;
            var maxChunkBytes = 0;
            try
            {
                var stmt = lease.Stmt!;
                var pStmt = lease.StmtPtr;
                BindUtf8(stmt, pStmt, 1, queueUtf8);
                BindInt64(stmt, pStmt, 2, timestamp);
                for (var r = 0; r < repeats; r++)
                {
                    healthy = wasReset = false;
                    var p = 3;
                    var chunkBytes = 0;
                    if (pStmt != 0 && simpleUniform)
                    {
                        for (var i = 0; i < chunkSize; i++)
                        {
                            ref readonly var entry = ref entries[offset + i];
                            _ = NativeSqlite.BindUtf8(pStmt, p, EncodeAscii(entry.Id, idBuf));
                            _ = NativeSqlite.BindUtf8(pStmt, p + 1, JsonMarshal.GetRawUtf8Value(entry.Body));
                            chunkBytes += entry.BodyBytes;
                            p += 2;
                        }
                    }
                    else
                    {
                        for (var i = 0; i < chunkSize; i++)
                        {
                            ref readonly var entry = ref entries[offset + i];
                            BindUtf8(stmt, pStmt, p, EncodeAscii(entry.Id, idBuf));
                            BindUtf8(stmt, pStmt, p + 1, JsonMarshal.GetRawUtf8Value(entry.Body));
                            chunkBytes += entry.BodyBytes;
                            if (simpleUniform) { p += 2; }
                            else
                            {
                                BindInt64(stmt, pStmt, p + 2, entry.Due);
                                if (entry.Lane is not null) { BindText(stmt, pStmt, p + 3, entry.Lane); } else { BindNull(stmt, pStmt, p + 3); }
                                p += 4;
                            }
                        }
                    }
                    if (chunkBytes > maxChunkBytes) { maxChunkBytes = chunkBytes; }
                    StepDoneAndReset(stmt, pStmt, ref healthy, ref wasReset);
                    offset += chunkSize;
                }
                if (maxChunkBytes > ClearBindingsThresholdBytes) { _ = ClearBindings(stmt, pStmt); }
            }
            finally { lease.Return(healthy, alreadyReset: wasReset); }
            remaining -= repeats * chunkSize;
        }
    }

    private void InsertSendKeys(ReadOnlySpan<byte> queueUtf8, long timestamp, ReadOnlySpan<SendEntry> entries)
    {
        Rent(UpsertKeySql, out var lease);
        var healthy = false;
        var wasReset = false;
        var expires = timestamp + DedupWindowMs;
        Span<byte> idBuf = stackalloc byte[64];
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindUtf8(stmt, pStmt, 1, queueUtf8);
            BindInt64(stmt, pStmt, 4, expires);
            for (var i = 0; i < entries.Length; i++)
            {
                ref readonly var entry = ref entries[i];
                if (entry.Token is null) { continue; }
                healthy = wasReset = false;
                BindText(stmt, pStmt, 2, entry.Token);
                BindUtf8(stmt, pStmt, 3, EncodeAscii(entry.Id, idBuf));
                StepDoneAndReset(stmt, pStmt, ref healthy, ref wasReset);
            }
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }
}
