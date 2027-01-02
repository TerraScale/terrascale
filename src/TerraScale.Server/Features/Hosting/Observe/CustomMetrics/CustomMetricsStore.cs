using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Hosting;
using TerraScale.Server.Features.StorageMigration;

namespace TerraScale.Server.Features.Hosting.Observe.CustomMetrics;

internal sealed class CustomMetricsStore(
    CustomMetricsConfig config,
    CustomMetricsAggregator aggregator,
    TimeProvider timeProvider) : IAsyncDisposable
{
    public const int PruneBatchRows = 5_000;
    public const int MaxPruneBatches = 200;
    public const int MaxReaders = 4;

    private static readonly string MinuteSelect = SelectRowSql(CustomMetricsWindow.MinuteTable);
    private static readonly string HourSelect = SelectRowSql(CustomMetricsWindow.HourTable);
    private static readonly string MinuteUpsert = UpsertSql(CustomMetricsWindow.MinuteTable);
    private static readonly string HourUpsert = UpsertSql(CustomMetricsWindow.HourTable);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _readerSlots = new(MaxReaders, MaxReaders);
    private readonly ConcurrentBag<SqliteConnection> _readers = [];
    private SqliteConnection? _connection;
    private long _flushSequence;
    private int _schemaReady;
    private int _disposed;
    private bool _autoVacuumChecked;

    public string DatabasePath => config.DatabasePath;

    public async ValueTask<CustomMetricsFlushOutcome> FlushAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        Interlocked.Increment(ref _flushSequence);
        try
        {
            var deltas = aggregator.DrainDeltas();
            if (deltas.Count == 0)
            {
                return new CustomMetricsFlushed(0, 0);
            }

            CustomMetricsStorageFailure? failure;
            try
            {
                failure = await WriteDeltasAsync(deltas, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                aggregator.Restore(deltas);
                throw;
            }

            if (failure is { } writeFailure)
            {
                aggregator.Restore(deltas);
                return writeFailure;
            }

            long samples = 0;
            for (var i = 0; i < deltas.Count; i++)
            {
                samples += deltas[i].Totals.Samples;
            }

            return new CustomMetricsFlushed(deltas.Count, samples);
        }
        finally
        {
            Interlocked.Increment(ref _flushSequence);
            _gate.Release();
        }
    }

    public async ValueTask<CustomMetricsLocalOutcome> ReadLocalAsync(
        AppKey key,
        CustomMetricsWindow window,
        string? nameFilter,
        CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _schemaReady) == 0)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var ready = await ExecuteAsync(static (_, _) => Task.FromResult(true), static _ => false, cancellationToken).ConfigureAwait(false);
                if (!ready)
                {
                    return new CustomMetricsStorageFailure("App custom metrics store is unavailable.");
                }

                Volatile.Write(ref _schemaReady, 1);
            }
            finally
            {
                _gate.Release();
            }
        }

        await _readerSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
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
                await reader.OpenAsync(cancellationToken).ConfigureAwait(false);
            }

            var outcome = await ReadConsistentAsync(reader, key, window, nameFilter, cancellationToken).ConfigureAwait(false);
            _readers.Add(reader);
            reader = null;
            return outcome;
        }
        catch (SqliteException)
        {
            return new CustomMetricsStorageFailure("App custom metrics read failed.");
        }
        catch (IOException)
        {
            return new CustomMetricsStorageFailure("App custom metrics read I/O failed.");
        }
        finally
        {
            if (reader is not null)
            {
                await reader.DisposeAsync().ConfigureAwait(false);
            }

            _readerSlots.Release();
        }
    }

    public async ValueTask<CustomMetricsFlushOutcome> PruneAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var removed = 0;
        var cutoffs = (ValueTuple<string, long>[])
        [
            (CustomMetricsWindow.MinuteTable, (now - config.MinuteRetention).ToUnixTimeSeconds()),
            (CustomMetricsWindow.HourTable, (now - config.HourRetention).ToUnixTimeSeconds()),
        ];

        foreach (var (table, cutoff) in cutoffs)
        {
            for (var batch = 0; batch < MaxPruneBatches; batch++)
            {
                var step = await PruneBatchAsync(table, cutoff, cancellationToken).ConfigureAwait(false);
                if (step is CustomMetricsStorageFailure failure)
                {
                    return failure;
                }

                var count = step is CustomMetricsFlushed flushed ? flushed.Buckets : 0;
                removed += count;
                if (count < PruneBatchRows)
                {
                    break;
                }
            }
        }

        await MaintainAsync(vacuum: removed > 0, cancellationToken).ConfigureAwait(false);
        return new CustomMetricsFlushed(removed, 0);
    }

    public async ValueTask<CustomMetricsFlushOutcome> DeleteAppAsync(AppKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        aggregator.ClearApp(key);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ExecuteAsync<CustomMetricsFlushOutcome>(
                async (conn, ct) =>
                {
                    var removed = 0;
                    foreach (var table in (string[])[CustomMetricsWindow.MinuteTable, CustomMetricsWindow.HourTable])
                    {
                        await using var cmd = conn.CreateCommand();
                        cmd.CommandText = $"DELETE FROM {table} WHERE project_id = @project AND app_name = @app;";
                        cmd.Parameters.AddWithValue("@project", key.ProjectId);
                        cmd.Parameters.AddWithValue("@app", key.Name);
                        removed += await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    }

                    return new CustomMetricsFlushed(removed, 0);
                },
                static failure => failure,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask<CustomMetricsFlushOutcome> DeleteProjectAsync(string projectId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectId);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            aggregator.ClearProject(projectId);
            return await ExecuteAsync<CustomMetricsFlushOutcome>(
                async (conn, ct) =>
                {
                    var removed = 0;
                    foreach (var table in (string[])[CustomMetricsWindow.MinuteTable, CustomMetricsWindow.HourTable])
                    {
                        await using var cmd = conn.CreateCommand();
                        cmd.CommandText = $"DELETE FROM {table} WHERE project_id = @project;";
                        cmd.Parameters.AddWithValue("@project", projectId);
                        removed += await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    }

                    return new CustomMetricsFlushed(removed, 0);
                },
                static failure => failure,
                cancellationToken).ConfigureAwait(false);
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

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await ResetConnectionAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        while (_readers.TryTake(out var reader))
        {
            await reader.DisposeAsync().ConfigureAwait(false);
        }

        _readerSlots.Dispose();
        _gate.Dispose();
    }

    private async ValueTask<CustomMetricsLocalOutcome> ReadConsistentAsync(
        SqliteConnection reader,
        AppKey key,
        CustomMetricsWindow window,
        string? nameFilter,
        CancellationToken cancellationToken)
    {
        var sequence = Volatile.Read(ref _flushSequence);
        if ((sequence & 1) == 0)
        {
            var data = await ReadFromConnectionAsync(reader, key, window, nameFilter, cancellationToken).ConfigureAwait(false);
            if (Volatile.Read(ref _flushSequence) == sequence)
            {
                return data;
            }
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ReadFromConnectionAsync(reader, key, window, nameFilter, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async ValueTask<CustomMetricsLocalData> ReadFromConnectionAsync(
        SqliteConnection conn,
        AppKey key,
        CustomMetricsWindow window,
        string? nameFilter,
        CancellationToken cancellationToken)
    {
        var data = new CustomMetricsLocalData();
        await using var command = conn.CreateCommand();
        command.CommandText = nameFilter is null
            ? $"""
               SELECT bucket_epoch, metric_name, kind, tags_key, samples, sum_val, min_val, max_val, last_val, last_ts_ms, histogram
               FROM {window.Table}
               WHERE project_id = @project AND app_name = @app AND bucket_epoch >= @from AND bucket_epoch < @to;
               """
            : $"""
               SELECT bucket_epoch, metric_name, kind, tags_key, samples, sum_val, min_val, max_val, last_val, last_ts_ms, histogram
               FROM {window.Table}
               WHERE project_id = @project AND app_name = @app AND metric_name = @name AND bucket_epoch >= @from AND bucket_epoch < @to;
               """;
        command.Parameters.AddWithValue("@project", key.ProjectId);
        command.Parameters.AddWithValue("@app", key.Name);
        command.Parameters.AddWithValue("@from", window.StartEpoch);
        command.Parameters.AddWithValue("@to", window.EndEpoch);
        if (nameFilter is not null)
        {
            command.Parameters.AddWithValue("@name", nameFilter);
        }

        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            var stmt = reader.Handle!;
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var bucketEpoch = window.Floor(raw.sqlite3_column_int64(stmt, 0));
                var name = reader.GetString(1);
                var kind = (CustomMetricKind)reader.GetInt32(2);
                var tagsKey = reader.GetString(3);
                var totals = new CustomMetricTotals
                {
                    Samples = raw.sqlite3_column_int64(stmt, 4),
                    Sum = raw.sqlite3_column_double(stmt, 5),
                    Min = raw.sqlite3_column_double(stmt, 6),
                    Max = raw.sqlite3_column_double(stmt, 7),
                    Last = raw.sqlite3_column_double(stmt, 8),
                    LastTsMs = raw.sqlite3_column_int64(stmt, 9),
                };
                if (kind == CustomMetricKind.Distribution && !reader.IsDBNull(10))
                {
                    var blob = raw.sqlite3_column_blob(stmt, 10);
                    if (!blob.IsEmpty)
                    {
                        totals.Histogram = new long[CustomMetricHistogram.BucketCount];
                        CustomMetricHistogram.DecodeSparseInto(blob, totals.Histogram);
                    }
                }

                data.Add(new CustomMetricSeriesKey(name, kind, tagsKey), bucketEpoch, totals);
            }
        }

        var live = aggregator.SnapshotLiveDeltas(key, window.StartEpoch, window.EndEpoch, nameFilter);
        for (var i = 0; i < live.Count; i++)
        {
            var delta = live[i];
            data.Add(
                new CustomMetricSeriesKey(delta.Key.Name, delta.Key.Kind, delta.Key.TagsKey),
                window.Floor(delta.Key.MinuteEpoch),
                delta.Totals);
        }

        return data;
    }

    private async ValueTask<CustomMetricsStorageFailure?> WriteDeltasAsync(
        List<CustomMetricDelta> deltas,
        CancellationToken cancellationToken)
    {
        var outcome = await ExecuteAsync<CustomMetricsFlushOutcome>(
            async (conn, ct) =>
            {
                await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
                var db = conn.Handle!;
                using var selMin = Prepare(db, MinuteSelect);
                using var selHour = Prepare(db, HourSelect);
                using var upMin = Prepare(db, MinuteUpsert);
                using var upHour = Prepare(db, HourUpsert);
                var mergedHist = new long[CustomMetricHistogram.BucketCount];

                for (var i = 0; i < deltas.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var delta = deltas[i];
                    UpsertBucket(db, selMin, upMin, delta.Key.MinuteEpoch, delta, mergedHist);
                    var hourEpoch = CustomMetricsWindow.Floor(delta.Key.MinuteEpoch, CustomMetricsWindow.HourStep);
                    UpsertBucket(db, selHour, upHour, hourEpoch, delta, mergedHist);
                }

                await tx.CommitAsync(ct).ConfigureAwait(false);
                return new CustomMetricsFlushed(deltas.Count, 0);
            },
            static failure => failure,
            cancellationToken).ConfigureAwait(false);

        return outcome switch
        {
            CustomMetricsFlushed => null,
            CustomMetricsStorageFailure failure => failure,
        };
    }

    private static void UpsertBucket(
        sqlite3 db,
        sqlite3_stmt selectStmt,
        sqlite3_stmt upsertStmt,
        long bucketEpoch,
        in CustomMetricDelta delta,
        long[] mergedBuffer)
    {
        var incoming = delta.Totals;
        var samples = incoming.Samples;
        var sum = incoming.Sum;
        var min = incoming.Min;
        var max = incoming.Max;
        var last = incoming.Last;
        var lastTs = incoming.LastTsMs;
        byte[] blob;

        Check(raw.sqlite3_bind_int64(selectStmt, 1, bucketEpoch), db);
        Check(raw.sqlite3_bind_text(selectStmt, 2, delta.Key.ProjectId), db);
        Check(raw.sqlite3_bind_text(selectStmt, 3, delta.Key.App), db);
        Check(raw.sqlite3_bind_text(selectStmt, 4, delta.Key.Name), db);
        Check(raw.sqlite3_bind_int(selectStmt, 5, (int)delta.Key.Kind), db);
        Check(raw.sqlite3_bind_text(selectStmt, 6, delta.Key.TagsKey), db);

        var rc = raw.sqlite3_step(selectStmt);
        if (rc == raw.SQLITE_ROW)
        {
            var oldSamples = raw.sqlite3_column_int64(selectStmt, 0);
            var oldSum = raw.sqlite3_column_double(selectStmt, 1);
            var oldMin = raw.sqlite3_column_double(selectStmt, 2);
            var oldMax = raw.sqlite3_column_double(selectStmt, 3);
            var oldLast = raw.sqlite3_column_double(selectStmt, 4);
            var oldLastTs = raw.sqlite3_column_int64(selectStmt, 5);

            samples += oldSamples;
            sum = CustomMetricValidation.Saturate(sum + oldSum);
            if (oldSamples > 0)
            {
                if (oldMin < min)
                {
                    min = oldMin;
                }

                if (oldMax > max)
                {
                    max = oldMax;
                }

                if (oldLastTs > lastTs)
                {
                    lastTs = oldLastTs;
                    last = oldLast;
                }
            }

            if (delta.Key.Kind == CustomMetricKind.Distribution)
            {
                Array.Clear(mergedBuffer);
                var existingBlob = raw.sqlite3_column_blob(selectStmt, 6);
                if (!existingBlob.IsEmpty)
                {
                    CustomMetricHistogram.DecodeSparseInto(existingBlob, mergedBuffer);
                }

                if (incoming.Histogram is { } incomingHist)
                {
                    for (var i = 0; i < CustomMetricHistogram.BucketCount; i++)
                    {
                        mergedBuffer[i] += incomingHist[i];
                    }
                }

                blob = CustomMetricHistogram.EncodeSparse(mergedBuffer);
            }
            else
            {
                blob = [];
            }
        }
        else if (rc == raw.SQLITE_DONE)
        {
            blob = delta.Key.Kind == CustomMetricKind.Distribution && incoming.Histogram is { } h
                ? CustomMetricHistogram.EncodeSparse(h)
                : [];
        }
        else
        {
            raw.sqlite3_reset(selectStmt);
            SqliteException.ThrowExceptionForRC(rc, db);
            return;
        }

        Check(raw.sqlite3_reset(selectStmt), db);
        Check(raw.sqlite3_bind_int64(upsertStmt, 1, bucketEpoch), db);
        Check(raw.sqlite3_bind_text(upsertStmt, 2, delta.Key.ProjectId), db);
        Check(raw.sqlite3_bind_text(upsertStmt, 3, delta.Key.App), db);
        Check(raw.sqlite3_bind_text(upsertStmt, 4, delta.Key.Name), db);
        Check(raw.sqlite3_bind_int(upsertStmt, 5, (int)delta.Key.Kind), db);
        Check(raw.sqlite3_bind_text(upsertStmt, 6, delta.Key.TagsKey), db);
        Check(raw.sqlite3_bind_int64(upsertStmt, 7, samples), db);
        Check(raw.sqlite3_bind_double(upsertStmt, 8, sum), db);
        Check(raw.sqlite3_bind_double(upsertStmt, 9, min), db);
        Check(raw.sqlite3_bind_double(upsertStmt, 10, max), db);
        Check(raw.sqlite3_bind_double(upsertStmt, 11, last), db);
        Check(raw.sqlite3_bind_int64(upsertStmt, 12, lastTs), db);
        Check(raw.sqlite3_bind_blob(upsertStmt, 13, blob), db);

        var stepRc = raw.sqlite3_step(upsertStmt);
        if (stepRc != raw.SQLITE_DONE)
        {
            raw.sqlite3_reset(upsertStmt);
            SqliteException.ThrowExceptionForRC(stepRc, db);
        }

        Check(raw.sqlite3_reset(upsertStmt), db);
    }

    private async ValueTask<CustomMetricsFlushOutcome> PruneBatchAsync(string table, long cutoff, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ExecuteAsync<CustomMetricsFlushOutcome>(
                async (conn, ct) =>
                {
                    await using var command = conn.CreateCommand();
                    command.CommandText =
                        $"""
                        DELETE FROM {table} WHERE (bucket_epoch, project_id, app_name, metric_name, kind, tags_key) IN (
                            SELECT bucket_epoch, project_id, app_name, metric_name, kind, tags_key FROM {table}
                            WHERE bucket_epoch < @cutoff LIMIT {PruneBatchRows});
                        """;
                    command.Parameters.AddWithValue("@cutoff", cutoff);
                    var removed = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    return new CustomMetricsFlushed(removed, 0);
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
                    if (!_autoVacuumChecked && await SqliteVacuumGuard.TryConvertOrVacuumAsync(
                        conn,
                        DatabasePath,
                        runEvenIfIncremental: false,
                        restoreTempStoreMemory: false,
                        ct).ConfigureAwait(false))
                    {
                        _autoVacuumChecked = true;
                    }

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
        Func<CustomMetricsStorageFailure, T> fail,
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
            return fail(new CustomMetricsStorageFailure("App custom metrics storage failed."));
        }
        catch (IOException)
        {
            await ResetConnectionAsync().ConfigureAwait(false);
            return fail(new CustomMetricsStorageFailure("App custom metrics storage I/O failed."));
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

    private async ValueTask ResetConnectionAsync()
    {
        if (_connection is { } conn)
        {
            _connection = null;
            await conn.DisposeAsync().ConfigureAwait(false);
        }
    }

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

    private static void Check(int rc, sqlite3 db)
    {
        if (rc != raw.SQLITE_OK)
        {
            SqliteException.ThrowExceptionForRC(rc, db);
        }
    }

    private static string SelectRowSql(string table) =>
        $"SELECT samples, sum_val, min_val, max_val, last_val, last_ts_ms, histogram FROM {table} WHERE bucket_epoch = ? AND project_id = ? AND app_name = ? AND metric_name = ? AND kind = ? AND tags_key = ?;";

    private static string UpsertSql(string table) =>
        $"""
        INSERT INTO {table} (
            bucket_epoch, project_id, app_name, metric_name, kind, tags_key,
            samples, sum_val, min_val, max_val, last_val, last_ts_ms, histogram)
        VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
        ON CONFLICT(bucket_epoch, project_id, app_name, metric_name, kind, tags_key) DO UPDATE SET
            samples = excluded.samples,
            sum_val = excluded.sum_val,
            min_val = excluded.min_val,
            max_val = excluded.max_val,
            last_val = excluded.last_val,
            last_ts_ms = excluded.last_ts_ms,
            histogram = excluded.histogram;
        """;

    private static string SchemaSql() =>
        $"""
        PRAGMA auto_vacuum = INCREMENTAL;
        PRAGMA journal_mode = WAL;
        PRAGMA synchronous = NORMAL;
        PRAGMA busy_timeout = 5000;
        PRAGMA wal_autocheckpoint = 0;
        {TableSql(CustomMetricsWindow.MinuteTable)}
        {TableSql(CustomMetricsWindow.HourTable)}
        """;

    private static string TableSql(string table) =>
        $"""
        CREATE TABLE IF NOT EXISTS {table} (
            bucket_epoch INTEGER NOT NULL,
            project_id TEXT NOT NULL,
            app_name TEXT NOT NULL,
            metric_name TEXT NOT NULL,
            kind INTEGER NOT NULL,
            tags_key TEXT NOT NULL,
            samples INTEGER NOT NULL DEFAULT 0,
            sum_val REAL NOT NULL DEFAULT 0,
            min_val REAL NOT NULL DEFAULT 0,
            max_val REAL NOT NULL DEFAULT 0,
            last_val REAL NOT NULL DEFAULT 0,
            last_ts_ms INTEGER NOT NULL DEFAULT 0,
            histogram BLOB NOT NULL,
            PRIMARY KEY (bucket_epoch, project_id, app_name, metric_name, kind, tags_key)
        ) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS ix_{table}_app ON {table} (project_id, app_name, bucket_epoch);
        """;
}
