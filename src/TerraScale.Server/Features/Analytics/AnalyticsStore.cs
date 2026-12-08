using System.Text;
using Microsoft.Data.Sqlite;
using TerraScale.Server.Features.Billing;

namespace TerraScale.Server.Features.Analytics;

public sealed partial class AnalyticsStore(
    AnalyticsConfig config,
    MetricsAggregator aggregator,
    StorageMeter storageMeter,
    TimeProvider timeProvider) : IAsyncDisposable
{
    private static readonly string HistogramColumns = BuildHistogramColumns(string.Empty);

    private static readonly string HistogramParameters = BuildHistogramColumns("@");

    public const int PruneBatchRows = 5_000;

    public const int MaxPruneBatches = 200;

    private readonly SemaphoreSlim _gate = new(1, 1);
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

    public async ValueTask<AnalyticsFlushOutcome> FlushAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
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
            if (_connection is { } conn)
            {
                _connection = null;
                await conn.DisposeAsync();
            }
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
                await using var minute = CreateUpsert(conn, tx, AnalyticsWindow.MinuteTable);
                await using var hour = CreateUpsert(conn, tx, AnalyticsWindow.HourTable);
                for (var i = 0; i < deltas.Count; i++)
                {
                    var delta = deltas[i];
                    Bind(minute, delta.Key, delta.Totals);
                    await minute.ExecuteNonQueryAsync(ct);
                    Bind(hour, delta.Key with { MinuteEpoch = AnalyticsWindow.Floor(delta.Key.MinuteEpoch, 3600) }, delta.Totals);
                    await hour.ExecuteNonQueryAsync(ct);
                }

                await MarkDirtyAsync(conn, tx, deltas, ct);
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

    private static SqliteCommand CreateUpsert(SqliteConnection conn, SqliteTransaction tx, string table)
    {
        var command = conn.CreateCommand();
        command.Transaction = tx;
        var updates = new StringBuilder();
        foreach (var column in ValueColumns())
        {
            updates.Append(updates.Length == 0 ? string.Empty : ", ").Append(column).Append(" = ").Append(column).Append(" + excluded.").Append(column);
        }

        command.CommandText =
            $"""
            INSERT INTO {table} (bucket_epoch, project_id, database_key, endpoint_group, region,
                requests, status_2xx, status_4xx, status_5xx, bytes_in, bytes_out, latency_sum_us, {HistogramColumns}, max_latency_us)
            VALUES (@bucket, @project, @database, @group, @region,
                @requests, @status_2xx, @status_4xx, @status_5xx, @bytes_in, @bytes_out, @latency_sum_us, {HistogramParameters}, @max_latency_us)
            ON CONFLICT(bucket_epoch, project_id, database_key, endpoint_group, region) DO UPDATE SET {updates},
                max_latency_us = MAX(max_latency_us, excluded.max_latency_us);
            """;
        foreach (var name in (string[])["@bucket", "@project", "@database", "@group", "@region"])
        {
            command.Parameters.Add(new SqliteParameter(name, null));
        }

        foreach (var column in ValueColumns())
        {
            command.Parameters.Add(new SqliteParameter("@" + column, 0L));
        }

        command.Parameters.Add(new SqliteParameter("@max_latency_us", 0L));
        return command;
    }

    private static void Bind(SqliteCommand command, MetricBucketKey key, MetricTotals totals)
    {
        var p = command.Parameters;
        p["@bucket"].Value = key.MinuteEpoch;
        p["@project"].Value = key.ProjectId;
        p["@database"].Value = key.Database;
        p["@group"].Value = key.EndpointGroup;
        p["@region"].Value = key.Region;
        p["@requests"].Value = totals.Requests;
        p["@status_2xx"].Value = totals.Status2xx;
        p["@status_4xx"].Value = totals.Status4xx;
        p["@status_5xx"].Value = totals.Status5xx;
        p["@bytes_in"].Value = totals.BytesIn;
        p["@bytes_out"].Value = totals.BytesOut;
        p["@latency_sum_us"].Value = totals.LatencySumUs;
        p["@max_latency_us"].Value = totals.MaxLatencyUs;
        for (var i = 0; i < MetricTotals.HistogramBuckets; i++)
        {
            p["@hist_b" + i.ToString(System.Globalization.CultureInfo.InvariantCulture)].Value = totals.Histogram[i];
        }
    }

    private static IEnumerable<string> ValueColumns()
    {
        yield return "requests";
        yield return "status_2xx";
        yield return "status_4xx";
        yield return "status_5xx";
        yield return "bytes_in";
        yield return "bytes_out";
        yield return "latency_sum_us";
        for (var i = 0; i < MetricTotals.HistogramBuckets; i++)
        {
            yield return "hist_b" + i.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }

    private static string BuildHistogramColumns(string prefix)
    {
        var builder = new StringBuilder();
        for (var i = 0; i < MetricTotals.HistogramBuckets; i++)
        {
            builder.Append(i == 0 ? string.Empty : ", ").Append(prefix).Append("hist_b").Append(i.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        return builder.ToString();
    }

    private static AnalyticsFlushed Summarize(IReadOnlyList<MetricDelta> deltas, IReadOnlyList<BillableDelta> billable)
    {
        var perProject = new Dictionary<string, long>(StringComparer.Ordinal);
        long requests = 0;
        for (var i = 0; i < deltas.Count; i++)
        {
            requests += deltas[i].Totals.Requests;
            perProject.TryAdd(deltas[i].Key.ProjectId, 0);
        }

        for (var i = 0; i < billable.Count; i++)
        {
            perProject[billable[i].ProjectId] = perProject.GetValueOrDefault(billable[i].ProjectId) + billable[i].Requests;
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
            var startedAt = timeProvider.GetUtcNow();
            await EnsureDirtyTableAsync(
                conn,
                AnalyticsWindow.Floor((startedAt - AnalyticsConfig.ClusterHourRetention).ToUnixTimeSeconds(), HourStep),
                AnalyticsWindow.Floor((startedAt - AnalyticsConfig.ClusterDayRetention).ToUnixTimeSeconds(), DayStep),
                cancellationToken);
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
            {RollupTableSql(AnalyticsWindow.MinuteTable, histogram.ToString())}
            {RollupTableSql(AnalyticsWindow.HourTable, histogram.ToString())}
            DROP TABLE IF EXISTS storage_snapshots;
            CREATE TABLE IF NOT EXISTS pending_billing (
                project_id TEXT NOT NULL,
                period TEXT NOT NULL,
                requests INTEGER NOT NULL DEFAULT 0,
                attempts INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (project_id, period)
            ) WITHOUT ROWID;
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
            PRIMARY KEY (bucket_epoch, project_id, database_key, endpoint_group, region)
        ) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS ix_{table}_project ON {table} (project_id, bucket_epoch);
        """;
}

