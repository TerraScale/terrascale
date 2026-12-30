using SQLitePCL;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;

namespace TerraScale.Engine.Storage;

internal sealed class RelatedProbe(sqlite3 db, RawHandleState? state, CollectionDefinition schema, FilterNode? where, bool readsAll)
{
    private const int StepsForNarrow = 10_000;
    private const int StepsForPage = 50_000;
    private const int StepsForAll = 500_000;
    private const int StepsPerRow = 4;
    private const int StepCounter = 4;

    private static readonly delegate_progress Stop = static _ => 1;

    private int? _left;

    public bool Finishes(string sql, IReadOnlyList<(string Name, object? Value)> parameters)
    {
        var left = _left ??= Budget();
        if (left <= 0 || SqliteRaw.RentStatement(db, state, sql, out var lease) is not null)
        {
            return false;
        }

        var healthy = false;
        try
        {
            var statement = lease.Stmt!;
            SqliteRaw.BindNamedParameters(statement, lease.StmtPtr, parameters);
            _ = raw.sqlite3_stmt_status(statement, StepCounter, 1);
            raw.sqlite3_progress_handler(db, left, Stop, null);
            int rc;
            try
            {
                rc = raw.sqlite3_step(statement);
            }
            finally
            {
                raw.sqlite3_progress_handler(db, 0, null, null);
            }

            _left = left - raw.sqlite3_stmt_status(statement, StepCounter, 0);
            _ = raw.sqlite3_reset(statement);
            healthy = rc is raw.SQLITE_ROW or raw.SQLITE_INTERRUPT;
            return rc == raw.SQLITE_ROW;
        }
        finally
        {
            lease.Return(healthy, alreadyReset: true);
        }
    }

    private int Budget()
    {
        if (where is not null && QueryCompiler.NamesKey(schema, where))
        {
            return StepsForNarrow;
        }

        var lastRow = $"SELECT MAX(rowid) FROM {Identifiers.Quote(Identifiers.CollectionTable(schema.Name))};";
        return readsAll && DocumentEngine.TryExecuteScalarInt64NamedRaw(db, state, lastRow, [], out var rows, out _)
            ? (int)Math.Clamp(rows * StepsPerRow, StepsForPage, StepsForAll)
            : StepsForPage;
    }
}
