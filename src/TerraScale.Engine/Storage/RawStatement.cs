using SQLitePCL;

namespace TerraScale.Engine.Storage;

internal readonly union RawStatementOutcome(RawStatement, StorageFailure);

internal sealed class RawStatement : IDisposable
{
    private readonly sqlite3 _db;
    private readonly nint _ptr;
    private CachedStatementLease _lease;
    private bool _pinned;
    private bool _clean;

    private RawStatement(sqlite3 db, CachedStatementLease lease)
    {
        _db = db;
        _lease = lease;
        _ptr = lease.StmtPtr;
        _clean = true;
        if (_ptr == 0 && NativeSqlite.IsAvailable)
        {
            lease.Stmt!.DangerousAddRef(ref _pinned);
            _ptr = lease.Stmt.DangerousGetHandle();
        }
    }

    public static RawStatementOutcome Open(sqlite3 db, RawHandleState? state, string sql) =>
        SqliteRaw.RentStatement(db, state, sql, out var lease) is { } failed ? Failure(failed) : new RawStatement(db, lease);

    public void Bind(IReadOnlyList<(string Name, object? Value)> parameters)
    {
        if (parameters.Count > 0)
        {
            SqliteRaw.BindNamedParameters(_lease.Stmt!, _ptr, parameters);
        }
    }

    public void Bind(int index, long value)
    {
        if (_ptr != 0) { _ = NativeSqlite.BindInt64(_ptr, index, value); }
        else { raw.sqlite3_bind_int64(_lease.Stmt!, index, value); }
    }

    public void Bind(int index, string value)
    {
        if (_ptr != 0) { _ = NativeSqlite.BindText(_ptr, index, value); }
        else { raw.sqlite3_bind_text(_lease.Stmt!, index, value); }
    }

    public int Step()
    {
        _clean = false;
        return _ptr != 0 ? NativeSqlite.Step(_ptr) : raw.sqlite3_step(_lease.Stmt!);
    }

    public void Reset() =>
        _clean = (_ptr != 0 ? NativeSqlite.Reset(_ptr) : raw.sqlite3_reset(_lease.Stmt!)) == raw.SQLITE_OK;

    public long Int64(int column) =>
        _ptr != 0 ? NativeSqlite.ColumnInt64(_ptr, column) : raw.sqlite3_column_int64(_lease.Stmt!, column);

    public double Double(int column) =>
        _ptr != 0 ? NativeSqlite.ColumnDouble(_ptr, column) : raw.sqlite3_column_double(_lease.Stmt!, column);

    public bool IsNull(int column) =>
        (_ptr != 0 ? NativeSqlite.ColumnType(_ptr, column) : raw.sqlite3_column_type(_lease.Stmt!, column)) == raw.SQLITE_NULL;

    public ReadOnlySpan<byte> Bytes(int column) =>
        _ptr != 0 ? NativeSqlite.ColumnBlobSpan(_ptr, column) : raw.sqlite3_column_blob(_lease.Stmt!, column);

    public StorageFailure Error(int rc, CancellationToken cancellationToken)
    {
        if (rc == raw.SQLITE_INTERRUPT)
        {
            cancellationToken.ThrowIfCancellationRequested();
        }

        return Failure(SqliteRaw.MapError(_db, rc));
    }

    public void Dispose()
    {
        if (_lease.Stmt is not { } statement)
        {
            return;
        }

        if (!_clean)
        {
            Reset();
        }

        if (_pinned)
        {
            statement.DangerousRelease();
            _pinned = false;
        }

        _lease.Return(_clean, alreadyReset: _clean);
    }

    private static StorageFailure Failure(SqliteWriteOutcome outcome) =>
        outcome is SqliteBusy busy ? StorageFailure.Busy(busy.Detail) : new StorageFailure(SqliteRaw.ExtractErrorDetail(outcome));
}
