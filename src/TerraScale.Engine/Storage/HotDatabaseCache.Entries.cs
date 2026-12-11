using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace TerraScale.Engine.Storage;

internal sealed class LiveConnectionEntry(SqliteConnection connection, sqlite3 handle, RawHandleState state)
{
    public SqliteConnection Connection { get; } = connection;

    public sqlite3 Handle { get; } = handle;

    public RawHandleState State { get; } = state;
}

internal sealed class RawHotEntry : IDisposable
{
    private int _disposed;
    private bool _dbAdded;

    public RawHotEntry(sqlite3 handle, RawHandleState state, int schemaVersion)
    {
        Handle = handle;
        State = state;
        SchemaVersion = schemaVersion;
        if (NativeSqlite.IsAvailable)
        {
            handle.DangerousAddRef(ref _dbAdded);
            DbPtr = handle.DangerousGetHandle();
            state.DbPtr = DbPtr;
        }
    }

    public sqlite3 Handle { get; }

    public RawHandleState State { get; }

    public nint DbPtr { get; }

    internal int SchemaVersion;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        State.DisposeAllStatements();
        State.DbPtr = 0;
        if (_dbAdded)
        {
            _dbAdded = false;
            Handle.DangerousRelease();
        }

        Handle.Dispose();
    }
}
