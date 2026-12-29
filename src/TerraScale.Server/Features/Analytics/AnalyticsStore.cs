using System.Text;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Server.Features.Billing;

namespace TerraScale.Server.Features.Analytics;

public sealed partial class AnalyticsStore(
    AnalyticsConfig config,
    MetricsAggregator aggregator,
    StorageMeter storageMeter,
    TimeProvider timeProvider) : IAsyncDisposable
{
    private static readonly string[] SumColumns = [
        "requests", "status_2xx", "status_4xx", "status_5xx", "bytes_in", "bytes_out", "latency_sum_us",
        .. Enumerable.Range(0, MetricTotals.HistogramBuckets).Select(static i => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"hist_b{i}")),
        "client_closed",
    ];
    private static readonly string AggregateColumns = string.Join(", ", SumColumns.Select(static name => $"SUM({name})")) + ", MAX(max_latency_us)";
    private static readonly string MinuteUpsert = UpsertSql(AnalyticsWindow.MinuteTable);
    private static readonly string HourUpsert = UpsertSql(AnalyticsWindow.HourTable);

    public const int PruneBatchRows = 5_000;

    public const int MaxPruneBatches = 200;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private long _namesSince = long.MaxValue;

    public long NamesSince => Volatile.Read(ref _namesSince);

    private SqliteConnection? _connection;
    private int _disposed;
    private int _billingQueue;

    public string DatabasePath => config.DatabasePath;

    public bool BillingQueueEnabled => Volatile.Read(ref _billingQueue) == 1;

    public bool EnableBillingQueue(bool enabled)
    {
        Volatile.Write(ref _billingQueue, enabled ? 1 : 0);
        return enabled;
    }

    public async ValueTask<AnalyticsFlushOutcome> FlushBillableAsync(CancellationToken cancellationToken)
    {
        if (!BillingQueueEnabled)
        {
            return new AnalyticsFlushed(0, 0, new Dictionary<string, long>(StringComparer.Ordinal));
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var billable = aggregator.DrainBillable();
            if (billable.Count == 0)
            {
                return new AnalyticsFlushed(0, 0, new Dictionary<string, long>(StringComparer.Ordinal));
            }

            AnalyticsStorageFailure? failure;
            try
            {
                failure = await WriteDeltasAsync([], billable, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                aggregator.RestoreBillable(billable);
                throw;
            }

            if (failure is { } writeFailure)
            {
                aggregator.RestoreBillable(billable);
                return writeFailure;
            }

            return Summarize([], billable);
        }
        finally
        {
            _gate.Release();
        }
    }

    public ValueTask CheckpointWalPassiveAsync(CancellationToken cancellationToken) =>
        MaintainAsync(vacuum: false, cancellationToken);

    public async ValueTask<AnalyticsFlushOutcome> FlushAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        Interlocked.Increment(ref _flushSequence);
        try
        {
            var deltas = aggregator.DrainDeltas();
            var billable = aggregator.DrainBillable();
            if (deltas.Count == 0 && billable.Count == 0)
            {
                return new AnalyticsFlushed(0, 0, new Dictionary<string, long>(StringComparer.Ordinal));
            }

            AnalyticsStorageFailure? failure;
            try
            {
                failure = await WriteDeltasAsync(deltas, billable, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                aggregator.Restore(deltas);
                aggregator.RestoreBillable(billable);
                throw;
            }

            if (failure is { } writeFailure)
            {
                aggregator.Restore(deltas);
                aggregator.RestoreBillable(billable);
                return writeFailure;
            }

            return Summarize(deltas, billable);
        }
        finally
        {
            Interlocked.Increment(ref _flushSequence);
            _gate.Release();
        }
    }

    public async ValueTask<AnalyticsFlushOutcome> PruneAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var removed = 0;
        foreach (var (table, cutoff) in (ValueTuple<string, long>[])[
            (AnalyticsWindow.MinuteTable, (now - config.MinuteRetention).ToUnixTimeSeconds()),
            (AnalyticsWindow.HourTable, (now - config.HourRetention).ToUnixTimeSeconds())])
        {
            for (var batch = 0; batch < MaxPruneBatches; batch++)
            {
                var deleted = await PruneBatchAsync(table, cutoff, cancellationToken);
                if (deleted is AnalyticsStorageFailure failure)
                {
                    return failure;
                }

                var count = deleted is AnalyticsFlushed flushed ? flushed.Buckets : 0;
                removed += count;
                if (count < PruneBatchRows)
                {
                    break;
                }
            }
        }

        removed += await PruneQueueTablesAsync(now, cancellationToken);
        removed += await PruneDirtyAsync((now - AnalyticsConfig.ClusterDayRetention).ToUnixTimeSeconds(), cancellationToken);
        await MaintainAsync(removed > 0, cancellationToken);
        return new AnalyticsFlushed(removed, 0, new Dictionary<string, long>(StringComparer.Ordinal));
    }

    private async ValueTask<AnalyticsFlushOutcome> PruneBatchAsync(string table, long cutoff, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await ExecuteAsync(
                async (conn, ct) =>
                {
                    await using var command = conn.CreateCommand();
                    command.CommandText =
                        $"""
                        DELETE FROM {table} WHERE (bucket_epoch, project_id, database_key, endpoint_group, region) IN (
                            SELECT bucket_epoch, project_id, database_key, endpoint_group, region FROM {table}
                            WHERE bucket_epoch < @cutoff LIMIT {PruneBatchRows});
                        """;
                    command.Parameters.AddWithValue("@cutoff", cutoff);
                    var removed = await command.ExecuteNonQueryAsync(ct);
                    return (AnalyticsFlushOutcome)new AnalyticsFlushed(removed, 0, new Dictionary<string, long>(StringComparer.Ordinal));
                },
                static failure => failure,
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async ValueTask MaintainAsync(bool vacuum, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            await ExecuteAsync(
                async (conn, ct) =>
                {
                    await using var command = conn.CreateCommand();
                    command.CommandText = vacuum
                        ? "PRAGMA incremental_vacuum(2000); PRAGMA wal_checkpoint(PASSIVE);"
                        : "PRAGMA wal_checkpoint(PASSIVE);";
                    await command.ExecuteNonQueryAsync(ct);
                    return true;
                },
                static _ => false,
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _gate.WaitAsync();
        try
        {
            await ResetConnectionAsync();
        }
        finally
        {
            _gate.Release();
        }

        await DisposeReadersAsync();
        _gate.Dispose();
    }

    private async ValueTask<AnalyticsStorageFailure?> WriteDeltasAsync(
        IReadOnlyList<MetricDelta> deltas,
        IReadOnlyList<BillableDelta> billable,
        CancellationToken cancellationToken)
    {
        var outcome = await ExecuteAsync(
            async (conn, ct) =>
            {
                await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);
                if (deltas.Count > 0)
                {
                    WriteBuckets(conn.Handle!, deltas, ct);
                    await MarkDirtyAsync(conn, tx, deltas, ct);
                }

                if (BillingQueueEnabled)
                {
                    await QueueBillingAsync(conn, tx, billable, ct);
                }

                await tx.CommitAsync(ct);
                return (AnalyticsFlushOutcome)new AnalyticsFlushed(deltas.Count, 0, new Dictionary<string, long>(StringComparer.Ordinal));
            },
            static failure => failure,
            cancellationToken);
        return outcome switch
        {
            AnalyticsFlushed => null,
            AnalyticsStorageFailure failure => failure,
        };
    }

    private static string UpsertSql(string table) =>
        $"""
        INSERT INTO {table} (bucket_epoch, project_id, database_key, endpoint_group, region, {string.Join(", ", SumColumns)}, max_latency_us)
        VALUES (?, ?, ?, ?, ?, {string.Join(", ", Enumerable.Repeat("?", SumColumns.Length))}, ?)
        ON CONFLICT(bucket_epoch, project_id, database_key, endpoint_group, region) DO UPDATE SET
            {string.Join(", ", SumColumns.Select(static name => $"{name} = {name} + excluded.{name}"))},
            max_latency_us = MAX(max_latency_us, excluded.max_latency_us);
        """;

    private static sqlite3_stmt Prepare(sqlite3 db, string sql)
    {
        var rc = raw.sqlite3_prepare_v2(db, sql, out var statement);
        if (rc != raw.SQLITE_OK)
        {
            statement?.Dispose();
            SqliteException.ThrowExceptionForRC(rc, db);
        }

        return statement!;
    }

    private static void WriteBuckets(sqlite3 db, IReadOnlyList<MetricDelta> deltas, CancellationToken cancellationToken)
    {
        using var minute = Prepare(db, MinuteUpsert);
        using var hour = Prepare(db, HourUpsert);
        for (var i = 0; i < deltas.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var delta = deltas[i];
            Upsert(db, minute, delta.Key.MinuteEpoch, delta);
            Upsert(db, hour, AnalyticsWindow.Floor(delta.Key.MinuteEpoch, HourStep), delta);
        }
    }

    private static void Upsert(sqlite3 db, sqlite3_stmt statement, long bucket, in MetricDelta delta)
    {
        var totals = delta.Totals;
        Check(raw.sqlite3_bind_int64(statement, 1, bucket), db);
        Check(raw.sqlite3_bind_text(statement, 2, delta.Key.ProjectId), db);
        Check(raw.sqlite3_bind_text(statement, 3, delta.Key.Database), db);
        Check(raw.sqlite3_bind_text(statement, 4, delta.Key.Endpoint), db);
        Check(raw.sqlite3_bind_text(statement, 5, delta.Key.Region), db);
        Check(raw.sqlite3_bind_int64(statement, 6, totals.Requests), db);
        Check(raw.sqlite3_bind_int64(statement, 7, totals.Status2xx), db);
        Check(raw.sqlite3_bind_int64(statement, 8, totals.Status4xx), db);
        Check(raw.sqlite3_bind_int64(statement, 9, totals.Status5xx), db);
        Check(raw.sqlite3_bind_int64(statement, 10, totals.BytesIn), db);
        Check(raw.sqlite3_bind_int64(statement, 11, totals.BytesOut), db);
        Check(raw.sqlite3_bind_int64(statement, 12, totals.LatencySumUs), db);
        for (var i = 0; i < MetricTotals.HistogramBuckets; i++)
        {
            Check(raw.sqlite3_bind_int64(statement, 13 + i, totals.Histogram[i]), db);
        }

        Check(raw.sqlite3_bind_int64(statement, 13 + MetricTotals.HistogramBuckets, totals.ClientClosed), db);
        Check(raw.sqlite3_bind_int64(statement, 14 + MetricTotals.HistogramBuckets, totals.MaxLatencyUs), db);
        var rc = raw.sqlite3_step(statement);
        if (rc != raw.SQLITE_DONE) { SqliteException.ThrowExceptionForRC(rc, db); }
        Check(raw.sqlite3_reset(statement), db);
    }

    private static void Check(int rc, sqlite3 db)
    {
        if (rc != raw.SQLITE_OK) { SqliteException.ThrowExceptionForRC(rc, db); }
    }

    private static AnalyticsFlushed Summarize(IReadOnlyList<MetricDelta> deltas, IReadOnlyList<BillableDelta> billable)
    {
        var perProject = new Dictionary<string, long>(StringComparer.Ordinal);
        long requests = 0;
        foreach (var delta in deltas)
        {
            requests += delta.Totals.Requests;
            perProject[delta.Key.ProjectId] = perProject.GetValueOrDefault(delta.Key.ProjectId) + delta.Totals.Requests;
        }

        foreach (var delta in billable)
        {
            perProject.TryAdd(delta.ProjectId, 0);
        }

        return new AnalyticsFlushed(deltas.Count, requests, perProject);
    }

    private async ValueTask<T> ExecuteAsync<T>(
        Func<SqliteConnection, CancellationToken, Task<T>> operation,
        Func<AnalyticsStorageFailure, T> fail,
        CancellationToken cancellationToken)
    {
        try
        {
            var conn = await EnsureOpenAsync(cancellationToken);
            return await operation(conn, cancellationToken);
        }
        catch (SqliteException ex)
        {
            await ResetConnectionAsync();
            return fail(new AnalyticsStorageFailure($"Analytics store error {ex.SqliteErrorCode}: {ex.Message}"));
        }
        catch (IOException ex)
        {
            await ResetConnectionAsync();
            return fail(new AnalyticsStorageFailure($"Analytics store I/O error: {ex.Message}"));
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

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = config.DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        };
        var conn = new SqliteConnection(builder.ToString());
        try
        {
            await conn.OpenAsync(cancellationToken);
            await EnableIncrementalVacuumAsync(conn, cancellationToken);
            await using var command = conn.CreateCommand();
            command.CommandText = SchemaSql();
            await command.ExecuteNonQueryAsync(cancellationToken);
            await MigrateColumnsAsync(conn, cancellationToken);
            command.CommandText = "CREATE TABLE IF NOT EXISTS endpoint_names (id INTEGER PRIMARY KEY CHECK (id = 1), since INTEGER NOT NULL); INSERT OR IGNORE INTO endpoint_names (id, since) VALUES (1, @now); SELECT since FROM endpoint_names WHERE id = 1";
            command.Parameters.AddWithValue("@now", timeProvider.GetUtcNow().ToUnixTimeSeconds());
            Volatile.Write(ref _namesSince, Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken), System.Globalization.CultureInfo.InvariantCulture));
            command.Parameters.Clear();
            command.CommandText = "DELETE FROM operation_transfers WHERE scope < @period";
            command.Parameters.AddWithValue("@period", BillingPeriod(timeProvider.GetUtcNow().ToUnixTimeSeconds()));
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
        catch
        {
            await conn.DisposeAsync();
            throw;
        }

        _connection = conn;
        return conn;
    }

    private async ValueTask ResetConnectionAsync()
    {
        if (_connection is { } conn)
        {
            _connection = null;
            await conn.DisposeAsync();
        }
    }

    private static string SchemaSql()
    {
        var histogram = new StringBuilder();
        for (var i = 0; i < MetricTotals.HistogramBuckets; i++)
        {
            histogram.Append(", hist_b").Append(i.ToString(System.Globalization.CultureInfo.InvariantCulture)).Append(" INTEGER NOT NULL DEFAULT 0");
        }

        return $"""
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;
            PRAGMA busy_timeout = 5000;
            PRAGMA wal_autocheckpoint = 0;
            {RollupTableSql(AnalyticsWindow.MinuteTable, histogram.ToString())}
            {RollupTableSql(AnalyticsWindow.HourTable, histogram.ToString())}
            DROP TABLE IF EXISTS storage_snapshots;
            CREATE TABLE IF NOT EXISTS operation_transfers (
                scope TEXT NOT NULL, channel TEXT NOT NULL, amount INTEGER NOT NULL,
                PRIMARY KEY(scope, channel)
            ) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS pending_billing (
                project_id TEXT NOT NULL,
                period TEXT NOT NULL,
                requests INTEGER NOT NULL DEFAULT 0,
                attempts INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (project_id, period)
            ) WITHOUT ROWID;
            {DirtyTableSql}
            {QueueMetricsSchemaSql()}
            """;
    }

    private static string RollupTableSql(string table, string histogram) =>
        $"""
        CREATE TABLE IF NOT EXISTS {table} (
            bucket_epoch INTEGER NOT NULL,
            project_id TEXT NOT NULL,
            database_key TEXT NOT NULL,
            endpoint_group TEXT NOT NULL,
            region TEXT NOT NULL,
            requests INTEGER NOT NULL DEFAULT 0,
            status_2xx INTEGER NOT NULL DEFAULT 0,
            status_4xx INTEGER NOT NULL DEFAULT 0,
            status_5xx INTEGER NOT NULL DEFAULT 0,
            bytes_in INTEGER NOT NULL DEFAULT 0,
            bytes_out INTEGER NOT NULL DEFAULT 0,
            latency_sum_us INTEGER NOT NULL DEFAULT 0{histogram},
            max_latency_us INTEGER NOT NULL DEFAULT 0,
            client_closed INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (bucket_epoch, project_id, database_key, endpoint_group, region)
        ) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS ix_{table}_project ON {table} (project_id, bucket_epoch);
        """;
}

