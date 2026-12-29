using Microsoft.Data.Sqlite;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Observe.Traces;

internal sealed partial class AppTraceStore
{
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
