using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Hosting;
using TerraScale.Server.Features.StorageMigration;

namespace TerraScale.Server.Features.Hosting.Metrics;

internal sealed partial class AppMetricsStore(
    AppMetricsConfig config,
    AppMetricsAggregator aggregator,
    TimeProvider timeProvider) : IAsyncDisposable
{
    public const int PruneBatchRows = 5_000;
    public const int MaxPruneBatches = 200;
    public const int MaxReaders = 4;

    private static readonly string MinuteSelectHist = SelectHistSql(AppMetricsWindow.MinuteTable);
    private static readonly string HourSelectHist = SelectHistSql(AppMetricsWindow.HourTable);
    private static readonly string MinuteUpsert = UpsertSql(AppMetricsWindow.MinuteTable);
    private static readonly string HourUpsert = UpsertSql(AppMetricsWindow.HourTable);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _readerSlots = new(MaxReaders, MaxReaders);
    private readonly ConcurrentBag<SqliteConnection> _readers = [];
    private SqliteConnection? _connection;
    private long _flushSequence;
    private int _schemaReady;
    private int _disposed;
    private bool _autoVacuumChecked;

    public string DatabasePath => config.DatabasePath;

    public async ValueTask<AppMetricsFlushOutcome> FlushAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        Interlocked.Increment(ref _flushSequence);
        try
        {
            var deltas = aggregator.DrainDeltas();
            if (deltas.Count == 0)
            {
                return new AppMetricsFlushed(0, 0);
            }

            AppMetricsStorageFailure? failure;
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

            long requests = 0;
            for (var i = 0; i < deltas.Count; i++)
            {
                requests += deltas[i].Totals.Requests;
            }

            return new AppMetricsFlushed(deltas.Count, requests);
        }
        finally
        {
            Interlocked.Increment(ref _flushSequence);
            _gate.Release();
        }
    }

    public async ValueTask<AppMetricsLocalOutcome> ReadLocalAsync(
        AppKey key,
        AppMetricsWindow window,
        string? release,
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
                    return new AppMetricsStorageFailure("App metrics store is unavailable.");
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

            var outcome = await ReadConsistentAsync(reader, key, window, release, cancellationToken).ConfigureAwait(false);
            _readers.Add(reader);
            reader = null;
            return outcome;
        }
        catch (SqliteException)
        {
            return new AppMetricsStorageFailure("App metrics read failed.");
        }
        catch (IOException)
        {
            return new AppMetricsStorageFailure("App metrics read I/O failed.");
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

    public async ValueTask<AppMetricsFlushOutcome> PruneAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var removed = 0;
        var cutoffs = (ValueTuple<string, long>[])
        [
            (AppMetricsWindow.MinuteTable, (now - config.MinuteRetention).ToUnixTimeSeconds()),
            (AppMetricsWindow.HourTable, (now - config.HourRetention).ToUnixTimeSeconds()),
        ];
        foreach (var (table, cutoff) in cutoffs)
        {
            for (var batch = 0; batch < MaxPruneBatches; batch++)
            {
                var deleted = await PruneBatchAsync(table, cutoff, cancellationToken).ConfigureAwait(false);
                if (deleted is AppMetricsStorageFailure failure)
                {
                    return failure;
                }

                var count = deleted is AppMetricsFlushed flushed ? flushed.Buckets : 0;
                removed += count;
                if (count < PruneBatchRows)
                {
                    break;
                }
            }
        }

        await MaintainAsync(vacuum: removed > 0, cancellationToken).ConfigureAwait(false);
        return new AppMetricsFlushed(removed, 0);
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

    private async ValueTask<AppMetricsLocalOutcome> ReadConsistentAsync(
        SqliteConnection reader,
        AppKey key,
        AppMetricsWindow window,
        string? release,
        CancellationToken cancellationToken)
    {
        var sequence = Volatile.Read(ref _flushSequence);
        if ((sequence & 1) == 0)
        {
            var data = await ReadFromConnectionAsync(reader, key, window, release, cancellationToken).ConfigureAwait(false);
            if (Volatile.Read(ref _flushSequence) == sequence)
            {
                return data;
            }
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ReadFromConnectionAsync(reader, key, window, release, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async ValueTask<AppMetricsLocalData> ReadFromConnectionAsync(
        SqliteConnection conn,
        AppKey key,
        AppMetricsWindow window,
        string? release,
        CancellationToken cancellationToken)
    {
        var data = new AppMetricsLocalData { Instances = aggregator.ReadInstances(key) };
        var gauges = aggregator.GetActiveGaugesByRelease(key, release);
        foreach (var (version, gauge) in gauges)
        {
            data.Gauges[version] = gauge;
            data.ActiveStreams += gauge.Streams;
            data.ActiveSockets += gauge.Sockets;
        }

        await using var command = conn.CreateCommand();
        command.CommandText = release is null
            ? $"""
               SELECT bucket_epoch, version, requests, errors_client, errors_server, errors_timeout, errors_limit, errors_fault, errors_other,
                      duration_sum_us, max_duration_us, processor_us, bytes_in, bytes_out,
                      peak_active_streams, peak_active_sockets, background_runs, background_failures, dead_letters, histogram
               FROM {window.Table}
               WHERE project_id = @project AND app_name = @app AND bucket_epoch >= @from AND bucket_epoch < @to;
               """
            : $"""
               SELECT bucket_epoch, version, requests, errors_client, errors_server, errors_timeout, errors_limit, errors_fault, errors_other,
                      duration_sum_us, max_duration_us, processor_us, bytes_in, bytes_out,
                      peak_active_streams, peak_active_sockets, background_runs, background_failures, dead_letters, histogram
               FROM {window.Table}
               WHERE project_id = @project AND app_name = @app AND version = @version AND bucket_epoch >= @from AND bucket_epoch < @to;
               """;
        command.Parameters.AddWithValue("@project", key.ProjectId);
        command.Parameters.AddWithValue("@app", key.Name);
        command.Parameters.AddWithValue("@from", window.StartEpoch);
        command.Parameters.AddWithValue("@to", window.EndEpoch);
        if (release is not null)
        {
            command.Parameters.AddWithValue("@version", release);
        }

        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            var statement = reader.Handle!;
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var bucketEpoch = window.Floor(raw.sqlite3_column_int64(statement, 0));
                var version = reader.GetString(1);
                var totals = new AppMetricTotals
                {
                    Requests = raw.sqlite3_column_int64(statement, 2),
                    ErrorsClient = raw.sqlite3_column_int64(statement, 3),
                    ErrorsServer = raw.sqlite3_column_int64(statement, 4),
                    ErrorsTimeout = raw.sqlite3_column_int64(statement, 5),
                    ErrorsLimit = raw.sqlite3_column_int64(statement, 6),
                    ErrorsFault = raw.sqlite3_column_int64(statement, 7),
                    ErrorsOther = raw.sqlite3_column_int64(statement, 8),
                    DurationSumUs = raw.sqlite3_column_int64(statement, 9),
                    MaxDurationUs = raw.sqlite3_column_int64(statement, 10),
                    ProcessorUs = raw.sqlite3_column_int64(statement, 11),
                    BytesIn = raw.sqlite3_column_int64(statement, 12),
                    BytesOut = raw.sqlite3_column_int64(statement, 13),
                    PeakActiveStreams = raw.sqlite3_column_int64(statement, 14),
                    PeakActiveSockets = raw.sqlite3_column_int64(statement, 15),
                    BackgroundRuns = raw.sqlite3_column_int64(statement, 16),
                    BackgroundFailures = raw.sqlite3_column_int64(statement, 17),
                    DeadLetters = raw.sqlite3_column_int64(statement, 18),
                };
                if (!reader.IsDBNull(19))
                {
                    var blob = raw.sqlite3_column_blob(statement, 19);
                    AppDurationHistogram.DecodeSparseInto(blob, totals.Histogram);
                }

                data.Add(version, bucketEpoch, totals, sumPeaks: false);
            }
        }

        foreach (var delta in aggregator.SnapshotLiveDeltas(key, window.StartEpoch, window.EndEpoch, release))
        {
            data.Add(delta.Key.Version, window.Floor(delta.Key.MinuteEpoch), delta.Totals, sumPeaks: false);
        }

        return data;
    }

    private async ValueTask<AppMetricsStorageFailure?> WriteDeltasAsync(
        IReadOnlyList<AppMetricDelta> deltas,
        CancellationToken cancellationToken)
    {
        var outcome = await ExecuteAsync<AppMetricsFlushOutcome>(
            async (conn, ct) =>
            {
                await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
                var db = conn.Handle!;
                using var selMin = Prepare(db, MinuteSelectHist);
                using var selHour = Prepare(db, HourSelectHist);
                using var upMin = Prepare(db, MinuteUpsert);
                using var upHour = Prepare(db, HourUpsert);
                var merged = new long[AppDurationHistogram.BucketCount];
                for (var i = 0; i < deltas.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var delta = deltas[i];
                    UpsertBucket(db, selMin, upMin, delta.Key.MinuteEpoch, delta, merged);
                    var hourEpoch = AppMetricsWindow.Floor(delta.Key.MinuteEpoch, AppMetricsWindow.HourStep);
                    UpsertBucket(db, selHour, upHour, hourEpoch, delta, merged);
                }

                await tx.CommitAsync(ct).ConfigureAwait(false);
                return new AppMetricsFlushed(deltas.Count, 0);
            },
            static failure => failure,
            cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            AppMetricsFlushed => null,
            AppMetricsStorageFailure failure => failure,
        };
    }

    private static void UpsertBucket(
        sqlite3 db,
        sqlite3_stmt selectHist,
        sqlite3_stmt upsert,
        long bucketEpoch,
        in AppMetricDelta delta,
        long[] mergedBuffer)
    {
        var totals = delta.Totals;
        byte[] blob;
        var hasIncomingHist = HasAny(totals.Histogram);
        Check(raw.sqlite3_bind_int64(selectHist, 1, bucketEpoch), db);
        Check(raw.sqlite3_bind_text(selectHist, 2, delta.Key.ProjectId), db);
        Check(raw.sqlite3_bind_text(selectHist, 3, delta.Key.App), db);
        Check(raw.sqlite3_bind_text(selectHist, 4, delta.Key.Version), db);
        var selectRc = raw.sqlite3_step(selectHist);
        if (selectRc == raw.SQLITE_ROW)
        {
            if (hasIncomingHist)
            {
                Array.Clear(mergedBuffer);
                var existing = raw.sqlite3_column_blob(selectHist, 0);
                AppDurationHistogram.DecodeSparseInto(existing, mergedBuffer);
                for (var i = 0; i < AppDurationHistogram.BucketCount; i++)
                {
                    mergedBuffer[i] += totals.Histogram[i];
                }

                blob = AppDurationHistogram.EncodeSparse(mergedBuffer);
            }
            else
            {
                blob = raw.sqlite3_column_blob(selectHist, 0).ToArray();
            }
        }
        else if (selectRc == raw.SQLITE_DONE)
        {
            blob = hasIncomingHist ? AppDurationHistogram.EncodeSparse(totals.Histogram) : [];
        }
        else
        {
            raw.sqlite3_reset(selectHist);
            SqliteException.ThrowExceptionForRC(selectRc, db);
            return;
        }

        Check(raw.sqlite3_reset(selectHist), db);
        Check(raw.sqlite3_bind_int64(upsert, 1, bucketEpoch), db);
        Check(raw.sqlite3_bind_text(upsert, 2, delta.Key.ProjectId), db);
        Check(raw.sqlite3_bind_text(upsert, 3, delta.Key.App), db);
        Check(raw.sqlite3_bind_text(upsert, 4, delta.Key.Version), db);
        Check(raw.sqlite3_bind_int64(upsert, 5, totals.Requests), db);
        Check(raw.sqlite3_bind_int64(upsert, 6, totals.ErrorsClient), db);
        Check(raw.sqlite3_bind_int64(upsert, 7, totals.ErrorsServer), db);
        Check(raw.sqlite3_bind_int64(upsert, 8, totals.ErrorsTimeout), db);
        Check(raw.sqlite3_bind_int64(upsert, 9, totals.ErrorsLimit), db);
        Check(raw.sqlite3_bind_int64(upsert, 10, totals.ErrorsFault), db);
        Check(raw.sqlite3_bind_int64(upsert, 11, totals.ErrorsOther), db);
        Check(raw.sqlite3_bind_int64(upsert, 12, totals.DurationSumUs), db);
        Check(raw.sqlite3_bind_int64(upsert, 13, totals.MaxDurationUs), db);
        Check(raw.sqlite3_bind_int64(upsert, 14, totals.ProcessorUs), db);
        Check(raw.sqlite3_bind_int64(upsert, 15, totals.BytesIn), db);
        Check(raw.sqlite3_bind_int64(upsert, 16, totals.BytesOut), db);
        Check(raw.sqlite3_bind_int64(upsert, 17, totals.PeakActiveStreams), db);
        Check(raw.sqlite3_bind_int64(upsert, 18, totals.PeakActiveSockets), db);
        Check(raw.sqlite3_bind_int64(upsert, 19, totals.BackgroundRuns), db);
        Check(raw.sqlite3_bind_int64(upsert, 20, totals.BackgroundFailures), db);
        Check(raw.sqlite3_bind_int64(upsert, 21, totals.DeadLetters), db);
        Check(raw.sqlite3_bind_blob(upsert, 22, blob), db);
        var stepRc = raw.sqlite3_step(upsert);
        if (stepRc != raw.SQLITE_DONE)
        {
            raw.sqlite3_reset(upsert);
            SqliteException.ThrowExceptionForRC(stepRc, db);
        }

        Check(raw.sqlite3_reset(upsert), db);
    }

    private async ValueTask<AppMetricsFlushOutcome> PruneBatchAsync(string table, long cutoff, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ExecuteAsync<AppMetricsFlushOutcome>(
                async (conn, ct) =>
                {
                    await using var command = conn.CreateCommand();
                    command.CommandText =
                        $"""
                        DELETE FROM {table} WHERE (bucket_epoch, project_id, app_name, version) IN (
                            SELECT bucket_epoch, project_id, app_name, version FROM {table}
                            WHERE bucket_epoch < @cutoff LIMIT {PruneBatchRows});
                        """;
                    command.Parameters.AddWithValue("@cutoff", cutoff);
                    var removed = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    return new AppMetricsFlushed(removed, 0);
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
        Func<AppMetricsStorageFailure, T> fail,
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
            return fail(new AppMetricsStorageFailure("App metrics storage failed."));
        }
        catch (IOException)
        {
            await ResetConnectionAsync().ConfigureAwait(false);
            return fail(new AppMetricsStorageFailure("App metrics storage I/O failed."));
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

    private static bool HasAny(long[] values)
    {
        for (var i = 0; i < values.Length; i++)
        {
            if (values[i] != 0)
            {
                return true;
            }
        }

        return false;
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

    private static string SelectHistSql(string table) =>
        $"SELECT histogram FROM {table} WHERE bucket_epoch = ? AND project_id = ? AND app_name = ? AND version = ?;";

    private static string UpsertSql(string table) =>
        $"""
        INSERT INTO {table} (
            bucket_epoch, project_id, app_name, version,
            requests, errors_client, errors_server, errors_timeout, errors_limit, errors_fault, errors_other,
            duration_sum_us, max_duration_us, processor_us, bytes_in, bytes_out,
            peak_active_streams, peak_active_sockets, background_runs, background_failures, dead_letters, histogram)
        VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
        ON CONFLICT(bucket_epoch, project_id, app_name, version) DO UPDATE SET
            requests = requests + excluded.requests,
            errors_client = errors_client + excluded.errors_client,
            errors_server = errors_server + excluded.errors_server,
            errors_timeout = errors_timeout + excluded.errors_timeout,
            errors_limit = errors_limit + excluded.errors_limit,
            errors_fault = errors_fault + excluded.errors_fault,
            errors_other = errors_other + excluded.errors_other,
            duration_sum_us = duration_sum_us + excluded.duration_sum_us,
            max_duration_us = MAX(max_duration_us, excluded.max_duration_us),
            processor_us = processor_us + excluded.processor_us,
            bytes_in = bytes_in + excluded.bytes_in,
            bytes_out = bytes_out + excluded.bytes_out,
            peak_active_streams = MAX(peak_active_streams, excluded.peak_active_streams),
            peak_active_sockets = MAX(peak_active_sockets, excluded.peak_active_sockets),
            background_runs = background_runs + excluded.background_runs,
            background_failures = background_failures + excluded.background_failures,
            dead_letters = dead_letters + excluded.dead_letters,
            histogram = excluded.histogram;
        """;

    private static string SchemaSql() =>
        $"""
        PRAGMA auto_vacuum = INCREMENTAL;
        PRAGMA journal_mode = WAL;
        PRAGMA synchronous = NORMAL;
        PRAGMA busy_timeout = 5000;
        PRAGMA wal_autocheckpoint = 0;
        {MetricsTableSql(AppMetricsWindow.MinuteTable)}
        {MetricsTableSql(AppMetricsWindow.HourTable)}
        """;

    private static string MetricsTableSql(string table) =>
        $"""
        CREATE TABLE IF NOT EXISTS {table} (
            bucket_epoch INTEGER NOT NULL,
            project_id TEXT NOT NULL,
            app_name TEXT NOT NULL,
            version TEXT NOT NULL,
            requests INTEGER NOT NULL DEFAULT 0,
            errors_client INTEGER NOT NULL DEFAULT 0,
            errors_server INTEGER NOT NULL DEFAULT 0,
            errors_timeout INTEGER NOT NULL DEFAULT 0,
            errors_limit INTEGER NOT NULL DEFAULT 0,
            errors_fault INTEGER NOT NULL DEFAULT 0,
            errors_other INTEGER NOT NULL DEFAULT 0,
            duration_sum_us INTEGER NOT NULL DEFAULT 0,
            max_duration_us INTEGER NOT NULL DEFAULT 0,
            processor_us INTEGER NOT NULL DEFAULT 0,
            bytes_in INTEGER NOT NULL DEFAULT 0,
            bytes_out INTEGER NOT NULL DEFAULT 0,
            peak_active_streams INTEGER NOT NULL DEFAULT 0,
            peak_active_sockets INTEGER NOT NULL DEFAULT 0,
            background_runs INTEGER NOT NULL DEFAULT 0,
            background_failures INTEGER NOT NULL DEFAULT 0,
            dead_letters INTEGER NOT NULL DEFAULT 0,
            histogram BLOB NOT NULL,
            PRIMARY KEY (bucket_epoch, project_id, app_name, version)
        ) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS ix_{table}_app ON {table} (project_id, app_name, bucket_epoch);
        """;
}
