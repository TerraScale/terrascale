using SQLitePCL;

namespace TerraScale.Engine;

internal readonly partial struct QueueStore
{
    internal const string LinesSinceMetaKey = "queue_lines_since";
    internal const string LinesAuthorMetaKey = "queue_lines_author";
    internal const int MaxLines = 64;

    private const string LinesSchemaSql = """
        CREATE TABLE IF NOT EXISTS _ts_queue_lines (
            queue TEXT NOT NULL,
            first INTEGER NOT NULL,
            origin TEXT NOT NULL,
            last INTEGER,
            PRIMARY KEY(queue, first, origin)
        ) WITHOUT ROWID;
        """;

    private const string CheckLinesTableSql = "SELECT 1 FROM sqlite_schema WHERE name='_ts_queue_lines' AND type='table'";
    private const string CheckLastVersionSql = "SELECT 1 FROM pragma_table_info('_ts_queue_origins') WHERE name='last_version'";
    private const string AddLastVersionSql = "ALTER TABLE _ts_queue_origins ADD COLUMN last_version INTEGER NOT NULL DEFAULT -1;";
    private const string IsPresentLineSql = "SELECT 1 WHERE (SELECT origin FROM _ts_queue_lines WHERE queue=?1 AND last IS NULL ORDER BY first DESC LIMIT 1)=?2";
    private const string AddLineSql = "INSERT OR IGNORE INTO _ts_queue_lines(queue,first,origin) VALUES(?1,?3,?2)";
    private const string ForgetLinesSql = "DELETE FROM _ts_queue_lines WHERE queue=?1 AND ?2<>''";
    private const string ExtendForkSql = "UPDATE _ts_queue_lines SET last=?3 WHERE queue=?1 AND origin=?2 AND last=?3-1";
    private const string AddForkSql = "INSERT OR IGNORE INTO _ts_queue_lines(queue,first,origin,last) VALUES(?1,?3,?2,?3)";
    private const string RaiseLinesSinceSql = $"UPDATE _ts_meta SET value=CAST(?3 AS TEXT) WHERE key='{LinesSinceMetaKey}' AND ?1<>?2 AND CAST(value AS INTEGER)<?3";

    private static readonly string TrimLinesSql = $"""
        DELETE FROM _ts_queue_lines WHERE queue=?1 AND ?2<>'' AND first<(
            SELECT first FROM _ts_queue_lines WHERE queue=?1 AND last IS NULL ORDER BY first DESC LIMIT 1 OFFSET {MaxLines - 1})
        """;

    private static readonly string IsTrackedSql = $"""
        SELECT 1 WHERE ?4>=COALESCE((SELECT CAST(value AS INTEGER) FROM _ts_meta WHERE key='{LinesSinceMetaKey}'),?4+1) AND ?2<>''
            AND NOT ((SELECT COUNT(*) FROM _ts_queue_lines WHERE queue=?1 AND last IS NULL)>={MaxLines}
                AND ?3<(SELECT MIN(first) FROM _ts_queue_lines WHERE queue=?1 AND last IS NULL))
        """;

    private const string AreMarksGoneSql = $"""
        SELECT 1 WHERE ?2<>'' AND ?4<COALESCE((SELECT CAST(value AS INTEGER) FROM _ts_meta WHERE key='{DocumentEngine.BookmarksPrunedBelowMetaKey}'),0)
            OR EXISTS (SELECT 1 FROM _ts_queue_copied WHERE queue=?1 AND version>=?3)
        """;

    private const string IsInLineSql = """
        SELECT 1 WHERE (?3<=?4 AND (SELECT origin FROM _ts_queue_lines WHERE queue=?1 AND last IS NULL AND first<=?3 ORDER BY first DESC LIMIT 1)=?2)
            OR EXISTS (SELECT 1 FROM _ts_queue_lines WHERE queue=?1 AND origin=?2 AND first<=?3 AND last>=?3)
        """;

    internal const string TakeOverLinesSql = """
        INSERT OR IGNORE INTO _ts_queue_origins (name, origin, last_hlc, config_hlc, config_origin, delete_hlc, delete_origin, forked, last_version)
        SELECT name, '', 0, 0, '', 0, '', 0, 0 FROM _ts_queues;
        INSERT OR IGNORE INTO _ts_queue_lines (queue, first, origin)
        SELECT q.name, o.last_version + 1, @author FROM _ts_queues q JOIN _ts_queue_origins o ON o.name = q.name
        WHERE o.last_version >= 0 AND q.version > o.last_version;
        UPDATE _ts_queue_origins SET last_version = COALESCE((SELECT q.version FROM _ts_queues q WHERE q.name = _ts_queue_origins.name), last_version)
        WHERE last_version >= 0;
        """;

    internal bool WasApplied(string name, string origin, long version, long hlc, string nodeId, in QueueOriginState prior)
    {
        if (HasRow(IsTidiedSql, name, origin, 0, hlc))
        {
            return true;
        }

        return origin != nodeId && prior.LastVersion >= 0 && HasRow(IsTrackedSql, name, origin, version, hlc)
            ? HasRow(AreMarksGoneSql, name, origin, version, hlc) && HasRow(IsInLineSql, name, origin, version, prior.LastVersion)
            : HasRow(IsOlderSql, name, origin, 0, hlc) || HasRow(IsCopiedSql, name, origin, version, hlc);
    }

    private long TrackLine(string name, in QueueOriginState prior, long priorVersion, long version, string origin, string nodeId, long hlc, bool advance)
    {
        if (!advance)
        {
            if (WriteLine(ExtendForkSql, name, origin, version) == 0)
            {
                WriteLine(AddForkSql, name, origin, version);
            }

            return prior.LastVersion;
        }

        if (prior.LastVersion < 0)
        {
            WriteLine(ForgetLinesSql, name, origin, null);
            WriteLine(RaiseLinesSinceSql, name, string.Empty, hlc);
        }
        else if (priorVersion > prior.LastVersion)
        {
            WriteLine(AddLineSql, name, nodeId, prior.LastVersion + 1);
        }

        if (!HasRow(IsPresentLineSql, name, origin, null, null))
        {
            WriteLine(AddLineSql, name, origin, version);
            WriteLine(TrimLinesSql, name, origin, null);
        }

        return version;
    }

    private bool HasRow(string sql, string name, string origin, long? version, long? hlc)
    {
        Borrow(sql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            BindLine(stmt, pStmt, name, origin, version, hlc);
            var rc = StepStmt(stmt, pStmt);
            if (rc != raw.SQLITE_ROW && rc != raw.SQLITE_DONE) { ThrowSqliteError(rc); }
            var resetRc = Reset(stmt, pStmt);
            if (resetRc != raw.SQLITE_OK) { ThrowSqliteError(resetRc); }
            healthy = wasReset = true;
            return rc == raw.SQLITE_ROW;
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private int WriteLine(string sql, string name, string origin, long? version)
    {
        Borrow(sql, out var lease);
        var healthy = false;
        var wasReset = false;
        try
        {
            BindLine(lease.Stmt!, lease.StmtPtr, name, origin, version, null);
            StepDoneAndReset(lease.Stmt!, lease.StmtPtr, ref healthy, ref wasReset);
            return raw.sqlite3_changes(_db);
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private static void BindLine(sqlite3_stmt stmt, IntPtr pStmt, string name, string origin, long? version, long? hlc)
    {
        BindText(stmt, pStmt, 1, name);
        BindText(stmt, pStmt, 2, origin);
        if (version is { } wanted) { BindInt64(stmt, pStmt, 3, wanted); }
        if (hlc is { } at) { BindInt64(stmt, pStmt, 4, at); }
    }
}
