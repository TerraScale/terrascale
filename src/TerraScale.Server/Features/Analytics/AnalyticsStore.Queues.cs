using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Server.Features.Queues;

namespace TerraScale.Server.Features.Analytics;

public sealed partial class AnalyticsStore
{
    public const string QueueMinuteTable = "queue_metrics_1m";

    public const string QueueHourTable = "queue_metrics_1h";

    public const string QueueLatestTable = "queue_latest";

    private static readonly string[] QueueSumColumns =
    [
        "sent", "received", "acknowledged", "retried", "leases_expired", "dead_lettered", "replayed", "purged", "bytes_sent",
        .. Enumerable.Range(0, QueueHistogram.Buckets).Select(static i => string.Create(CultureInfo.InvariantCulture, $"wait_b{i}")),
        .. Enumerable.Range(0, QueueHistogram.Buckets).Select(static i => string.Create(CultureInfo.InvariantCulture, $"proc_b{i}")),
    ];

    private static readonly string QueueMinuteUpsert = BuildQueueUpsertSql(QueueMinuteTable);

    private static readonly string QueueHourUpsert = BuildQueueUpsertSql(QueueHourTable);

    private const string QueueLatestUpsert =
        """
        INSERT INTO queue_latest (project_id, database_key, queue_name, region, ready, delayed, in_flight, dead, oldest_ready_age_ms, last_received_at_ms, observed_at_ms, expired_leases, oldest_expired_lease_at_ms, max_attempts, visibility_seconds, alive_at_ms, deleted_at_ms)
        VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
        ON CONFLICT(project_id, database_key, queue_name, region) DO UPDATE SET
            ready = CASE WHEN ? = 1 AND excluded.observed_at_ms >= observed_at_ms THEN excluded.ready ELSE ready END,
            delayed = CASE WHEN ? = 1 AND excluded.observed_at_ms >= observed_at_ms THEN excluded.delayed ELSE delayed END,
            in_flight = CASE WHEN ? = 1 AND excluded.observed_at_ms >= observed_at_ms THEN excluded.in_flight ELSE in_flight END,
            dead = CASE WHEN ? = 1 AND excluded.observed_at_ms >= observed_at_ms THEN excluded.dead ELSE dead END,
            oldest_ready_age_ms = CASE WHEN ? = 1 AND excluded.observed_at_ms >= observed_at_ms THEN excluded.oldest_ready_age_ms ELSE oldest_ready_age_ms END,
            expired_leases = CASE WHEN ? = 1 AND excluded.observed_at_ms >= observed_at_ms THEN excluded.expired_leases ELSE expired_leases END,
            oldest_expired_lease_at_ms = CASE WHEN ? = 1 AND excluded.observed_at_ms >= observed_at_ms THEN excluded.oldest_expired_lease_at_ms ELSE oldest_expired_lease_at_ms END,
            max_attempts = CASE WHEN ? = 1 AND excluded.observed_at_ms >= observed_at_ms THEN excluded.max_attempts ELSE max_attempts END,
            visibility_seconds = CASE WHEN ? = 1 AND excluded.observed_at_ms >= observed_at_ms THEN excluded.visibility_seconds ELSE visibility_seconds END,
            last_received_at_ms = CASE
                WHEN excluded.deleted_at_ms > 0 AND excluded.deleted_at_ms >= deleted_at_ms AND excluded.deleted_at_ms >= MAX(alive_at_ms, excluded.alive_at_ms) THEN -1
                WHEN excluded.last_received_at_ms >= 0 AND (last_received_at_ms < 0 OR excluded.last_received_at_ms > last_received_at_ms) THEN excluded.last_received_at_ms
                ELSE last_received_at_ms
            END,
            alive_at_ms = MAX(alive_at_ms, excluded.alive_at_ms),
            deleted_at_ms = MAX(deleted_at_ms, excluded.deleted_at_ms),
            observed_at_ms = CASE WHEN ? = 1 THEN MAX(observed_at_ms, excluded.observed_at_ms) ELSE observed_at_ms END;
        """;

