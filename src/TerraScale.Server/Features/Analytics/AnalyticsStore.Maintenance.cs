using System.Globalization;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace TerraScale.Server.Features.Analytics;

public sealed partial class AnalyticsStore
{
    public static string BillingPeriod(long minuteEpoch) =>
        DateTimeOffset.FromUnixTimeSeconds(minuteEpoch).ToString("yyyy-MM", CultureInfo.InvariantCulture);

    public async ValueTask<PendingBillingOutcome> ClaimPendingBillingAsync(int limit, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await ExecuteAsync<PendingBillingOutcome>(
                async (conn, ct) =>
                {
                    await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);
                    var rows = await ReadPendingBillingAsync(conn, tx, limit, ct);
                    var claimed = new List<PendingBillingDelta>(rows.Count);
                    await using var claim = conn.CreateCommand();
                    claim.Transaction = tx;
                    claim.CommandText = "UPDATE pending_billing SET batch_id = @batch, batch_requests = requests, batch_rows_read = rows_read, batch_rows_written = rows_written, batch_frames = frames, batch_bytes_in = bytes_in, batch_bytes_out = bytes_out WHERE project_id = @project AND period = @period;";
                    var batchParameter = claim.Parameters.Add(new SqliteParameter("@batch", string.Empty));
                    var projectParameter = claim.Parameters.Add(new SqliteParameter("@project", string.Empty));
                    var periodParameter = claim.Parameters.Add(new SqliteParameter("@period", string.Empty));
                    foreach (var row in rows)
                    {
                        if (row.BatchId.Length > 0 && row.BatchUsage != default)
                        {
                            claimed.Add(new PendingBillingDelta(row.ProjectId, row.Period, row.BatchUsage, row.Attempts, row.BatchId));
                            continue;
                        }

                        var batch = Guid.NewGuid().ToString("N");
                        batchParameter.Value = batch;
                        projectParameter.Value = row.ProjectId;
                        periodParameter.Value = row.Period;
                        await claim.ExecuteNonQueryAsync(ct);
                        claimed.Add(new PendingBillingDelta(row.ProjectId, row.Period, row.Usage, row.Attempts, batch));
                    }

                    await tx.CommitAsync(ct);
                    return claimed;
                },
                static failure => failure,
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private readonly record struct PendingBillingRow(string ProjectId, string Period, OriginUsage Usage, int Attempts, string BatchId, OriginUsage BatchUsage);

    private static async Task<List<PendingBillingRow>> ReadPendingBillingAsync(SqliteConnection conn, SqliteTransaction tx, int limit, CancellationToken cancellationToken)
    {
        await using var command = conn.CreateCommand();
        command.Transaction = tx;
        command.CommandText =
            """
            SELECT project_id, period, attempts, batch_id, requests, rows_read, rows_written, frames, bytes_in, bytes_out,
                   batch_requests, batch_rows_read, batch_rows_written, batch_frames, batch_bytes_in, batch_bytes_out FROM pending_billing
            WHERE requests > 0 OR rows_read > 0 OR rows_written > 0 OR frames > 0 OR bytes_in > 0 OR bytes_out > 0
            ORDER BY queue_position LIMIT @limit;
            """;
        command.Parameters.AddWithValue("@limit", Math.Max(1, limit));
        var rows = new List<PendingBillingRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new PendingBillingRow(reader.GetString(0), reader.GetString(1), ReadUsage(reader, 4), reader.GetInt32(2), reader.GetString(3), ReadUsage(reader, 10)));
        }

