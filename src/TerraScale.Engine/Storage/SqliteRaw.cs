using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace TerraScale.Engine.Storage;

internal enum OpLogStmtSlot
{
    InsertOpLog = 0,
    UpsertDocVersion = 1,
    UpsertWatermark = 2,
}

internal sealed class RawHandleState(int cacheSizeKb, bool isPooled)
{
    private const int MaxCollectionStmts = 128;

    private readonly Lock _lock = new();
    private sqlite3_stmt? _insertOpLog;
    private sqlite3_stmt? _upsertDocVersion;
    private sqlite3_stmt? _upsertWatermark;
    private Dictionary<string, sqlite3_stmt>? _collectionStmts;
    private int _opLogGen;
    private int _collectionGen;
    private bool _disposed;

    public int CacheSizeKb = cacheSizeKb;

    public bool IsPooled { get; } = isPooled;

    public sqlite3_stmt? RentOpLog(OpLogStmtSlot slot, out int generation)
    {
        lock (_lock)
        {
            generation = _opLogGen;
            if (_disposed)
            {
                return null;
            }

            sqlite3_stmt? stmt;
            switch (slot)
            {
                case OpLogStmtSlot.InsertOpLog:
                    stmt = _insertOpLog;
                    _insertOpLog = null;
                    return stmt;
                case OpLogStmtSlot.UpsertDocVersion:
                    stmt = _upsertDocVersion;
                    _upsertDocVersion = null;
                    return stmt;
                case OpLogStmtSlot.UpsertWatermark:
                    stmt = _upsertWatermark;
                    _upsertWatermark = null;
                    return stmt;
                default:
                    return null;
            }
        }
    }

    public void ReturnOpLog(OpLogStmtSlot slot, sqlite3_stmt stmt, int generation, bool healthy)
    {
        if (!healthy)
        {
            stmt.Dispose();
            return;
        }

        lock (_lock)
        {
            if (_disposed || generation != _opLogGen)
            {
                stmt.Dispose();
                return;
            }

            switch (slot)
            {
                case OpLogStmtSlot.InsertOpLog when _insertOpLog is null:
                    _insertOpLog = stmt;
                    return;
                case OpLogStmtSlot.UpsertDocVersion when _upsertDocVersion is null:
                    _upsertDocVersion = stmt;
                    return;
                case OpLogStmtSlot.UpsertWatermark when _upsertWatermark is null:
                    _upsertWatermark = stmt;
                    return;
            }
        }

        stmt.Dispose();
    }

    public sqlite3_stmt? RentCollection(string sql, out int generation)
    {
        lock (_lock)
        {
            generation = _collectionGen;
            if (_disposed || _collectionStmts is null)
            {
                return null;
            }

            return _collectionStmts.Remove(sql, out var stmt) ? stmt : null;
        }
    }

    public void ReturnCollection(string sql, sqlite3_stmt stmt, int generation, bool healthy)
    {
        if (!healthy)
        {
            stmt.Dispose();
            return;
        }

        lock (_lock)
        {
            if (_disposed || generation != _collectionGen)
            {
                stmt.Dispose();
                return;
            }

            _collectionStmts ??= new Dictionary<string, sqlite3_stmt>(8, StringComparer.Ordinal);
            if (_collectionStmts.Count < MaxCollectionStmts && _collectionStmts.TryAdd(sql, stmt))
            {
                return;
            }
        }

        stmt.Dispose();
    }

    public void DisposeCollectionStatements()
    {
        Dictionary<string, sqlite3_stmt>? cols;
        lock (_lock)
        {
            _collectionGen++;
            cols = _collectionStmts;
            _collectionStmts = null;
        }

        if (cols is not null)
        {
            foreach (var stmt in cols.Values)
            {
                stmt.Dispose();
            }
        }
    }

