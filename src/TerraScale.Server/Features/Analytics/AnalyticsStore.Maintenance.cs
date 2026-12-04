using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace TerraScale.Server.Features.Analytics;

public sealed partial class AnalyticsStore
{
    public const int MaxReaders = 4;

    private readonly SemaphoreSlim _readerSlots = new(MaxReaders, MaxReaders);
    private readonly ConcurrentBag<SqliteConnection> _readers = [];
    private int _schemaReady;

    public static string BillingPeriod(long minuteEpoch) =>
        DateTimeOffset.FromUnixTimeSeconds(minuteEpoch).ToString("yyyy-MM", CultureInfo.InvariantCulture);

    public async ValueTask<PendingBillingOutcome> ListPendingBillingAsync(int limit, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await ExecuteAsync<PendingBillingOutcome>(
                async (conn, ct) =>
                {
                    await using var command = conn.CreateCommand();
                    command.CommandText = "SELECT project_id, period, requests, attempts FROM pending_billing WHERE requests > 0 ORDER BY period, project_id LIMIT @limit;";
                    command.Parameters.AddWithValue("@limit", Math.Max(1, limit));
                    var pending = new List<PendingBillingDelta>();
                    await using var reader = await command.ExecuteReaderAsync(ct);
                    while (await reader.ReadAsync(ct))
                    {
                        pending.Add(new PendingBillingDelta(reader.GetString(0), reader.GetString(1), reader.GetInt64(2), reader.GetInt32(3)));
                    }

                    return pending;
                },
                static failure => failure,
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public ValueTask<AnalyticsFlushOutcome> CompleteBillingAsync(PendingBillingDelta delta, CancellationToken cancellationToken) =>
        UpdateBillingAsync(
            """
            UPDATE pending_billing SET requests = requests - @requests, attempts = 0 WHERE project_id = @project AND period = @period;
            DELETE FROM pending_billing WHERE project_id = @project AND period = @period AND requests <= 0;
            """,
            delta,
            cancellationToken);

    public ValueTask<AnalyticsFlushOutcome> DeferBillingAsync(PendingBillingDelta delta, CancellationToken cancellationToken) =>
        UpdateBillingAsync(
            "UPDATE pending_billing SET attempts = attempts + 1 WHERE project_id = @project AND period = @period;",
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

    private static async Task QueueBillingAsync(SqliteConnection conn, SqliteTransaction tx, IReadOnlyList<MetricDelta> deltas, CancellationToken cancellationToken)
    {
        var grouped = new Dictionary<(string Project, string Period), long>();
        foreach (var delta in deltas)
        {
            if (delta.Totals.Requests <= 0 || !EndpointGroups.IsBillable(delta.Key.EndpointGroup))
            {
                continue;
            }

            var key = (delta.Key.ProjectId, BillingPeriod(delta.Key.MinuteEpoch));
            grouped[key] = grouped.GetValueOrDefault(key) + delta.Totals.Requests;
        }

        if (grouped.Count == 0)
        {
            return;
        }

        await using var command = conn.CreateCommand();
        command.Transaction = tx;
        command.CommandText =
            """
            INSERT INTO pending_billing (project_id, period, requests, attempts) VALUES (@project, @period, @requests, 0)
            ON CONFLICT(project_id, period) DO UPDATE SET requests = requests + excluded.requests;
            """;
        var project = command.Parameters.Add(new SqliteParameter("@project", string.Empty));
        var period = command.Parameters.Add(new SqliteParameter("@period", string.Empty));
        var requests = command.Parameters.Add(new SqliteParameter("@requests", 0L));
        foreach (var ((projectId, billingPeriod), count) in grouped)
        {
            project.Value = projectId;
            period.Value = billingPeriod;
            requests.Value = count;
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
            var existing = new HashSet<string>(StringComparer.Ordinal);
            await using (var info = conn.CreateCommand())
            {
                info.CommandText = $"PRAGMA table_info({table});";
                await using var reader = await info.ExecuteReaderAsync(cancellationToken);
                while (await reader.ReadAsync(cancellationToken))
                {
                    existing.Add(reader.GetString(1));
                }
            }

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

            foreach (var column in missing)
            {
                await using var alter = conn.CreateCommand();
                alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} INTEGER NOT NULL DEFAULT 0;";
                await alter.ExecuteNonQueryAsync(cancellationToken);
            }
        }
    }

    private async ValueTask<T> ReadAsync<T>(
        Func<SqliteConnection, CancellationToken, Task<T>> operation,
        Func<AnalyticsStorageFailure, T> fail,
        CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _schemaReady) == 0)
        {
            await _gate.WaitAsync(cancellationToken);
            try
            {
                var ready = await ExecuteAsync(static (_, _) => Task.FromResult(true), static _ => false, cancellationToken);
                if (!ready)
                {
                    return fail(new AnalyticsStorageFailure("Analytics store is unavailable."));
                }

                Volatile.Write(ref _schemaReady, 1);
            }
            finally
            {
                _gate.Release();
            }
        }

        await _readerSlots.WaitAsync(cancellationToken);
        SqliteConnection? reader = null;
        try
        {
            if (!_readers.TryTake(out reader))
            {
                reader = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = config.DatabasePath,
                    Mode = SqliteOpenMode.ReadOnly,
                    Pooling = false,
                }.ToString());
                await reader.OpenAsync(cancellationToken);
            }

            var result = await operation(reader, cancellationToken);
            _readers.Add(reader);
            reader = null;
            return result;
        }
        catch (SqliteException ex)
        {
            return fail(new AnalyticsStorageFailure($"Analytics read error {ex.SqliteErrorCode}: {ex.Message}"));
        }
        catch (IOException ex)
        {
            return fail(new AnalyticsStorageFailure($"Analytics read I/O error: {ex.Message}"));
        }
        finally
        {
            if (reader is not null)
            {
                await reader.DisposeAsync();
            }

            _readerSlots.Release();
        }
    }

    private async ValueTask DisposeReadersAsync()
    {
        while (_readers.TryTake(out var reader))
        {
            await reader.DisposeAsync();
        }

        _readerSlots.Dispose();
    }
}
