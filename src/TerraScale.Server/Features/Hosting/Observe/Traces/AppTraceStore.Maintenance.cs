using System.Text;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Engine.Storage;
using TerraScale.Hosting;
using TerraScale.Server.Features.StorageMigration;

namespace TerraScale.Server.Features.Hosting.Observe.Traces;

internal sealed partial class AppTraceStore
{
    private const int MigrationBatchRows = 200;
    private bool _storageMigrated;

    public async ValueTask<long> MigrateLegacyRowsAsync(CancellationToken cancellationToken)
    {
        var compactStorage = engine?.CompactStorageEnabled ?? StorageFormatOptions.ResolveCompactStorage(
            hasPeers: !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TS_PEERS_FILE"))
                || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TS_PEERS")));
        if (!compactStorage || Volatile.Read(ref _storageMigrated))
        {
            return 0;
        }

        long migrated = 0;
        var after = string.Empty;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (readCount, updatedCount, lastId, ok) = await MigrateLegacyBatchAsync(after, cancellationToken).ConfigureAwait(false);
            if (!ok)
            {
                return migrated;
            }

            migrated += updatedCount;
            if (readCount < MigrationBatchRows || string.IsNullOrEmpty(lastId))
            {
                break;
            }

            after = lastId;
            await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken).ConfigureAwait(false);
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var vacuumOk = await ExecuteAsync(
                (conn, ct) => SqliteVacuumGuard.TryConvertOrVacuumAsync(
                    conn,
                    DatabasePath,
                    runEvenIfIncremental: migrated > 0,
                    restoreTempStoreMemory: false,
                    ct).AsTask(),
                static _ => false,
                cancellationToken).ConfigureAwait(false);
            if (vacuumOk)
            {
                Volatile.Write(ref _storageMigrated, true);
            }
        }
        finally
        {
            _gate.Release();
        }