    public void DisposeAllStatements()
    {
        sqlite3_stmt? s0;
        sqlite3_stmt? s1;
        sqlite3_stmt? s2;
        Dictionary<string, sqlite3_stmt>? cols;
        lock (_lock)
        {
            _disposed = true;
            _opLogGen++;
            _collectionGen++;
            s0 = _insertOpLog;
            _insertOpLog = null;
            s1 = _upsertDocVersion;
            _upsertDocVersion = null;
            s2 = _upsertWatermark;
            _upsertWatermark = null;
            cols = _collectionStmts;
            _collectionStmts = null;
        }

        s0?.Dispose();
        s1?.Dispose();
        s2?.Dispose();
        if (cols is not null)
        {
            foreach (var stmt in cols.Values)
            {
                stmt.Dispose();
            }
        }
    }
}

internal struct CachedStatementLease
{
    private RawHandleState? _state;
    private string? _sql;
    private OpLogStmtSlot _slot;
    private int _generation;
    private bool _isOpLog;

    public sqlite3_stmt? Stmt;

    public CachedStatementLease(RawHandleState? state, sqlite3_stmt stmt, OpLogStmtSlot slot, int generation)
    {
        _state = state;
        Stmt = stmt;
        _slot = slot;
        _generation = generation;
        _isOpLog = true;
        _sql = null;
    }

    public CachedStatementLease(RawHandleState? state, sqlite3_stmt stmt, string sql, int generation)
    {
        _state = state;
        Stmt = stmt;
        _sql = sql;
        _generation = generation;
        _isOpLog = false;
        _slot = default;
    }

    public void Return(bool healthy)
    {
        var stmt = Stmt;
        Stmt = null;
        if (stmt is null)
        {
            return;
        }

        var state = _state;
        _state = null;
        if (state is null || !healthy)
        {
            stmt.Dispose();
            return;
        }

        var resetRc = raw.sqlite3_reset(stmt);
        var clearRc = raw.sqlite3_clear_bindings(stmt);
        var canReuse = resetRc == raw.SQLITE_OK && clearRc == raw.SQLITE_OK;
        if (_isOpLog)
        {
            state.ReturnOpLog(_slot, stmt, _generation, canReuse);
        }
        else
        {
            state.ReturnCollection(_sql!, stmt, _generation, canReuse);
        }
    }
}

internal static class SqliteRaw
{
    private const int SqliteBusyCode = 5;
    private const int SqliteLockedCode = 6;
    private const int SqliteInterruptCode = 9;
    private const int SqliteConstraintCode = 19;
    private const int SqliteConstraintUnique = 2067;
    private const int SqliteConstraintPrimaryKey = 1555;
    private const int SqliteConstraintForeignKey = 787;

    public static sqlite3 GetHandle(SqliteConnection conn) =>
        conn.Handle ?? throw new InvalidOperationException("SQLite connection is not open.");

    public static SqliteWriteOutcome? Prepare(sqlite3 db, string sql, out sqlite3_stmt stmt)
    {
        var rc = raw.sqlite3_prepare_v2(db, sql, out stmt);
        if (rc == raw.SQLITE_OK)
        {
            return null;
        }

        stmt?.Dispose();
        return MapError(db, rc);
    }

    public static SqliteWriteOutcome? RentOpLogStatement(sqlite3 db, OpLogStmtSlot slot, string sql, out CachedStatementLease lease)
    {
        var state = SqliteAdapter.GetPooledHandleState(db);
        if (state is not null)
        {
            var cached = state.RentOpLog(slot, out var generation);
            if (cached is not null)
            {
                lease = new CachedStatementLease(state, cached, slot, generation);
                return null;
            }

            if (Prepare(db, sql, out var prepared) is { } err)
            {
                lease = default;
                return err;
            }

            lease = new CachedStatementLease(state, prepared, slot, generation);
            return null;
        }

        if (Prepare(db, sql, out var direct) is { } prepErr)
        {
            lease = default;
            return prepErr;
        }

        lease = new CachedStatementLease(null, direct, slot, 0);
        return null;
    }

