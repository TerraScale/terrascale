using SQLitePCL;

namespace TerraScale.Engine;

internal readonly partial struct QueueStore
{
    private const string LabelMigration = """
        ALTER TABLE _ts_jobs ADD COLUMN tenant TEXT NOT NULL DEFAULT '';
        ALTER TABLE _ts_jobs ADD COLUMN attempt_limit INTEGER;
        ALTER TABLE _ts_jobs ADD COLUMN traceparent TEXT;
        ALTER TABLE _ts_jobs ADD COLUMN guest_key TEXT;
        """;

    internal const string LabelIndexes = """
        CREATE INDEX IF NOT EXISTS _ts_jobs_tenant ON _ts_jobs(queue,tenant,due) WHERE dead=0 AND tenant<>'';
        CREATE INDEX IF NOT EXISTS _ts_jobs_unlabeled ON _ts_jobs(queue,due) WHERE dead=0 AND tenant='';
        """;

    private bool HasLabelIndexes() => CheckSchemaQuery("SELECT 1 FROM sqlite_schema WHERE name='_ts_jobs_tenant'");

    private bool HasLabels() => _handleState.Verified || CheckSchemaQuery("SELECT 1 FROM pragma_table_info('_ts_jobs') WHERE name='tenant'");

    private string ReadSql(string sql) => HasLabels() ? sql : sql
        .Replace("j.attempt_limit", "NULL", StringComparison.Ordinal)
        .Replace("attempt_limit", "NULL", StringComparison.Ordinal)
        .Replace(",tenant FROM", ",'' FROM", StringComparison.Ordinal);

    private static string? ScopeValue(string? tenant, string? value) =>
        string.IsNullOrEmpty(tenant) || value is null ? value : string.Concat(tenant.PadRight(128, ' '), "|", value);

    private static string? GroupName(string? tenant, string? lane) =>
        string.IsNullOrEmpty(tenant) || lane is not { Length: > 129 } ? lane : lane[129..];

    private static string? OptionalText(sqlite3_stmt stmt, nint ptr, int index) =>
        ColType(stmt, ptr, index) == raw.SQLITE_NULL ? null : ColString(stmt, ptr, index);

    private static void BindOptional(sqlite3_stmt stmt, nint ptr, int index, string? value)
    {
        if (value is null) { BindNull(stmt, ptr, index); }
        else { BindText(stmt, ptr, index, value); }
    }

    private void EnsureLabelIndexes()
    {
        if (HasLabelIndexes()) { return; }
        var rc = raw.sqlite3_exec(_db, LabelIndexes);
        if (rc != raw.SQLITE_OK) { ThrowSqliteError(rc); }
    }

    private void SetLabels(ReadOnlySpan<byte> queue, string id, string? tenant, int? attemptLimit, string? traceparent, string? key)
    {
        if (tenant is null && attemptLimit is null && traceparent is null && key is null) { return; }
        if (!string.IsNullOrEmpty(tenant)) { EnsureLabelIndexes(); }
        Borrow("UPDATE _ts_jobs SET tenant=?3,attempt_limit=?4,traceparent=?5,guest_key=?6 WHERE queue=?1 AND id=?2", out var lease);
        var healthy = false;
        var reset = false;
        try
        {
            var stmt = lease.Stmt!;
            var ptr = lease.StmtPtr;
            BindUtf8Static(stmt, ptr, 1, queue);
            BindText(stmt, ptr, 2, id);
            BindText(stmt, ptr, 3, tenant ?? string.Empty);
            if (attemptLimit is { } limit) { BindInt64(stmt, ptr, 4, limit); }
            else { BindNull(stmt, ptr, 4); }
            BindOptional(stmt, ptr, 5, traceparent);
            BindOptional(stmt, ptr, 6, key);
            StepDoneAndReset(stmt, ptr, ref healthy, ref reset);
        }
        finally { lease.Return(healthy, alreadyReset: reset); }
    }
}