    private QueueMetricsRecorder? _queueRecorder;

    public void AttachQueueRecorder(QueueMetricsRecorder recorder) => _queueRecorder = recorder;

    private static string QueueMetricsSchemaSql()
    {
        var hist = new StringBuilder();
        for (var i = 0; i < QueueHistogram.Buckets; i++)
        {
            hist.Append(", wait_b").Append(i.ToString(CultureInfo.InvariantCulture)).Append(" INTEGER NOT NULL DEFAULT 0");
        }

        for (var i = 0; i < QueueHistogram.Buckets; i++)
        {
            hist.Append(", proc_b").Append(i.ToString(CultureInfo.InvariantCulture)).Append(" INTEGER NOT NULL DEFAULT 0");
        }

        var histSql = hist.ToString();
        return $"""
            {QueueRollupTableSql(QueueMinuteTable, histSql)}
            {QueueRollupTableSql(QueueHourTable, histSql)}
            CREATE TABLE IF NOT EXISTS {QueueLatestTable} (
                project_id TEXT NOT NULL,
                database_key TEXT NOT NULL,
                queue_name TEXT NOT NULL,
                region TEXT NOT NULL,
                ready INTEGER NOT NULL DEFAULT 0,
                delayed INTEGER NOT NULL DEFAULT 0,
                in_flight INTEGER NOT NULL DEFAULT 0,
                dead INTEGER NOT NULL DEFAULT 0,
                oldest_ready_age_ms INTEGER NOT NULL DEFAULT -1,
                last_received_at_ms INTEGER NOT NULL DEFAULT -1,
                observed_at_ms INTEGER NOT NULL DEFAULT 0,
                expired_leases INTEGER NOT NULL DEFAULT 0,
                oldest_expired_lease_at_ms INTEGER NOT NULL DEFAULT -1,
                max_attempts INTEGER NOT NULL DEFAULT 0,
                visibility_seconds INTEGER NOT NULL DEFAULT 0,
                alive_at_ms INTEGER NOT NULL DEFAULT 0,
                deleted_at_ms INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (project_id, database_key, queue_name, region)
            ) WITHOUT ROWID;
            """;
    }

    private static string QueueRollupTableSql(string table, string histSql) =>
        $"""
        CREATE TABLE IF NOT EXISTS {table} (
            bucket_epoch INTEGER NOT NULL,
            project_id TEXT NOT NULL,
            database_key TEXT NOT NULL,
            queue_name TEXT NOT NULL,
            region TEXT NOT NULL,
            sent INTEGER NOT NULL DEFAULT 0,
            received INTEGER NOT NULL DEFAULT 0,
            acknowledged INTEGER NOT NULL DEFAULT 0,
            retried INTEGER NOT NULL DEFAULT 0,
            leases_expired INTEGER NOT NULL DEFAULT 0,
            dead_lettered INTEGER NOT NULL DEFAULT 0,
            replayed INTEGER NOT NULL DEFAULT 0,
            purged INTEGER NOT NULL DEFAULT 0,
            bytes_sent INTEGER NOT NULL DEFAULT 0,
            wait_max_ms INTEGER NOT NULL DEFAULT 0,
            proc_max_ms INTEGER NOT NULL DEFAULT 0{histSql},
            has_gauge INTEGER NOT NULL DEFAULT 0,
            ready INTEGER NOT NULL DEFAULT 0,
            delayed INTEGER NOT NULL DEFAULT 0,
            in_flight INTEGER NOT NULL DEFAULT 0,
            dead INTEGER NOT NULL DEFAULT 0,
            oldest_ready_age_ms INTEGER NOT NULL DEFAULT -1,
            last_received_at_ms INTEGER NOT NULL DEFAULT -1,
            observed_at_ms INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (bucket_epoch, project_id, database_key, queue_name, region)
        ) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS ix_{table}_project ON {table} (project_id, bucket_epoch);
        """;

