using System.Globalization;
using System.Runtime.CompilerServices;
using SQLitePCL;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

internal readonly partial struct QueueStore
{
    private const char CompactScopePrefix = '\u0001';
    private const string CompactScopePrefixString = "\u0001";
    private const int LegacyTenantPadLength = 128;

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

    private string? ScopeValue(string? tenant, string? value) =>
        ScopeValue(tenant, value, _compactStorage);

    private static string? ScopeValue(string? tenant, string? value, bool compactStorage) =>
        string.IsNullOrEmpty(tenant) || value is null
            ? value
            : compactStorage
                ? string.Concat(CompactScopePrefixString, tenant.Length.ToString(CultureInfo.InvariantCulture), ":", tenant, "|", value)
                : string.Concat(tenant.PadRight(LegacyTenantPadLength, ' '), "|", value);

    private static string? ScopeValueAlternate(string? tenant, string? value, bool compactStorage) =>
        string.IsNullOrEmpty(tenant) || value is null ? null : ScopeValue(tenant, value, !compactStorage);

    private static string? UnscopeValue(string? scoped)
    {
        if (scoped is not { Length: > 0 }) { return scoped; }
        if (scoped[0] == CompactScopePrefix)
        {
            var colon = scoped.IndexOf(':', 1);
            if (colon > 1
                && int.TryParse(scoped.AsSpan(1, colon - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var tenantLen)
                && tenantLen >= 0)
            {
                var sep = colon + 1 + tenantLen;
                if (sep < scoped.Length && scoped[sep] == '|')
                {
                    return scoped[(sep + 1)..];
                }
            }
        }
        return scoped.Length > LegacyTenantPadLength && scoped[LegacyTenantPadLength] == '|'
            ? scoped[(LegacyTenantPadLength + 1)..]
            : scoped;
    }

    private static string? GroupName(string? tenant, string? lane) =>
        string.IsNullOrEmpty(tenant) || lane is null ? lane : UnscopeValue(lane);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void BindBlob(sqlite3_stmt stmt, nint pStmt, int idx, ReadOnlySpan<byte> blob)
    {
        if (pStmt != 0) { _ = NativeSqlite.BindBlob(pStmt, idx, blob); }
        else if (blob.IsEmpty) { _ = raw.sqlite3_bind_blob(stmt, idx, Array.Empty<byte>()); }
        else { _ = raw.sqlite3_bind_blob(stmt, idx, blob); }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void BindBody(sqlite3_stmt stmt, nint pStmt, int idx, ReadOnlySpan<byte> bodyUtf8)
    {
        if (_compactStorage && PayloadCodec.TryEncodeJson(bodyUtf8, 0UL, out var compressed))
        {
            BindBlob(stmt, pStmt, idx, compressed);
            return;
        }
        BindUtf8(stmt, pStmt, idx, bodyUtf8);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void BindBody(sqlite3_stmt stmt, nint pStmt, int idx, ReadOnlySpan<byte> queueUtf8, ReadOnlySpan<byte> bodyUtf8)
    {
        if (TryEncodeBody(queueUtf8, bodyUtf8, out var compressed))
        {
            BindBlob(stmt, pStmt, idx, compressed);
            return;
        }
        BindUtf8(stmt, pStmt, idx, bodyUtf8);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void BindBodyWithDict(sqlite3_stmt stmt, nint pStmt, int idx, ReadOnlySpan<byte> bodyUtf8, ulong dictId)
    {
        if (TryEncodeBodyWithDict(bodyUtf8, dictId, out var compressed))
        {
            BindBlob(stmt, pStmt, idx, compressed);
            return;
        }
        BindUtf8(stmt, pStmt, idx, bodyUtf8);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ReadOnlySpan<byte> ReadBodySpan(sqlite3_stmt stmt, nint pStmt, int col)
    {
        var isBlob = ColType(stmt, pStmt, col) == raw.SQLITE_BLOB;
        var rawSpan = isBlob
            ? (pStmt != 0 ? NativeSqlite.ColumnBlobSpan(pStmt, col) : raw.sqlite3_column_blob(stmt, col))
            : ColTextSpan(stmt, pStmt, col);
        if (!isBlob) { return rawSpan; }
        if (PayloadCodec.TryDecodeToUtf8(rawSpan, out var decoded)) { return decoded; }
        if (PayloadCodec.IsDictZstd(rawSpan))
        {
            ReloadQueueDictsRaw();
            if (PayloadCodec.TryDecodeToUtf8(rawSpan, out decoded)) { return decoded; }
        }
        return rawSpan;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private byte[] DecodeBodyBytes(sqlite3_stmt stmt, nint pStmt, int col)
    {
        var isBlob = ColType(stmt, pStmt, col) == raw.SQLITE_BLOB;
        var rawSpan = isBlob
            ? (pStmt != 0 ? NativeSqlite.ColumnBlobSpan(pStmt, col) : raw.sqlite3_column_blob(stmt, col))
            : ColTextSpan(stmt, pStmt, col);
        if (!isBlob) { return rawSpan.ToArray(); }
        if (PayloadCodec.TryDecodeToUtf8(rawSpan, out var decoded)) { return decoded; }
        if (PayloadCodec.IsDictZstd(rawSpan))
        {
            ReloadQueueDictsRaw();
            if (PayloadCodec.TryDecodeToUtf8(rawSpan, out decoded)) { return decoded; }
        }
        return rawSpan.ToArray();
    }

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
