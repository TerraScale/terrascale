using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Hosting;
using TerraScale.Server.Features.Hosting.Fleet;

namespace TerraScale.Server.Features.Hosting.Metrics;

internal sealed partial class AppMetricsStore
{
    public async ValueTask<FleetLocalMetricsOutcome> ReadFleetLocalAsync(
        long minuteEpoch,
        long hourFromEpoch,
        long hourToEpoch,
        CancellationToken cancellationToken)
    {
        if (!await EnsureSchemaReadyAsync(cancellationToken).ConfigureAwait(false))
        {
            return new AppMetricsStorageFailure("App metrics store is unavailable.");
        }

        await _readerSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
        SqliteConnection? reader = null;
        try
        {
            reader = await RentReaderAsync(cancellationToken).ConfigureAwait(false);
            var snapshot = await ReadConsistentFleetAsync(reader, minuteEpoch, hourFromEpoch, hourToEpoch, cancellationToken).ConfigureAwait(false);
            _readers.Add(reader);
            reader = null;
            aggregator.AddFleetInstances(snapshot);
            return snapshot;
        }
        catch (SqliteException)
        {
            return new AppMetricsStorageFailure("App metrics fleet read failed.");
        }
        catch (IOException)
        {
            return new AppMetricsStorageFailure("App metrics fleet read I/O failed.");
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

    public async ValueTask<ProjectLocalMetricsOutcome> ReadProjectLocalAsync(
        string projectId,
        AppMetricsWindow window,
        CancellationToken cancellationToken)
    {
        if (!await EnsureSchemaReadyAsync(cancellationToken).ConfigureAwait(false))
        {
            return new AppMetricsStorageFailure("App metrics store is unavailable.");
        }

        await _readerSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
        SqliteConnection? reader = null;
        try
        {
            reader = await RentReaderAsync(cancellationToken).ConfigureAwait(false);
            var data = await ReadConsistentProjectAsync(reader, projectId, window, cancellationToken).ConfigureAwait(false);
            _readers.Add(reader);
            reader = null;
            return data;
        }
        catch (SqliteException)
        {
            return new AppMetricsStorageFailure("App metrics project read failed.");
        }
        catch (IOException)
        {
            return new AppMetricsStorageFailure("App metrics project read I/O failed.");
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

    private async ValueTask<bool> EnsureSchemaReadyAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _schemaReady) != 0)
        {
            return true;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _schemaReady) != 0)
            {
                return true;
            }

            var ready = await ExecuteAsync(static (_, _) => Task.FromResult(true), static _ => false, cancellationToken).ConfigureAwait(false);
            if (ready)
            {
                Volatile.Write(ref _schemaReady, 1);
            }

            return ready;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async ValueTask<SqliteConnection> RentReaderAsync(CancellationToken cancellationToken)
    {
        if (_readers.TryTake(out var reader))
        {
            return reader;
        }

        reader = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = config.DatabasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString());
        await reader.OpenAsync(cancellationToken).ConfigureAwait(false);
        return reader;
    }

