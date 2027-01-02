using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Observe.Analytics;

internal sealed partial class AppAnalyticsStore(
    AppAnalyticsConfig config,
    AppAnalyticsAggregator aggregator,
    TimeProvider timeProvider) : IAsyncDisposable
{
    public const int MaxReaders = 4;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _readerSlots = new(MaxReaders, MaxReaders);
    private readonly ConcurrentBag<SqliteConnection> _readers = [];
    private SqliteConnection? _connection;
    private long _flushSequence;
    private int _schemaReady;
    private int _disposed;

    public string DatabasePath => config.DatabasePath;

    public async ValueTask<AppAnalyticsFlushOutcome> FlushAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        Interlocked.Increment(ref _flushSequence);
        try
        {
            var deltas = aggregator.DrainDeltas();
            if (deltas.Count == 0)
            {
                return new AppAnalyticsFlushed(0, 0);
            }

            AppAnalyticsStorageFailure? failure;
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

            long events = 0;
            for (var i = 0; i < deltas.Count; i++)
            {
                events += deltas[i].Totals.PageViews + deltas[i].Totals.Events;
            }

            return new AppAnalyticsFlushed(deltas.Count, events);
        }
        finally
        {
            Interlocked.Increment(ref _flushSequence);
            _gate.Release();
        }
    }

    public async ValueTask<AppAnalyticsLocalOutcome> ReadLocalAsync(
        AppKey key,
        AppAnalyticsWindow window,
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
                    return new AppAnalyticsStorageFailure("App analytics store is unavailable.");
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

            var outcome = await ReadConsistentAsync(reader, key, window, cancellationToken).ConfigureAwait(false);
            _readers.Add(reader);
            reader = null;
            return outcome;
        }
        catch (SqliteException)
        {
            return new AppAnalyticsStorageFailure("App analytics read failed.");
        }
        catch (IOException)
        {
            return new AppAnalyticsStorageFailure("App analytics read I/O failed.");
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

    public async ValueTask<AppAnalyticsFlushOutcome> PruneAsync(CancellationToken cancellationToken)
    {
        var cutoffDay = AppAnalyticsWindow.FormatDay(timeProvider.GetUtcNow() - config.Retention);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ExecuteAsync<AppAnalyticsFlushOutcome>(
                async (conn, ct) =>
                {
                    var removed = 0;
                    string[] tables =
                    [
                        "app_analytics_event_props",
                        "app_analytics_events",
                        "app_analytics_dims",
                        "app_analytics_daily",
                    ];
                    await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
                    for (var i = 0; i < tables.Length; i++)
                    {
                        await using var cmd = conn.CreateCommand();
                        cmd.Transaction = tx;
                        cmd.CommandText = $"DELETE FROM {tables[i]} WHERE day < @cutoff;";
                        cmd.Parameters.AddWithValue("@cutoff", cutoffDay);
                        removed += await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    }

                    await tx.CommitAsync(ct).ConfigureAwait(false);
                    await EnsureIncrementalAutoVacuumAsync(conn, ct).ConfigureAwait(false);
                    if (removed > 0)
                    {
                        await using var maint = conn.CreateCommand();
                        maint.CommandText = "PRAGMA incremental_vacuum(2000); PRAGMA wal_checkpoint(PASSIVE);";
                        await maint.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    }

                    return new AppAnalyticsFlushed(removed, 0);
                },
                static failure => failure,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DeleteAppAsync(AppKey key, CancellationToken cancellationToken)
    {
        aggregator.ForgetApp(key);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _ = await ExecuteAsync(
                async (conn, ct) =>
                {
                    string[] tables =
                    [
                        "app_analytics_event_props",
                        "app_analytics_events",
                        "app_analytics_dims",
                        "app_analytics_daily",
                    ];
                    await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
                    for (var i = 0; i < tables.Length; i++)
                    {
                        await using var cmd = conn.CreateCommand();
                        cmd.Transaction = tx;
                        cmd.CommandText = $"DELETE FROM {tables[i]} WHERE project_id = @project AND app_name = @app;";
                        cmd.Parameters.AddWithValue("@project", key.ProjectId);
                        cmd.Parameters.AddWithValue("@app", key.Name);
                        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    }

                    await tx.CommitAsync(ct).ConfigureAwait(false);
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

    public async ValueTask DeleteProjectAsync(string projectId, CancellationToken cancellationToken)
    {
        aggregator.ForgetProject(projectId);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _ = await ExecuteAsync(
                async (conn, ct) =>
                {
                    string[] tables =
                    [
                        "app_analytics_event_props",
                        "app_analytics_events",
                        "app_analytics_dims",
                        "app_analytics_daily",
                    ];
                    await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
                    for (var i = 0; i < tables.Length; i++)
                    {
                        await using var cmd = conn.CreateCommand();
                        cmd.Transaction = tx;
                        cmd.CommandText = $"DELETE FROM {tables[i]} WHERE project_id = @project;";
                        cmd.Parameters.AddWithValue("@project", projectId);
                        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    }

                    await tx.CommitAsync(ct).ConfigureAwait(false);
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

    private async ValueTask<AppAnalyticsLocalOutcome> ReadConsistentAsync(
        SqliteConnection reader,
        AppKey key,
        AppAnalyticsWindow window,
        CancellationToken cancellationToken)
    {
        var sequence = Volatile.Read(ref _flushSequence);
        if ((sequence & 1) == 0)
        {
            var data = await ReadFromConnectionAsync(reader, key, window, cancellationToken).ConfigureAwait(false);
            if (Volatile.Read(ref _flushSequence) == sequence)
            {
                return data;
            }
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ReadFromConnectionAsync(reader, key, window, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async ValueTask<AppAnalyticsLocalData> ReadFromConnectionAsync(
        SqliteConnection conn,
        AppKey key,
        AppAnalyticsWindow window,
        CancellationToken cancellationToken)
    {
        var data = new AppAnalyticsLocalData();

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT day, page_views, visits, bounces, time_sum_ms, time_samples, events,
                       visitor_hll, lcp_hist, inp_hist, cls_hist
                FROM app_analytics_daily
                WHERE project_id = @project AND app_name = @app AND day >= @from AND day <= @to;
                """;
            cmd.Parameters.AddWithValue("@project", key.ProjectId);
            cmd.Parameters.AddWithValue("@app", key.Name);
            cmd.Parameters.AddWithValue("@from", window.StartDay);
            cmd.Parameters.AddWithValue("@to", window.EndDay);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var stmt = reader.Handle!;
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var day = reader.GetString(0);
                var bucket = new AppAnalyticsLocalDayBucket
                {
                    PageViews = raw.sqlite3_column_int64(stmt, 1),
                    Visits = raw.sqlite3_column_int64(stmt, 2),
                    Bounces = raw.sqlite3_column_int64(stmt, 3),
                    TimeSumMs = raw.sqlite3_column_int64(stmt, 4),
                    TimeSamples = raw.sqlite3_column_int64(stmt, 5),
                    Events = raw.sqlite3_column_int64(stmt, 6),
                };
                if (!reader.IsDBNull(7))
                {
                    bucket.Visitors.MergeEncoded(raw.sqlite3_column_blob(stmt, 7));
                }

                if (!reader.IsDBNull(8))
                {
                    bucket.Lcp.MergeEncoded(raw.sqlite3_column_blob(stmt, 8));
                }

                if (!reader.IsDBNull(9))
                {
                    bucket.Inp.MergeEncoded(raw.sqlite3_column_blob(stmt, 9));
                }

                if (!reader.IsDBNull(10))
                {
                    bucket.Cls.MergeEncoded(raw.sqlite3_column_blob(stmt, 10));
                }

                data.Days[day] = bucket;
            }
        }

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT day, dim_kind, dim_key, count, visits, time_sum_ms, time_samples, visitor_hll
                FROM app_analytics_dims
                WHERE project_id = @project AND app_name = @app AND day >= @from AND day <= @to;
                """;
            cmd.Parameters.AddWithValue("@project", key.ProjectId);
            cmd.Parameters.AddWithValue("@app", key.Name);
            cmd.Parameters.AddWithValue("@from", window.StartDay);
            cmd.Parameters.AddWithValue("@to", window.EndDay);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var stmt = reader.Handle!;
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var fullKey = (reader.GetString(0), reader.GetString(1), reader.GetString(2));
                var bucket = new AppAnalyticsLocalDimBucket
                {
                    Count = raw.sqlite3_column_int64(stmt, 3),
                    Visits = raw.sqlite3_column_int64(stmt, 4),
                    TimeSumMs = raw.sqlite3_column_int64(stmt, 5),
                    TimeSamples = raw.sqlite3_column_int64(stmt, 6),
                };
                if (!reader.IsDBNull(7))
                {
                    bucket.Visitors.MergeEncoded(raw.sqlite3_column_blob(stmt, 7));
                }

                data.Dimensions[fullKey] = bucket;
            }
        }

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT day, event_name, count, visitor_hll
                FROM app_analytics_events
                WHERE project_id = @project AND app_name = @app AND day >= @from AND day <= @to;
                """;
            cmd.Parameters.AddWithValue("@project", key.ProjectId);
            cmd.Parameters.AddWithValue("@app", key.Name);
            cmd.Parameters.AddWithValue("@from", window.StartDay);
            cmd.Parameters.AddWithValue("@to", window.EndDay);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var stmt = reader.Handle!;
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var fullKey = (reader.GetString(0), reader.GetString(1));
                var bucket = new AppAnalyticsLocalEventBucket
                {
                    Count = raw.sqlite3_column_int64(stmt, 2),
                };
                if (!reader.IsDBNull(3))
                {
                    bucket.Visitors.MergeEncoded(raw.sqlite3_column_blob(stmt, 3));
                }

                data.Events[fullKey] = bucket;
            }
        }

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT day, event_name, prop_key, prop_value, count
                FROM app_analytics_event_props
                WHERE project_id = @project AND app_name = @app AND day >= @from AND day <= @to;
                """;
            cmd.Parameters.AddWithValue("@project", key.ProjectId);
            cmd.Parameters.AddWithValue("@app", key.Name);
            cmd.Parameters.AddWithValue("@from", window.StartDay);
            cmd.Parameters.AddWithValue("@to", window.EndDay);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            var stmt = reader.Handle!;
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var fullKey = (reader.GetString(0), reader.GetString(1));
                if (!data.Events.TryGetValue(fullKey, out var bucket))
                {
                    bucket = new AppAnalyticsLocalEventBucket();
                    data.Events[fullKey] = bucket;
                }

                bucket.Properties[(reader.GetString(2), reader.GetString(3))] = raw.sqlite3_column_int64(stmt, 4);
            }
        }

        foreach (var delta in aggregator.SnapshotLiveDeltas(key, window.StartDay, window.EndDay))
        {
            data.MergeDelta(delta);
        }

        return data;
    }

    private async ValueTask<AppAnalyticsStorageFailure?> WriteDeltasAsync(
        IReadOnlyList<AppAnalyticsDayDelta> deltas,
        CancellationToken cancellationToken)
    {
        var outcome = await ExecuteAsync<AppAnalyticsFlushOutcome>(
            async (conn, ct) =>
            {
                await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
                for (var i = 0; i < deltas.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var delta = deltas[i];
                    await UpsertDayAsync(conn, tx, delta, ct).ConfigureAwait(false);
                    foreach (var (dimKey, bucket) in delta.Dimensions)
                    {
                        await UpsertDimAsync(conn, tx, delta.Day, delta.Key, dimKey, bucket, ct).ConfigureAwait(false);
                    }

                    foreach (var (name, bucket) in delta.Events)
                    {
                        await UpsertEventAsync(conn, tx, delta.Day, delta.Key, name, bucket, ct).ConfigureAwait(false);
                        foreach (var ((pk, pv), count) in bucket.Properties)
                        {
                            await UpsertEventPropAsync(conn, tx, delta.Day, delta.Key, name, pk, pv, count, ct).ConfigureAwait(false);
                        }
                    }
                }

                await tx.CommitAsync(ct).ConfigureAwait(false);
                return new AppAnalyticsFlushed(deltas.Count, 0);
            },
            static failure => failure,
            cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            AppAnalyticsFlushed => null,
            AppAnalyticsStorageFailure failure => failure,
        };
    }

    private async ValueTask<T> ExecuteAsync<T>(
        Func<SqliteConnection, CancellationToken, Task<T>> operation,
        Func<AppAnalyticsStorageFailure, T> fail,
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
            return fail(new AppAnalyticsStorageFailure("App analytics storage failed."));
        }
        catch (IOException)
        {
            await ResetConnectionAsync().ConfigureAwait(false);
            return fail(new AppAnalyticsStorageFailure("App analytics storage I/O failed."));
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
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = SchemaSql();
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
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

}