    private static string BuildQueueUpsertSql(string table)
    {
        var allCols = new List<string>(QueueSumColumns.Length + 10);
        allCols.AddRange(QueueSumColumns);
        allCols.Add("wait_max_ms");
        allCols.Add("proc_max_ms");
        allCols.Add("has_gauge");
        allCols.Add("ready");
        allCols.Add("delayed");
        allCols.Add("in_flight");
        allCols.Add("dead");
        allCols.Add("oldest_ready_age_ms");
        allCols.Add("last_received_at_ms");
        allCols.Add("observed_at_ms");

        var updates = string.Join(", ", QueueSumColumns.Select(static c => $"{c} = {c} + excluded.{c}"));
        return $"""
            INSERT INTO {table} (bucket_epoch, project_id, database_key, queue_name, region, {string.Join(", ", allCols)})
            VALUES (?, ?, ?, ?, ?, {string.Join(", ", Enumerable.Repeat("?", allCols.Count))})
            ON CONFLICT(bucket_epoch, project_id, database_key, queue_name, region) DO UPDATE SET
                {updates},
                wait_max_ms = MAX(wait_max_ms, excluded.wait_max_ms),
                proc_max_ms = MAX(proc_max_ms, excluded.proc_max_ms),
                has_gauge = MAX(has_gauge, excluded.has_gauge),
                ready = CASE WHEN excluded.has_gauge = 1 AND excluded.observed_at_ms >= observed_at_ms THEN excluded.ready ELSE ready END,
                delayed = CASE WHEN excluded.has_gauge = 1 AND excluded.observed_at_ms >= observed_at_ms THEN excluded.delayed ELSE delayed END,
                in_flight = CASE WHEN excluded.has_gauge = 1 AND excluded.observed_at_ms >= observed_at_ms THEN excluded.in_flight ELSE in_flight END,
                dead = CASE WHEN excluded.has_gauge = 1 AND excluded.observed_at_ms >= observed_at_ms THEN excluded.dead ELSE dead END,
                oldest_ready_age_ms = CASE WHEN excluded.has_gauge = 1 AND excluded.observed_at_ms >= observed_at_ms THEN excluded.oldest_ready_age_ms ELSE oldest_ready_age_ms END,
                last_received_at_ms = CASE WHEN excluded.last_received_at_ms >= 0 AND (last_received_at_ms < 0 OR excluded.last_received_at_ms > last_received_at_ms) THEN excluded.last_received_at_ms ELSE last_received_at_ms END,
                observed_at_ms = MAX(observed_at_ms, excluded.observed_at_ms);
            """;
    }

    public async ValueTask<AnalyticsFlushOutcome> FlushQueuesAsync(CancellationToken cancellationToken)
    {
        if (_queueRecorder is not { } recorder)
        {
            return new AnalyticsFlushed(0, 0, new Dictionary<string, long>(StringComparer.Ordinal));
        }

        await _gate.WaitAsync(cancellationToken);
        Interlocked.Increment(ref _flushSequence);
        try
        {
            var deltas = recorder.Drain();
            if (deltas.Count == 0)
            {
                return new AnalyticsFlushed(0, 0, new Dictionary<string, long>(StringComparer.Ordinal));
            }

            var committed = false;
            AnalyticsStorageFailure? failure;
            try
            {
                (failure, committed) = await WriteQueueDeltasAsync(deltas, cancellationToken);
            }
            catch
            {
                if (!committed)
                {
                    recorder.Restore(deltas);
                }
                throw;
            }

            if (failure is { } writeFailure)
            {
                if (!committed)
                {
                    recorder.Restore(deltas);
                }
                return writeFailure;
            }

            return new AnalyticsFlushed(deltas.Count, 0, new Dictionary<string, long>(StringComparer.Ordinal));
        }
        finally
        {
            Interlocked.Increment(ref _flushSequence);
            _gate.Release();
        }
    }