    public static SqliteWriteOutcome? RentStatement(sqlite3 db, string sql, out CachedStatementLease lease)
    {
        var state = SqliteAdapter.GetPooledHandleState(db);
        if (state is not null)
        {
            var cached = state.RentCollection(sql, out var generation);
            if (cached is not null)
            {
                lease = new CachedStatementLease(state, cached, sql, generation);
                return null;
            }

            if (Prepare(db, sql, out var prepared) is { } err)
            {
                lease = default;
                return err;
            }

            lease = new CachedStatementLease(state, prepared, sql, generation);
            return null;
        }

        if (Prepare(db, sql, out var direct) is { } prepErr)
        {
            lease = default;
            return prepErr;
        }

        lease = new CachedStatementLease(null, direct, sql, 0);
        return null;
    }

    public static void BindValue(sqlite3_stmt stmt, int index, object? value)
    {
        switch (value)
        {
            case null:
            case DBNull:
                raw.sqlite3_bind_null(stmt, index);
                break;
            case string s:
                raw.sqlite3_bind_text(stmt, index, s);
                break;
            case long l:
                raw.sqlite3_bind_int64(stmt, index, l);
                break;
            case int i:
                raw.sqlite3_bind_int64(stmt, index, i);
                break;
            case double d:
                raw.sqlite3_bind_double(stmt, index, d);
                break;
            case bool b:
                raw.sqlite3_bind_int64(stmt, index, b ? 1L : 0L);
                break;
            case byte[] bytes:
                raw.sqlite3_bind_blob(stmt, index, bytes);
                break;
            default:
                raw.sqlite3_bind_text(stmt, index, Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty);
                break;
        }
    }

    public static void BindUtf8(sqlite3_stmt stmt, int index, ReadOnlySpan<byte> utf8)
    {
        if (utf8.IsEmpty)
        {
            raw.sqlite3_bind_text(stmt, index, string.Empty);
            return;
        }

        raw.sqlite3_bind_text(stmt, index, utf8);
    }

    public static SqliteWriteOutcome? StepDone(sqlite3 db, sqlite3_stmt stmt)
    {
        var rc = raw.sqlite3_step(stmt);
        return rc == raw.SQLITE_DONE ? null : MapError(db, rc);
    }

    public static SqliteWriteOutcome MapError(sqlite3 db, int rc)
    {
        var primary = rc & 0xFF;
        var extended = raw.sqlite3_extended_errcode(db);
        var message = raw.sqlite3_errmsg(db).utf8_to_string();
        if (primary is SqliteBusyCode or SqliteLockedCode)
        {
            return new SqliteBusy(message);
        }
        if (primary == SqliteInterruptCode)
        {
            return new SqliteStorageFailure($"SQLite statement exceeded the {SqliteAdapter.CommandTimeoutSeconds}s command timeout.");
        }
        if (extended is SqliteConstraintUnique or SqliteConstraintPrimaryKey)
        {
            return new SqliteUniqueViolation(message);
        }
        if (extended == SqliteConstraintForeignKey)
        {
            return new SqliteForeignKeyViolation(message);
        }
        if (primary == SqliteConstraintCode)
        {
            if (message.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase))
            {
                return new SqliteUniqueViolation(message);
            }
            if (message.Contains("FOREIGN KEY", StringComparison.OrdinalIgnoreCase))
            {
                return new SqliteForeignKeyViolation(message);
            }
            return new SqliteConstraintViolation(message);
        }

        return new SqliteStorageFailure(message);
    }

    public static void BindNamedParameters(sqlite3_stmt stmt, IReadOnlyList<(string Name, object? Value)> parameters)
    {
        for (var i = 0; i < parameters.Count; i++)
        {
            var (name, value) = parameters[i];
            var idx = raw.sqlite3_bind_parameter_index(stmt, name);
            if (idx > 0)
            {
                BindValue(stmt, idx, value);
            }
        }
    }

    public static string ExtractErrorDetail(SqliteWriteOutcome outcome) => outcome switch
    {
        int => "Unexpected SQLite error.",
        SqliteUniqueViolation u => u.Detail,
        SqliteForeignKeyViolation fk => fk.Detail,
        SqliteConstraintViolation c => c.Detail,
        SqliteBusy b => b.Detail,
        SqliteStorageFailure f => f.Detail,
    };
}
