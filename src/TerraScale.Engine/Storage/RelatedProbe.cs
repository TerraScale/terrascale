using System.Diagnostics;
using SQLitePCL;
using TerraScale.Engine.Schema;

namespace TerraScale.Engine.Storage;

internal sealed class RelatedProbe(sqlite3 db, RawHandleState? state, CollectionDefinition schema, bool readsAll)
{
    private const int StepsPerCheck = 40;
    private const int StepsForPage = 2_000;
    private const int StepsForAll = 250_000;
    private const int NanosecondsPerStep = 150;

    private static readonly TimeSpan LongestTime = TimeSpan.FromMilliseconds(15);
    private static readonly delegate_progress Spend = static probe => ((RelatedProbe)probe).SpendSteps();

    private readonly string _table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
    private bool _started;
    private long _left;
    private TimeSpan _time;
    private long _start;

    public bool ReadsOwnIndex(string where)
    {
        if (SqliteRaw.RentStatement(db, state, $"EXPLAIN QUERY PLAN SELECT 1 FROM {_table} t0 WHERE {where};", out var lease) is not null)
        {
            return true;
        }

        var found = false;
        int rc;
        while ((rc = raw.sqlite3_step(lease.Stmt!)) == raw.SQLITE_ROW)
        {
            found |= raw.sqlite3_column_text(lease.Stmt!, 3).utf8_to_string()?.StartsWith("SEARCH t0", StringComparison.Ordinal) ?? false;
        }

        lease.Return(rc == raw.SQLITE_DONE);
        return found || rc != raw.SQLITE_DONE;
    }

    public bool Finishes(string sql, IReadOnlyList<(string Name, object? Value)> parameters)
    {
        if (!_started)
        {
            Start();
        }

        if (IsSpent() || SqliteRaw.RentStatement(db, state, sql, out var lease) is not null)
        {
            return false;
        }

        var healthy = false;
        try
        {
            var statement = lease.Stmt!;
            SqliteRaw.BindNamedParameters(statement, lease.StmtPtr, parameters);
            raw.sqlite3_progress_handler(db, StepsPerCheck, Spend, this);
            int rc;
            try
            {
                rc = raw.sqlite3_step(statement);
            }
            finally
            {
                raw.sqlite3_progress_handler(db, 0, null, null);
            }

            _ = raw.sqlite3_reset(statement);
            healthy = rc is raw.SQLITE_ROW or raw.SQLITE_INTERRUPT;
            return rc == raw.SQLITE_ROW;
        }
        finally
        {
            lease.Return(healthy, alreadyReset: true);
        }
    }

    private bool IsSpent() => _left <= 0 || Stopwatch.GetElapsedTime(_start) >= _time;

    private int SpendSteps()
    {
        _left -= StepsPerCheck;
        return IsSpent() ? 1 : 0;
    }

    private void Start()
    {
        _started = true;
        _left = !readsAll ? StepsForPage
            : DocumentEngine.TryExecuteScalarInt64NamedRaw(db, state, $"SELECT MAX(rowid) FROM {_table};", [], out var rows, out _) ? Math.Min(rows, StepsForAll)
            : 0;
        _time = TimeSpan.FromMicroseconds(Math.Min(_left * NanosecondsPerStep / 1000.0, LongestTime.TotalMicroseconds));
        _start = Stopwatch.GetTimestamp();
    }
}