    private async ValueTask<(AnalyticsStorageFailure? Failure, bool Committed)> WriteQueueDeltasAsync(
        IReadOnlyList<QueueBucketDelta> deltas,
        CancellationToken cancellationToken)
    {
        var committed = false;
        var outcome = await ExecuteAsync<AnalyticsFlushOutcome>(
            async (conn, ct) =>
            {
                await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);
                var db = conn.Handle!;
                using var minuteStmt = Prepare(db, QueueMinuteUpsert);
                using var hourStmt = Prepare(db, QueueHourUpsert);
                using var latestStmt = Prepare(db, QueueLatestUpsert);
                for (var i = 0; i < deltas.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var delta = deltas[i];
                    var isDbTombstone = string.Equals(delta.Key.Queue, QueueMetricsRecorder.DatabaseTombstoneQueue, StringComparison.Ordinal);
                    if (!isDbTombstone)
                    {
                        UpsertQueueBucket(db, minuteStmt, delta.Key.BucketEpoch, delta);
                        UpsertQueueBucket(db, hourStmt, AnalyticsWindow.Floor(delta.Key.BucketEpoch, HourStep), delta);
                    }
                    if (delta.Values.HasGauge || delta.Values.AliveAtMs > 0 || delta.Values.DeletedAtMs > 0)
                    {
                        UpsertQueueLatest(db, latestStmt, delta);
                    }
                }

                await tx.CommitAsync(ct);
                committed = true;
                return new AnalyticsFlushed(deltas.Count, 0, new Dictionary<string, long>(StringComparer.Ordinal));
            },
            static failure => failure,
            cancellationToken);
        return outcome switch
        {
            AnalyticsFlushed => (null, committed),
            AnalyticsStorageFailure failure => (failure, committed),
        };
    }

    private static void UpsertQueueBucket(sqlite3 db, sqlite3_stmt stmt, long bucket, in QueueBucketDelta delta)
    {
        var v = delta.Values;
        var p = 1;
        Check(raw.sqlite3_bind_int64(stmt, p++, bucket), db);
        Check(raw.sqlite3_bind_text(stmt, p++, delta.Key.ProjectId), db);
        Check(raw.sqlite3_bind_text(stmt, p++, delta.Key.Database), db);
        Check(raw.sqlite3_bind_text(stmt, p++, delta.Key.Queue), db);
        Check(raw.sqlite3_bind_text(stmt, p++, delta.Key.Region), db);
        Check(raw.sqlite3_bind_int64(stmt, p++, v.Sent), db);
        Check(raw.sqlite3_bind_int64(stmt, p++, v.Received), db);
        Check(raw.sqlite3_bind_int64(stmt, p++, v.Acknowledged), db);
        Check(raw.sqlite3_bind_int64(stmt, p++, v.Retried), db);
        Check(raw.sqlite3_bind_int64(stmt, p++, v.LeasesExpired), db);
        Check(raw.sqlite3_bind_int64(stmt, p++, v.DeadLettered), db);
        Check(raw.sqlite3_bind_int64(stmt, p++, v.Replayed), db);
        Check(raw.sqlite3_bind_int64(stmt, p++, v.Purged), db);
        Check(raw.sqlite3_bind_int64(stmt, p++, v.BytesSent), db);
        for (var i = 0; i < QueueHistogram.Buckets; i++)
        {
            Check(raw.sqlite3_bind_int64(stmt, p++, v.WaitHist[i]), db);
        }

        for (var i = 0; i < QueueHistogram.Buckets; i++)
        {
            Check(raw.sqlite3_bind_int64(stmt, p++, v.ProcessHist[i]), db);
        }

        Check(raw.sqlite3_bind_int64(stmt, p++, v.WaitMaxMs), db);
        Check(raw.sqlite3_bind_int64(stmt, p++, v.ProcessMaxMs), db);
        Check(raw.sqlite3_bind_int64(stmt, p++, v.HasGauge ? 1 : 0), db);
        Check(raw.sqlite3_bind_int64(stmt, p++, v.Ready), db);
        Check(raw.sqlite3_bind_int64(stmt, p++, v.Delayed), db);
        Check(raw.sqlite3_bind_int64(stmt, p++, v.InFlight), db);
        Check(raw.sqlite3_bind_int64(stmt, p++, v.Dead), db);
        Check(raw.sqlite3_bind_int64(stmt, p++, v.OldestReadyAgeMs ?? -1), db);
        Check(raw.sqlite3_bind_int64(stmt, p++, v.LastReceivedAtMs ?? -1), db);
        Check(raw.sqlite3_bind_int64(stmt, p++, v.ObservedAtMs), db);
        var rc = raw.sqlite3_step(stmt);
        if (rc != raw.SQLITE_DONE)
        {
            SqliteException.ThrowExceptionForRC(rc, db);
        }

        Check(raw.sqlite3_reset(stmt), db);
    }

    private static void UpsertQueueLatest(sqlite3 db, sqlite3_stmt stmt, in QueueBucketDelta delta)
    {
        var v = delta.Values;
        var hasGauge = v.HasGauge && v.ObservedAtMs > 0 ? 1L : 0L;
        Check(raw.sqlite3_bind_text(stmt, 1, delta.Key.ProjectId), db);
        Check(raw.sqlite3_bind_text(stmt, 2, delta.Key.Database), db);
        Check(raw.sqlite3_bind_text(stmt, 3, delta.Key.Queue), db);
        Check(raw.sqlite3_bind_text(stmt, 4, delta.Key.Region), db);
        Check(raw.sqlite3_bind_int64(stmt, 5, v.Ready), db);
        Check(raw.sqlite3_bind_int64(stmt, 6, v.Delayed), db);
        Check(raw.sqlite3_bind_int64(stmt, 7, v.InFlight), db);
        Check(raw.sqlite3_bind_int64(stmt, 8, v.Dead), db);
        Check(raw.sqlite3_bind_int64(stmt, 9, v.OldestReadyAgeMs ?? -1), db);
        Check(raw.sqlite3_bind_int64(stmt, 10, v.LastReceivedAtMs ?? -1), db);
        Check(raw.sqlite3_bind_int64(stmt, 11, hasGauge == 1 ? v.ObservedAtMs : 0), db);
        Check(raw.sqlite3_bind_int64(stmt, 12, v.ExpiredLeases), db);
        Check(raw.sqlite3_bind_int64(stmt, 13, v.OldestExpiredLeaseAtMs ?? -1), db);
        Check(raw.sqlite3_bind_int64(stmt, 14, v.MaxAttempts), db);
        Check(raw.sqlite3_bind_int64(stmt, 15, v.VisibilitySeconds), db);
        Check(raw.sqlite3_bind_int64(stmt, 16, v.AliveAtMs), db);
        Check(raw.sqlite3_bind_int64(stmt, 17, v.DeletedAtMs), db);
        for (var i = 18; i <= 27; i++)
        {
            Check(raw.sqlite3_bind_int64(stmt, i, hasGauge), db);
        }
        var rc = raw.sqlite3_step(stmt);
        if (rc != raw.SQLITE_DONE)
        {
            SqliteException.ThrowExceptionForRC(rc, db);
        }

        Check(raw.sqlite3_reset(stmt), db);
    }

    private async ValueTask<int> PruneQueueTablesAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var removed = 0;
        foreach (var (table, cutoff) in (ValueTuple<string, long>[])[
            (QueueMinuteTable, (now - config.MinuteRetention).ToUnixTimeSeconds()),
            (QueueHourTable, (now - config.HourRetention).ToUnixTimeSeconds())])
        {
            for (var batch = 0; batch < MaxPruneBatches; batch++)
            {
                await _gate.WaitAsync(cancellationToken);
                int count;
                try
                {
                    count = await ExecuteAsync(
                        async (conn, ct) =>
                        {
                            await using var command = conn.CreateCommand();
                            command.CommandText =
                                $"""
                                DELETE FROM {table} WHERE (bucket_epoch, project_id, database_key, queue_name, region) IN (
                                    SELECT bucket_epoch, project_id, database_key, queue_name, region FROM {table}
                                    WHERE bucket_epoch < @cutoff LIMIT {PruneBatchRows});
                                """;
                            command.Parameters.AddWithValue("@cutoff", cutoff);
                            return await command.ExecuteNonQueryAsync(ct);
                        },
                        static _ => 0,
                        cancellationToken);
                }
                finally
                {
                    _gate.Release();
                }

                removed += count;
                if (count < PruneBatchRows)
                {
                    break;
                }
            }
        }

        var latestCutoffMs = (now - config.HourRetention).ToUnixTimeMilliseconds();
        await _gate.WaitAsync(cancellationToken);
        try
        {
            removed += await ExecuteAsync(
                async (conn, ct) =>
                {
                    await using var command = conn.CreateCommand();
                    command.CommandText = $"DELETE FROM {QueueLatestTable} WHERE observed_at_ms < @cutoff AND alive_at_ms < @cutoff AND deleted_at_ms < @cutoff;";
                    command.Parameters.AddWithValue("@cutoff", latestCutoffMs);
                    return await command.ExecuteNonQueryAsync(ct);
                },
                static _ => 0,
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }

        return removed;
    }

    public async ValueTask<QueueLocalReadOutcome> ReadLocalQueueMetricsAsync(
        string projectId,
        string table,
        long fromEpoch,
        long toEpoch,
        string? database,
        string? queue,
        bool includeStates,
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
                    return new AnalyticsStorageFailure("Analytics store is unavailable.");
                }

                Volatile.Write(ref _schemaReady, 1);
            }
            finally
            {
                _gate.Release();
            }
        }

        await _readerSlots.WaitAsync(cancellationToken);
        RollupReader? reader = null;
        try
        {
            if (!_readers.TryTake(out reader))
            {
                reader = new RollupReader(new SqliteConnectionStringBuilder
                {
                    DataSource = config.DatabasePath,
                    Mode = SqliteOpenMode.ReadOnly,
                    Pooling = false,
                }.ToString());
                await reader.Connection.OpenAsync(cancellationToken);
            }

            var result = await ReadQueueConsistentAsync(reader, projectId, table, fromEpoch, toEpoch, database, queue, includeStates, cancellationToken);
            _readers.Add(reader);
            reader = null;
            return result;
        }
        catch (SqliteException ex)
        {
            return new AnalyticsStorageFailure($"Queue analytics read error {ex.SqliteErrorCode}: {ex.Message}");
        }
        catch (IOException ex)
        {
            return new AnalyticsStorageFailure($"Queue analytics read I/O error: {ex.Message}");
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

    private async ValueTask<QueueLocalReadOutcome> ReadQueueConsistentAsync(
        RollupReader reader,
        string projectId,
        string table,
        long fromEpoch,
        long toEpoch,
        string? database,
        string? queue,
        bool includeStates,
        CancellationToken cancellationToken)
    {
        var sequence = Volatile.Read(ref _flushSequence);
        if ((sequence & 1) == 0)
        {
            var data = await ReadQueueDataAsync(reader, projectId, table, fromEpoch, toEpoch, database, queue, includeStates, cancellationToken);
            if (Volatile.Read(ref _flushSequence) == sequence)
            {
                return data;
            }
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await ReadQueueDataAsync(reader, projectId, table, fromEpoch, toEpoch, database, queue, includeStates, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async ValueTask<QueueLocalRead> ReadQueueDataAsync(
        RollupReader source,
        string projectId,
        string table,
        long fromEpoch,
        long toEpoch,
        string? database,
        string? queue,
        bool includeStates,
        CancellationToken cancellationToken)
    {
        var safeTable = string.Equals(table, QueueHourTable, StringComparison.Ordinal) ? QueueHourTable : QueueMinuteTable;
        var rows = new Dictionary<(long Bucket, string Database, string Queue), QueueBucketValues>();
        await using (var cmd = source.Connection.CreateCommand())
        {
            var sql = new StringBuilder(512);
            sql.Append("SELECT bucket_epoch, database_key, queue_name, ");
            sql.Append(string.Join(", ", QueueSumColumns));
            sql.Append(", wait_max_ms, proc_max_ms, has_gauge, ready, delayed, in_flight, dead, oldest_ready_age_ms, last_received_at_ms, observed_at_ms FROM ");
            sql.Append(safeTable);
            sql.Append(" WHERE project_id = @project AND bucket_epoch >= @from AND bucket_epoch < @to");
            cmd.Parameters.AddWithValue("@project", projectId);
            cmd.Parameters.AddWithValue("@from", fromEpoch);
            cmd.Parameters.AddWithValue("@to", toEpoch);
            if (database is not null)
            {
                sql.Append(" AND database_key = @database");
                cmd.Parameters.AddWithValue("@database", database);
            }

            if (queue is not null)
            {
                sql.Append(" AND queue_name = @queue");
                cmd.Parameters.AddWithValue("@queue", queue);
            }

            cmd.CommandText = sql.ToString();
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var bucket = reader.GetInt64(0);
                var dbName = reader.GetString(1);
                var queueName = reader.GetString(2);
                var values = ReadQueueBucketRow(reader, 3);
                var key = (bucket, dbName, queueName);
                if (rows.TryGetValue(key, out var existing))
                {
                    existing.Add(values);
                }
                else
                {
                    rows[key] = values;
                }
            }
        }

        if (_queueRecorder is { } recorder)
        {
            foreach (var delta in recorder.SnapshotLive(projectId, database, queue, fromEpoch, toEpoch))
            {
                var key = (delta.Key.BucketEpoch, delta.Key.Database, delta.Key.Queue);
                if (string.Equals(safeTable, QueueHourTable, StringComparison.Ordinal))
                {
                    key = (AnalyticsWindow.Floor(delta.Key.BucketEpoch, HourStep), delta.Key.Database, delta.Key.Queue);
                }

                if (rows.TryGetValue(key, out var existing))
                {
                    existing.Add(delta.Values);
                }
                else
                {
                    rows[key] = delta.Values;
                }
            }
        }

        var states = new Dictionary<(string Database, string Queue), QueueGaugeState>();
        if (includeStates)
        {
            await using var stateCmd = source.Connection.CreateCommand();
            var sql = new StringBuilder(256);
            sql.Append("SELECT database_key, queue_name, region, ready, delayed, in_flight, dead, oldest_ready_age_ms, last_received_at_ms, observed_at_ms, expired_leases, oldest_expired_lease_at_ms, max_attempts, visibility_seconds, alive_at_ms, deleted_at_ms FROM ");
            sql.Append(QueueLatestTable);
            sql.Append(" WHERE project_id = @project");
            stateCmd.Parameters.AddWithValue("@project", projectId);
            if (database is not null)
            {
                sql.Append(" AND database_key = @database");
                stateCmd.Parameters.AddWithValue("@database", database);
            }

            stateCmd.CommandText = sql.ToString();
            await using var reader = await stateCmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var dbName = reader.GetString(0);
                var queueName = reader.GetString(1);
                var oldest = reader.GetInt64(7);
                var lastRecv = reader.GetInt64(8);
                var expiredLeases = reader.GetInt64(10);
                var oldestExpired = reader.GetInt64(11);
                var maxAttempts = reader.GetInt32(12);
                var visibility = reader.GetInt32(13);
                var aliveAtMs = reader.GetInt64(14);
                var deletedAtMs = reader.GetInt64(15);
                var state = new QueueGaugeState(
                    projectId,
                    dbName,
                    queueName,
                    reader.GetString(2),
                    reader.GetInt64(3),
                    reader.GetInt64(4),
                    reader.GetInt64(5),
                    reader.GetInt64(6),
                    oldest >= 0 ? oldest : null,
                    lastRecv >= 0 ? lastRecv : null,
                    reader.GetInt64(9),
                    maxAttempts > 0 ? expiredLeases : null,
                    maxAttempts > 0 && oldestExpired >= 0 ? oldestExpired : null,
                    maxAttempts > 0 ? maxAttempts : null,
                    maxAttempts > 0 ? visibility : null,
                    aliveAtMs > 0 ? aliveAtMs : null,
                    deletedAtMs > 0 ? deletedAtMs : null);
                var key = (dbName, queueName);
                states[key] = states.TryGetValue(key, out var prev) ? QueueGaugeState.Merge(prev, state) : state;
            }

            if (_queueRecorder is { } liveRecorder)
            {
                foreach (var live in liveRecorder.SnapshotLiveGauges(projectId, database))
                {
                    var key = (live.Database, live.Queue);
                    states[key] = states.TryGetValue(key, out var prev) ? QueueGaugeState.Merge(prev, live) : live;
                }
            }
        }

        var bucketList = new List<QueueBucketDelta>(rows.Count);
        foreach (var (key, values) in rows)
        {
            bucketList.Add(new QueueBucketDelta(new QueueBucketKey(key.Bucket, projectId, key.Database, key.Queue, config.Region), values));
        }

        return new QueueLocalRead(bucketList, [.. states.Values]);
    }

    private static QueueBucketValues ReadQueueBucketRow(SqliteDataReader reader, int offset)
    {
        var stmt = reader.Handle!;
        var v = new QueueBucketValues
        {
            Sent = raw.sqlite3_column_int64(stmt, offset),
            Received = raw.sqlite3_column_int64(stmt, offset + 1),
            Acknowledged = raw.sqlite3_column_int64(stmt, offset + 2),
            Retried = raw.sqlite3_column_int64(stmt, offset + 3),
            LeasesExpired = raw.sqlite3_column_int64(stmt, offset + 4),
            DeadLettered = raw.sqlite3_column_int64(stmt, offset + 5),
            Replayed = raw.sqlite3_column_int64(stmt, offset + 6),
            Purged = raw.sqlite3_column_int64(stmt, offset + 7),
            BytesSent = raw.sqlite3_column_int64(stmt, offset + 8),
        };
        var p = offset + 9;
        for (var i = 0; i < QueueHistogram.Buckets; i++)
        {
            v.WaitHist[i] = raw.sqlite3_column_int64(stmt, p + i);
        }

        p += QueueHistogram.Buckets;
        for (var i = 0; i < QueueHistogram.Buckets; i++)
        {
            v.ProcessHist[i] = raw.sqlite3_column_int64(stmt, p + i);
        }

        p += QueueHistogram.Buckets;
        v.WaitMaxMs = raw.sqlite3_column_int64(stmt, p++);
        v.ProcessMaxMs = raw.sqlite3_column_int64(stmt, p++);
        v.HasGauge = raw.sqlite3_column_int64(stmt, p++) != 0;
        v.Ready = raw.sqlite3_column_int64(stmt, p++);
        v.Delayed = raw.sqlite3_column_int64(stmt, p++);
        v.InFlight = raw.sqlite3_column_int64(stmt, p++);
        v.Dead = raw.sqlite3_column_int64(stmt, p++);
        var oldest = raw.sqlite3_column_int64(stmt, p++);
        v.OldestReadyAgeMs = oldest >= 0 ? oldest : null;
        var lastRecv = raw.sqlite3_column_int64(stmt, p++);
        v.LastReceivedAtMs = lastRecv >= 0 ? lastRecv : null;
        v.ObservedAtMs = raw.sqlite3_column_int64(stmt, p);
        return v;
    }
}

public sealed record QueueLocalRead(IReadOnlyList<QueueBucketDelta> Buckets, IReadOnlyList<QueueGaugeState> States);

public readonly union QueueLocalReadOutcome(QueueLocalRead, AnalyticsStorageFailure);