        return rows;
    }

    private static OriginUsage ReadUsage(SqliteDataReader reader, int start) => new(
        reader.GetInt64(start), reader.GetInt64(start + 1), reader.GetInt64(start + 2),
        reader.GetInt64(start + 3), reader.GetInt64(start + 4), reader.GetInt64(start + 5));

    private const string NextQueuePosition = "(SELECT COALESCE(MAX(queue_position), 0) + 1 FROM pending_billing)";

    public ValueTask<AnalyticsFlushOutcome> CompleteBillingAsync(PendingBillingDelta delta, CancellationToken cancellationToken) =>
        UpdateBillingAsync(
            $"""
            UPDATE pending_billing SET requests = requests - batch_requests, batch_requests = 0,
                rows_read = rows_read - batch_rows_read, batch_rows_read = 0,
                rows_written = rows_written - batch_rows_written, batch_rows_written = 0,
                frames = frames - batch_frames, batch_frames = 0,
                bytes_in = bytes_in - batch_bytes_in, batch_bytes_in = 0,
                bytes_out = bytes_out - batch_bytes_out, batch_bytes_out = 0, batch_id = '', attempts = 0, queue_position = {NextQueuePosition}
            WHERE project_id = @project AND period = @period AND batch_id = @batch;
            DELETE FROM pending_billing WHERE project_id = @project AND period = @period AND requests <= 0 AND rows_read <= 0 AND rows_written <= 0 AND frames <= 0 AND bytes_in <= 0 AND bytes_out <= 0;
            """,
            delta,
            cancellationToken);

    public ValueTask<AnalyticsFlushOutcome> DeferBillingAsync(PendingBillingDelta delta, CancellationToken cancellationToken) =>
        UpdateBillingAsync(
            $"UPDATE pending_billing SET attempts = attempts + 1, queue_position = {NextQueuePosition} WHERE project_id = @project AND period = @period;",
            delta,
            cancellationToken);

    public ValueTask<AnalyticsFlushOutcome> DropBillingAsync(PendingBillingDelta delta, CancellationToken cancellationToken) =>
        UpdateBillingAsync(
            "DELETE FROM pending_billing WHERE project_id = @project AND period = @period;",
            delta,
            cancellationToken);

    private async ValueTask<AnalyticsFlushOutcome> UpdateBillingAsync(string sql, PendingBillingDelta delta, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await ExecuteAsync<AnalyticsFlushOutcome>(
                async (conn, ct) =>
                {
                    await using var command = conn.CreateCommand();
                    command.CommandText = sql;
                    command.Parameters.AddWithValue("@project", delta.ProjectId);
                    command.Parameters.AddWithValue("@period", delta.Period);
                    command.Parameters.AddWithValue("@requests", delta.Requests);
                    command.Parameters.AddWithValue("@batch", delta.Batch);
                    var changed = await command.ExecuteNonQueryAsync(ct);
                    return new AnalyticsFlushed(changed, delta.Requests, new Dictionary<string, long>(StringComparer.Ordinal));
                },
                static failure => failure,
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static readonly string QueueSql =
        $"""
        INSERT INTO pending_billing (project_id, period, requests, rows_read, rows_written, frames, bytes_in, bytes_out, attempts, queue_position)
        VALUES (@project, @period, @requests, @rows_read, @rows_written, @frames, @bytes_in, @bytes_out, 0, {NextQueuePosition})
        ON CONFLICT(project_id, period) DO UPDATE SET
            requests = requests + excluded.requests,
            rows_read = rows_read + excluded.rows_read,
            rows_written = rows_written + excluded.rows_written,
            frames = frames + excluded.frames,
            bytes_in = bytes_in + excluded.bytes_in,
            bytes_out = bytes_out + excluded.bytes_out;
        """;

    private readonly Lock _usageLock = new();
    private readonly Dictionary<(string Project, string Period), UsageBatch> _usageBatches = [];

    private sealed class UsageBatch(OriginUsage usage)
    {
        public OriginUsage Total = usage;
        public readonly TaskCompletionSource<bool> Saved = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private ValueTask<bool> QueueUsageAsync(string project, string period, OriginUsage usage)
    {
        if (_gate.Wait(0))
        {
            return ValueTask.FromResult(WriteUsageAndRelease(project, period, usage));
        }

        var key = (project, period);
        UsageBatch batch;
        lock (_usageLock)
        {
            if (_usageBatches.TryGetValue(key, out var pending))
            {
                pending.Total = pending.Total.Add(usage);
                return new ValueTask<bool>(pending.Saved.Task);
            }

            batch = new UsageBatch(usage);
            _usageBatches.Add(key, batch);
        }

        return SaveBatchAsync(key, batch);
    }

    private async ValueTask<bool> SaveBatchAsync((string Project, string Period) key, UsageBatch batch)
    {
        try
        {
            await _gate.WaitAsync();
            lock (_usageLock) { _usageBatches.Remove(key); }
            var saved = WriteUsageAndRelease(key.Project, key.Period, batch.Total);
            batch.Saved.SetResult(saved);
            return saved;
        }
        catch (Exception ex)
        {
            lock (_usageLock)
            {
                if (_usageBatches.GetValueOrDefault(key) == batch) { _usageBatches.Remove(key); }
            }
            batch.Saved.SetException(ex);
            throw;
        }
    }

    private bool TryQueueUsage(string project, string period, OriginUsage usage)
    {
        _gate.Wait();
        return WriteUsageAndRelease(project, period, usage);
    }

    private bool WriteUsageAndRelease(string project, string period, OriginUsage usage)
    {
        try
        {
            if (_connection?.Handle is not { } db)
            {
                return false;
            }

            var write = _queueWrite ??= Prepare(db, QueueSql);
            Check(raw.sqlite3_bind_text(write, 1, project), db);
            Check(raw.sqlite3_bind_text(write, 2, period), db);
            Check(raw.sqlite3_bind_int64(write, 3, usage.Requests), db);
            Check(raw.sqlite3_bind_int64(write, 4, usage.RowsRead), db);
            Check(raw.sqlite3_bind_int64(write, 5, usage.RowsWritten), db);
            Check(raw.sqlite3_bind_int64(write, 6, usage.Frames), db);
            Check(raw.sqlite3_bind_int64(write, 7, usage.BytesIn), db);
            Check(raw.sqlite3_bind_int64(write, 8, usage.BytesOut), db);
            var rc = raw.sqlite3_step(write);
            raw.sqlite3_reset(write);
            return rc == raw.SQLITE_DONE;
        }
        catch (SqliteException)
        {
            _queueWrite?.Dispose();
            _queueWrite = null;
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static async Task QueueBillingAsync(SqliteConnection conn, SqliteTransaction tx, IReadOnlyList<BillableDelta> billable, CancellationToken cancellationToken)
    {
        if (billable.Count == 0)
        {
            return;
        }

        await using var command = conn.CreateCommand();
        command.Transaction = tx;
        command.CommandText = QueueSql;
        var project = command.Parameters.Add(new SqliteParameter("@project", string.Empty));
        var period = command.Parameters.Add(new SqliteParameter("@period", string.Empty));
        var requests = command.Parameters.Add(new SqliteParameter("@requests", 0L));
        var rowsRead = command.Parameters.Add(new SqliteParameter("@rows_read", 0L));
        var rowsWritten = command.Parameters.Add(new SqliteParameter("@rows_written", 0L));
        var frames = command.Parameters.Add(new SqliteParameter("@frames", 0L));
        var bytesIn = command.Parameters.Add(new SqliteParameter("@bytes_in", 0L));
        var bytesOut = command.Parameters.Add(new SqliteParameter("@bytes_out", 0L));
        foreach (var delta in billable)
        {
            project.Value = delta.ProjectId;
            period.Value = delta.Period;
            requests.Value = delta.Usage.Requests;
            rowsRead.Value = delta.Usage.RowsRead;
            rowsWritten.Value = delta.Usage.RowsWritten;
            frames.Value = delta.Usage.Frames;
            bytesIn.Value = delta.Usage.BytesIn;
            bytesOut.Value = delta.Usage.BytesOut;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static async Task EnableIncrementalVacuumAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        await using var probe = conn.CreateCommand();
        probe.CommandText = "PRAGMA auto_vacuum;";
        var mode = Convert.ToInt64(await probe.ExecuteScalarAsync(cancellationToken) ?? 0L, CultureInfo.InvariantCulture);
        if (mode == 2)
        {
            return;
        }

        await using var command = conn.CreateCommand();
        command.CommandText = "PRAGMA auto_vacuum = INCREMENTAL; VACUUM;";
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task MigrateColumnsAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        foreach (var table in (string[])[AnalyticsWindow.MinuteTable, AnalyticsWindow.HourTable])
        {
            var existing = await ColumnNamesAsync(conn, table, cancellationToken);
            var missing = new List<string>();
            for (var i = MetricTotals.LegacyHistogramBuckets; i < MetricTotals.HistogramBuckets; i++)
            {
                var column = "hist_b" + i.ToString(CultureInfo.InvariantCulture);
                if (!existing.Contains(column))
                {
                    missing.Add(column);
                }
            }

            if (!existing.Contains("max_latency_us"))
            {
                missing.Add("max_latency_us");
            }

            await AddIntegerColumnsAsync(conn, table, missing, cancellationToken);
        }

        var billingColumns = await ColumnNamesAsync(conn, "pending_billing", cancellationToken);
        await AddIntegerColumnsAsync(conn, "pending_billing", ((string[])["queue_position", "rows_read", "rows_written", "frames", "bytes_in", "bytes_out",
            "batch_requests", "batch_rows_read", "batch_rows_written", "batch_frames", "batch_bytes_in", "batch_bytes_out"]).Where(column => !billingColumns.Contains(column)).ToList(), cancellationToken);
        if (!billingColumns.Contains("batch_id"))
        {
            await using var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE pending_billing ADD COLUMN batch_id TEXT NOT NULL DEFAULT '';";
            await alter.ExecuteNonQueryAsync(cancellationToken);
        }

        await using var index = conn.CreateCommand();
        index.CommandText = "CREATE INDEX IF NOT EXISTS ix_pending_billing_queue ON pending_billing (queue_position);";
        await index.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<HashSet<string>> ColumnNamesAsync(SqliteConnection conn, string table, CancellationToken cancellationToken)
    {
        var existing = new HashSet<string>(StringComparer.Ordinal);
        await using var info = conn.CreateCommand();
        info.CommandText = $"PRAGMA table_info({table});";
        await using var reader = await info.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            existing.Add(reader.GetString(1));
        }

        return existing;
    }

    private static async Task AddIntegerColumnsAsync(SqliteConnection conn, string table, List<string> missing, CancellationToken cancellationToken)
    {
        foreach (var column in missing)
        {
            await using var alter = conn.CreateCommand();
            alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} INTEGER NOT NULL DEFAULT 0;";
            await alter.ExecuteNonQueryAsync(cancellationToken);
        }
    }
}