    private async ValueTask<FleetLocalMetricsSnapshot> ReadConsistentFleetAsync(
        SqliteConnection reader,
        long minuteEpoch,
        long hourFromEpoch,
        long hourToEpoch,
        CancellationToken cancellationToken)
    {
        var sequence = Volatile.Read(ref _flushSequence);
        if ((sequence & 1) == 0)
        {
            var data = await ReadFleetFromConnectionAsync(reader, minuteEpoch, hourFromEpoch, hourToEpoch, cancellationToken).ConfigureAwait(false);
            if (Volatile.Read(ref _flushSequence) == sequence)
            {
                return data;
            }
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ReadFleetFromConnectionAsync(reader, minuteEpoch, hourFromEpoch, hourToEpoch, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async ValueTask<FleetLocalMetricsSnapshot> ReadFleetFromConnectionAsync(
        SqliteConnection conn,
        long minuteEpoch,
        long hourFromEpoch,
        long hourToEpoch,
        CancellationToken cancellationToken)
    {
        var snapshot = new FleetLocalMetricsSnapshot();
        var (totalStreams, totalSockets, gaugesByApp) = aggregator.GetAllActiveGauges();
        snapshot.TotalActiveStreams = totalStreams;
        snapshot.TotalActiveSockets = totalSockets;
        foreach (var (appId, gauge) in gaugesByApp)
        {
            var entry = snapshot.GetOrCreate(appId);
            entry.ActiveStreams = gauge.Streams;
            entry.ActiveSockets = gauge.Sockets;
        }

        var queryFrom = Math.Min(minuteEpoch, hourFromEpoch);
        var queryTo = Math.Max(minuteEpoch + AppMetricsWindow.MinuteStep, hourToEpoch);

        await using var command = conn.CreateCommand();
        command.CommandText =
            """
            SELECT bucket_epoch, project_id, app_name, requests, errors_client, errors_server, errors_timeout, errors_limit, errors_fault, errors_other,
                   duration_sum_us, max_duration_us, processor_us, bytes_in, bytes_out,
                   peak_active_streams, peak_active_sockets, background_runs, background_failures, dead_letters, histogram
            FROM app_metrics_1m
            WHERE bucket_epoch >= @from AND bucket_epoch < @to;
            """;
        command.Parameters.AddWithValue("@from", queryFrom);
        command.Parameters.AddWithValue("@to", queryTo);

        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            var statement = reader.Handle!;
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var bucketEpoch = raw.sqlite3_column_int64(statement, 0);
                var projectId = reader.GetString(1);
                var appName = reader.GetString(2);
                var totals = ReadRowTotals(reader, statement, offset: 3);
                var appId = new AppKey(projectId, appName).Id;
                var entry = snapshot.GetOrCreate(appId);

                if (bucketEpoch == minuteEpoch)
                {
                    entry.Minute.Add(totals, sumPeaks: false);
                }

                if (bucketEpoch >= hourFromEpoch && bucketEpoch < hourToEpoch)
                {
                    entry.Hour.Add(totals, sumPeaks: false);
                    snapshot.BackgroundFailed1h += totals.BackgroundFailures;
                }
            }
        }

        foreach (var delta in aggregator.SnapshotAllLiveDeltas(queryFrom, queryTo))
        {
            var appId = new AppKey(delta.Key.ProjectId, delta.Key.App).Id;
            var entry = snapshot.GetOrCreate(appId);
            if (delta.Key.MinuteEpoch == minuteEpoch)
            {
                entry.Minute.Add(delta.Totals, sumPeaks: false);
            }

            if (delta.Key.MinuteEpoch >= hourFromEpoch && delta.Key.MinuteEpoch < hourToEpoch)
            {
                entry.Hour.Add(delta.Totals, sumPeaks: false);
                snapshot.BackgroundFailed1h += delta.Totals.BackgroundFailures;
            }
        }

        return snapshot;
    }

    private async ValueTask<ProjectLocalMetricsData> ReadConsistentProjectAsync(
        SqliteConnection reader,
        string projectId,
        AppMetricsWindow window,
        CancellationToken cancellationToken)
    {
        var sequence = Volatile.Read(ref _flushSequence);
        if ((sequence & 1) == 0)
        {
            var data = await ReadProjectFromConnectionAsync(reader, projectId, window, cancellationToken).ConfigureAwait(false);
            if (Volatile.Read(ref _flushSequence) == sequence)
            {
                return data;
            }
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ReadProjectFromConnectionAsync(reader, projectId, window, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async ValueTask<ProjectLocalMetricsData> ReadProjectFromConnectionAsync(
        SqliteConnection conn,
        string projectId,
        AppMetricsWindow window,
        CancellationToken cancellationToken)
    {
        var data = new ProjectLocalMetricsData();
        var (totalStreams, totalSockets, gaugesByApp) = aggregator.GetProjectActiveGauges(projectId);
        data.ActiveStreams = totalStreams;
        data.ActiveSockets = totalSockets;
        foreach (var (app, gauge) in gaugesByApp)
        {
            data.Gauges[app] = gauge;
        }

        await using var command = conn.CreateCommand();
        command.CommandText =
            $"""
            SELECT bucket_epoch, app_name, requests, errors_client, errors_server, errors_timeout, errors_limit, errors_fault, errors_other,
                   duration_sum_us, max_duration_us, processor_us, bytes_in, bytes_out,
                   peak_active_streams, peak_active_sockets, background_runs, background_failures, dead_letters, histogram
            FROM {window.Table}
            WHERE project_id = @project AND bucket_epoch >= @from AND bucket_epoch < @to;
            """;
        command.Parameters.AddWithValue("@project", projectId);
        command.Parameters.AddWithValue("@from", window.StartEpoch);
        command.Parameters.AddWithValue("@to", window.EndEpoch);

        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            var statement = reader.Handle!;
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var bucketEpoch = window.Floor(raw.sqlite3_column_int64(statement, 0));
                var appName = reader.GetString(1);
                var totals = ReadRowTotals(reader, statement, offset: 2);
                data.Add(appName, bucketEpoch, totals);
            }
        }

        foreach (var delta in aggregator.SnapshotProjectLiveDeltas(projectId, window.StartEpoch, window.EndEpoch))
        {
            data.Add(delta.Key.App, window.Floor(delta.Key.MinuteEpoch), delta.Totals);
        }

        return data;
    }

    private static AppMetricTotals ReadRowTotals(SqliteDataReader reader, sqlite3_stmt statement, int offset)
    {
        var totals = new AppMetricTotals
        {
            Requests = raw.sqlite3_column_int64(statement, offset),
            ErrorsClient = raw.sqlite3_column_int64(statement, offset + 1),
            ErrorsServer = raw.sqlite3_column_int64(statement, offset + 2),
            ErrorsTimeout = raw.sqlite3_column_int64(statement, offset + 3),
            ErrorsLimit = raw.sqlite3_column_int64(statement, offset + 4),
            ErrorsFault = raw.sqlite3_column_int64(statement, offset + 5),
            ErrorsOther = raw.sqlite3_column_int64(statement, offset + 6),
            DurationSumUs = raw.sqlite3_column_int64(statement, offset + 7),
            MaxDurationUs = raw.sqlite3_column_int64(statement, offset + 8),
            ProcessorUs = raw.sqlite3_column_int64(statement, offset + 9),
            BytesIn = raw.sqlite3_column_int64(statement, offset + 10),
            BytesOut = raw.sqlite3_column_int64(statement, offset + 11),
            PeakActiveStreams = raw.sqlite3_column_int64(statement, offset + 12),
            PeakActiveSockets = raw.sqlite3_column_int64(statement, offset + 13),
            BackgroundRuns = raw.sqlite3_column_int64(statement, offset + 14),
            BackgroundFailures = raw.sqlite3_column_int64(statement, offset + 15),
            DeadLetters = raw.sqlite3_column_int64(statement, offset + 16),
        };
        var histCol = offset + 17;
        if (!reader.IsDBNull(histCol))
        {
            var blob = raw.sqlite3_column_blob(statement, histCol);
            AppDurationHistogram.DecodeSparseInto(blob, totals.Histogram);
        }

        return totals;
    }
}