        return migrated;
    }

    private async ValueTask<(int ReadCount, long UpdatedCount, string LastId, bool Ok)> MigrateLegacyBatchAsync(
        string after, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        Interlocked.Increment(ref _flushSequence);
        try
        {
            return await ExecuteAsync(
                async (conn, ct) =>
                {
                    var db = conn.Handle!;
                    var readCount = 0;
                    var lastId = after;
                    var updates = new List<(string SpanId, byte[] Blob, int ApproxBytes)>();

                    using (var sel = Prepare(db,
                        """
                        SELECT span_id, spans_json
                        FROM app_traces
                        WHERE span_id > ?
                          AND (typeof(spans_json) = 'text' OR (typeof(spans_json) = 'blob' AND substr(spans_json, 1, 1) IN (X'5B', X'7B')))
                        ORDER BY span_id ASC
                        LIMIT ?;
                        """))
                    {
                        Check(raw.sqlite3_bind_text(sel, 1, after), db);
                        Check(raw.sqlite3_bind_int(sel, 2, MigrationBatchRows), db);
                        while (raw.sqlite3_step(sel) == raw.SQLITE_ROW)
                        {
                            readCount++;
                            var spanId = raw.sqlite3_column_text(sel, 0).utf8_to_string();
                            lastId = spanId;
                            var colType = raw.sqlite3_column_type(sel, 1);
                            byte[] rawBytes;
                            if (colType == raw.SQLITE_TEXT)
                            {
                                rawBytes = Encoding.UTF8.GetBytes(raw.sqlite3_column_text(sel, 1).utf8_to_string());
                            }
                            else if (colType == raw.SQLITE_BLOB)
                            {
                                rawBytes = raw.sqlite3_column_blob(sel, 1).ToArray();
                            }
                            else
                            {
                                continue;
                            }

                            if (!PayloadCodec.IsEncodedBlob(rawBytes)
                                && PayloadCodec.TryCompressStandalone(rawBytes, out var compressed, MinTraceCompressBytes))
                            {
                                updates.Add((spanId, compressed, 256 + compressed.Length));
                            }
                        }
                    }

                    if (updates.Count > 0)
                    {
                        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
                        using var upd = Prepare(db, "UPDATE app_traces SET spans_json = ?, approx_bytes = ? WHERE span_id = ?;");
                        for (var i = 0; i < updates.Count; i++)
                        {
                            ct.ThrowIfCancellationRequested();
                            var item = updates[i];
                            Check(raw.sqlite3_bind_blob(upd, 1, item.Blob), db);
                            Check(raw.sqlite3_bind_int(upd, 2, item.ApproxBytes), db);
                            Check(raw.sqlite3_bind_text(upd, 3, item.SpanId), db);
                            var rc = raw.sqlite3_step(upd);
                            if (rc != raw.SQLITE_DONE)
                            {
                                raw.sqlite3_reset(upd);
                                SqliteException.ThrowExceptionForRC(rc, db);
                            }

                            Check(raw.sqlite3_reset(upd), db);
                        }

                        await tx.CommitAsync(ct).ConfigureAwait(false);
                    }

                    return (readCount, (long)updates.Count, lastId, true);
                },
                static _ => (0, 0L, string.Empty, false),
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Increment(ref _flushSequence);
            _gate.Release();
        }
    }

    public async ValueTask<AppTraceFlushOutcome> PruneAsync(CancellationToken cancellationToken)
    {
        var cutoffMs = (timeProvider.GetUtcNow() - config.Retention).ToUnixTimeMilliseconds();
        var removed = 0;

        for (var batch = 0; batch < MaxPruneBatches; batch++)
        {
            var step = await PruneExpiredBatchAsync(cutoffMs, cancellationToken).ConfigureAwait(false);
            if (step is AppTraceStorageFailure failure)
            {
                return failure;
            }

            var count = step is AppTraceFlushed f ? f.Removed : 0;
            removed += count;
            if (count < PruneBatchRows)
            {
                break;
            }
        }

        var bounded = await EnforceBoundsAsync(cancellationToken).ConfigureAwait(false);
        if (bounded is AppTraceStorageFailure boundFailure)
        {
            return boundFailure;
        }

        removed += bounded is AppTraceFlushed bf ? bf.Removed : 0;
        await MaintainAsync(vacuum: removed > 0, cancellationToken).ConfigureAwait(false);
        return new AppTraceFlushed(0, removed);
    }

    public async ValueTask<AppTraceFlushOutcome> DeleteAppAsync(AppKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        recorder.RemoveApp(key);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ExecuteAsync<AppTraceFlushOutcome>(
                async (conn, ct) =>
                {
                    await using var command = conn.CreateCommand();
                    command.CommandText = "DELETE FROM app_traces WHERE project_id = @project AND app_name = @app;";
                    command.Parameters.AddWithValue("@project", key.ProjectId);
                    command.Parameters.AddWithValue("@app", key.Name);
                    var removed = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    return new AppTraceFlushed(0, removed);
                },
                static failure => failure,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask<AppTraceFlushOutcome> DeleteProjectAsync(string projectId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectId);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            recorder.RemoveProject(projectId);
            return await ExecuteAsync<AppTraceFlushOutcome>(
                async (conn, ct) =>
                {
                    await using var command = conn.CreateCommand();
                    command.CommandText = "DELETE FROM app_traces WHERE project_id = @project;";
                    command.Parameters.AddWithValue("@project", projectId);
                    var removed = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    return new AppTraceFlushed(0, removed);
                },
                static failure => failure,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async ValueTask<AppTraceFlushOutcome> PruneExpiredBatchAsync(long cutoffMs, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ExecuteAsync<AppTraceFlushOutcome>(
                async (conn, ct) =>
                {
                    await using var command = conn.CreateCommand();
                    command.CommandText =
                        $"""
                        DELETE FROM app_traces WHERE span_id IN (
                            SELECT span_id FROM app_traces
                            WHERE started_at_ms < @cutoff
                            ORDER BY started_at_ms ASC
                            LIMIT {PruneBatchRows});
                        """;
                    command.Parameters.AddWithValue("@cutoff", cutoffMs);
                    var removed = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    return new AppTraceFlushed(0, removed);
                },
                static failure => failure,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async ValueTask<AppTraceFlushOutcome> EnforceBoundsAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ExecuteAsync<AppTraceFlushOutcome>(
                async (conn, ct) =>
                {
                    var totalRemoved = 0;
                    var overApps = new List<(string ProjectId, string App, long Excess)>();
                    await using (var findCmd = conn.CreateCommand())
                    {
                        findCmd.CommandText =
                            """
                            SELECT project_id, app_name, COUNT(*) AS cnt
                            FROM app_traces
                            GROUP BY project_id, app_name
                            HAVING cnt > @maxPerApp;
                            """;
                        findCmd.Parameters.AddWithValue("@maxPerApp", config.MaxTracesPerApp);
                        await using var r = await findCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                        while (await r.ReadAsync(ct).ConfigureAwait(false))
                        {
                            overApps.Add((r.GetString(0), r.GetString(1), r.GetInt64(2) - config.MaxTracesPerApp));
                        }
                    }

                    for (var i = 0; i < overApps.Count; i++)
                    {
                        var (proj, app, excess) = overApps[i];
                        await using var delCmd = conn.CreateCommand();
                        delCmd.CommandText =
                            """
                            DELETE FROM app_traces WHERE span_id IN (
                                SELECT span_id FROM app_traces
                                WHERE project_id = @project AND app_name = @app
                                ORDER BY started_at_ms ASC, span_id ASC
                                LIMIT @excess);
                            """;
                        delCmd.Parameters.AddWithValue("@project", proj);
                        delCmd.Parameters.AddWithValue("@app", app);
                        delCmd.Parameters.AddWithValue("@excess", excess);
                        totalRemoved += await delCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    }

                    for (var pass = 0; pass < 32; pass++)
                    {
                        long totalRows;
                        long totalBytes;
                        await using (var statCmd = conn.CreateCommand())
                        {
                            statCmd.CommandText = "SELECT COUNT(*), COALESCE(SUM(approx_bytes), 0) FROM app_traces;";
                            await using var r = await statCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                            await r.ReadAsync(ct).ConfigureAwait(false);
                            totalRows = r.GetInt64(0);
                            totalBytes = r.GetInt64(1);
                        }

                        var excessRows = totalRows - config.MaxTracesTotal;
                        if (excessRows <= 0 && totalBytes <= config.MaxBytesTotal)
                        {
                            break;
                        }

                        var toDelete = excessRows > 0
                            ? Math.Min(excessRows, PruneBatchRows)
                            : Math.Min(totalRows, 1000L);
                        if (toDelete <= 0)
                        {
                            break;
                        }

                        await using var delCmd = conn.CreateCommand();
                        delCmd.CommandText =
                            """
                            DELETE FROM app_traces WHERE span_id IN (
                                SELECT span_id FROM app_traces
                                ORDER BY started_at_ms ASC, span_id ASC
                                LIMIT @limit);
                            """;
                        delCmd.Parameters.AddWithValue("@limit", toDelete);
                        var deleted = await delCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                        totalRemoved += deleted;
                        if (deleted == 0)
                        {
                            break;
                        }
                    }

                    return new AppTraceFlushed(0, totalRemoved);
                },
                static failure => failure,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async ValueTask MaintainAsync(bool vacuum, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await ExecuteAsync(
                async (conn, ct) =>
                {
                    await using var command = conn.CreateCommand();
                    command.CommandText = vacuum
                        ? "PRAGMA incremental_vacuum(2000); PRAGMA wal_checkpoint(PASSIVE);"
                        : "PRAGMA wal_checkpoint(PASSIVE);";
                    await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    return true;
                },
                static _ => false,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async ValueTask<T> ExecuteAsync<T>(
        Func<SqliteConnection, CancellationToken, Task<T>> operation,
        Func<AppTraceStorageFailure, T> fail,
        CancellationToken cancellationToken)
    {
        try
        {
            var conn = await EnsureOpenAsync(cancellationToken).ConfigureAwait(false);
            return await operation(conn, cancellationToken).ConfigureAwait(false);
        }
        catch (SqliteException)
        {
            await ResetConnectionAsync().ConfigureAwait(false);
            return fail(new AppTraceStorageFailure("App trace storage failed."));
        }
        catch (IOException)
        {
            await ResetConnectionAsync().ConfigureAwait(false);
            return fail(new AppTraceStorageFailure("App trace storage I/O failed."));
        }
    }

    private async ValueTask<SqliteConnection> EnsureOpenAsync(CancellationToken cancellationToken)
    {
        if (_connection is { } open)
        {
            return open;
        }

        var directory = Path.GetDirectoryName(config.DatabasePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = config.DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString());
        try
        {
            await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = conn.CreateCommand();
            command.CommandText = SchemaSql();
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            command.CommandText = "SELECT 1 FROM pragma_table_info('app_traces') WHERE name = 'tenant_id';";
            if (await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is null)
            {
                command.CommandText = "ALTER TABLE app_traces ADD COLUMN tenant_id TEXT;";
                await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            await conn.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        _connection = conn;
        Volatile.Write(ref _schemaReady, 1);
        return conn;
    }

    private SqliteConnection OpenReadOnly() =>
        new(new SqliteConnectionStringBuilder
        {
            DataSource = config.DatabasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString());

    private async ValueTask ResetConnectionAsync()
    {
        if (_connection is { } conn)
        {
            _connection = null;
            await conn.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static string SchemaSql() =>
        """
        PRAGMA auto_vacuum = INCREMENTAL;
        PRAGMA journal_mode = WAL;
        PRAGMA synchronous = NORMAL;
        PRAGMA busy_timeout = 5000;
        PRAGMA wal_autocheckpoint = 0;
        CREATE TABLE IF NOT EXISTS app_traces (
            span_id TEXT NOT NULL PRIMARY KEY,
            trace_id TEXT NOT NULL,
            parent_span_id TEXT,
            project_id TEXT NOT NULL,
            app_name TEXT NOT NULL,
            version TEXT NOT NULL,
            trigger TEXT NOT NULL,
            method TEXT NOT NULL,
            route TEXT NOT NULL,
            status INTEGER NOT NULL,
            error_code TEXT,
            sample_reason TEXT NOT NULL,
            started_at_ms INTEGER NOT NULL,
            duration_us INTEGER NOT NULL,
            dropped_spans INTEGER NOT NULL DEFAULT 0,
            span_count INTEGER NOT NULL DEFAULT 0,
            spans_json BLOB NOT NULL,
            node TEXT NOT NULL,
            region TEXT NOT NULL,
            approx_bytes INTEGER NOT NULL DEFAULT 256,
            tenant_id TEXT
        ) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS ix_app_traces_app_time ON app_traces (project_id, app_name, started_at_ms DESC);
        CREATE INDEX IF NOT EXISTS ix_app_traces_app_route ON app_traces (project_id, app_name, route, started_at_ms DESC);
        CREATE INDEX IF NOT EXISTS ix_app_traces_app_duration ON app_traces (project_id, app_name, duration_us DESC, started_at_ms DESC);
        CREATE INDEX IF NOT EXISTS ix_app_traces_trace ON app_traces (project_id, trace_id);
        CREATE INDEX IF NOT EXISTS ix_app_traces_started ON app_traces (started_at_ms);
        """;
}
