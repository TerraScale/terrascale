using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace TerraScale.Server.Features.Analytics;

public sealed class MetricsRollup(AnalyticsWindow window)
{
    private readonly Dictionary<long, MetricTotals> _series = [];
    private readonly Dictionary<long, MessagingTraffic> _messaging = [];
    private readonly Dictionary<string, MetricTotals> _endpoints = new(StringComparer.Ordinal);

    public AnalyticsWindow Window { get; } = window;

    public MetricTotals Totals { get; } = new();

    public IReadOnlyDictionary<long, MetricTotals> Series => _series;

    public IReadOnlyDictionary<string, MetricTotals> Endpoints => _endpoints;

    public long? NotRecordedThrough { get; private set; }

    public bool NotRecordedUndated { get; private set; }

    public long NamesSince { get; init; } = long.MaxValue;

    public long Now { get; init; } = long.MaxValue;

    internal void Add(long epoch, string endpoint, MetricTotals values)
    {
        AddBucket(epoch, values);
        AddEndpoint(endpoint, values);
        var group = endpoint.Length > 0 && endpoint[0] == EndpointNames.RoutePrefix
            ? EndpointNames.GroupInKey(endpoint)
            : endpoint.Length > 0 && endpoint[0] == EndpointNames.SummaryPrefix
                ? endpoint[1..]
                : endpoint;
        if (group is EndpointGroups.Queues or EndpointGroups.Realtime)
        {
            var queue = group == EndpointGroups.Queues;
            AddMessaging(Window.Floor(epoch), new MessagingTraffic(queue ? values.Requests : 0, queue ? 0 : values.Requests, values.Errors, values.BytesOut));
        }
        if (EndpointNames.IsLegacy(endpoint))
        {
            var latest = epoch < NamesSince ? Math.Min(NamesSince, Now) : Now;
            NoteNotRecorded(Math.Min(epoch + Window.StepSeconds, latest));
        }
    }

    internal MessagingTraffic? MessagingAt(long bucket) => _messaging.GetValueOrDefault(bucket);

    internal void AddMessaging(long bucket, MessagingTraffic traffic)
    {
        _messaging[bucket] = _messaging.TryGetValue(bucket, out var old)
            ? new MessagingTraffic(old.QueueRequests + traffic.QueueRequests, old.RealtimeRequests + traffic.RealtimeRequests,
                old.Errors + traffic.Errors, old.BytesOut + traffic.BytesOut)
            : traffic;
    }

    internal void NoteNotRecorded(long? through)
    {
        if (through is { } value)
        {
            NotRecordedThrough = Math.Max(NotRecordedThrough ?? value, value);
        }
        else
        {
            NotRecordedUndated = true;
        }
    }

    internal void AddBucket(long epoch, MetricTotals values)
    {
        Into(_series, Window.Floor(epoch)).Add(values);
        Totals.Add(values);
    }

    internal void AddEndpoint(string name, MetricTotals values) => Into(_endpoints, name).Add(values);

    internal void AddRollup(MetricsRollup rollup)
    {
        foreach (var (bucket, values) in rollup._series)
        {
            AddBucket(bucket, values);
        }

        foreach (var (bucket, traffic) in rollup._messaging)
        {
            AddMessaging(Window.Floor(bucket), traffic);
        }

        foreach (var (group, values) in rollup._endpoints)
        {
            AddEndpoint(group, values);
        }

        if (rollup.NotRecordedThrough is { } through)
        {
            NoteNotRecorded(through);
        }

        if (rollup.NotRecordedUndated)
        {
            NoteNotRecorded(null);
        }
    }

    private static MetricTotals Into<TKey>(Dictionary<TKey, MetricTotals> map, TKey key)
        where TKey : notnull
    {
        if (!map.TryGetValue(key, out var found))
        {
            map[key] = found = new MetricTotals();
        }

        return found;
    }
}

public readonly union MetricsRollupOutcome(MetricsRollup, AnalyticsStorageFailure);

public sealed partial class AnalyticsStore
{
    public const int MaxReaders = 4;

    private readonly SemaphoreSlim _readerSlots = new(MaxReaders, MaxReaders);
    private readonly ConcurrentBag<RollupReader> _readers = [];
    private int _schemaReady;

    public async ValueTask<MetricsRollupOutcome> LocalRollupAsync(
        string projectId,
        AnalyticsWindow window,
        string? database,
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

            var result = await ReadConsistentRollupAsync(reader, projectId, window, database, cancellationToken);
            _readers.Add(reader);
            reader = null;
            return result;
        }
        catch (SqliteException ex)
        {
            return new AnalyticsStorageFailure($"Analytics read error {ex.SqliteErrorCode}: {ex.Message}");
        }
        catch (IOException ex)
        {
            return new AnalyticsStorageFailure($"Analytics read I/O error: {ex.Message}");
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

    private async ValueTask<MetricsRollupOutcome> ReadConsistentRollupAsync(
        RollupReader reader,
        string projectId,
        AnalyticsWindow window,
        string? database,
        CancellationToken cancellationToken)
    {
        var sequence = Volatile.Read(ref _flushSequence);
        if ((sequence & 1) == 0)
        {
            var persisted = await ReadRollupAsync(reader, projectId, window, database, cancellationToken);
            if (Volatile.Read(ref _flushSequence) == sequence)
            {
                return persisted;
            }
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await ReadRollupAsync(reader, projectId, window, database, cancellationToken);
        }
        finally
        {
            _gate.Release();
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

    private async ValueTask<MetricsRollup> ReadRollupAsync(
        RollupReader source,
        string projectId,
        AnalyticsWindow window,
        string? database,
        CancellationToken cancellationToken)
    {
        var command = source.Query(projectId, window, database);
        var rollup = new MetricsRollup(window) { NamesSince = this.NamesSince, Now = timeProvider.GetUtcNow().ToUnixTimeSeconds() };
        MetricTotals? values = null;
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                values ??= new MetricTotals();
                ReadTotals(reader, 2, values);
                rollup.Add(reader.GetInt64(0), reader.GetString(1), values);
            }
        }

        foreach (var delta in aggregator.SnapshotLiveDeltas(projectId, database, window.StartEpoch, window.EndEpoch))
        {
            rollup.Add(delta.Key.MinuteEpoch, delta.Key.Endpoint, delta.Totals);
        }

        return rollup;
    }

    private static void ReadTotals(SqliteDataReader reader, int offset, MetricTotals values)
    {
        var statement = reader.Handle!;
        values.Requests = raw.sqlite3_column_int64(statement, offset);
        values.Status2xx = raw.sqlite3_column_int64(statement, offset + 1);
        values.Status4xx = raw.sqlite3_column_int64(statement, offset + 2);
        values.Status5xx = raw.sqlite3_column_int64(statement, offset + 3);
        values.BytesIn = raw.sqlite3_column_int64(statement, offset + 4);
        values.BytesOut = raw.sqlite3_column_int64(statement, offset + 5);
        values.LatencySumUs = raw.sqlite3_column_int64(statement, offset + 6);
        values.ClientClosed = raw.sqlite3_column_int64(statement, offset + 7 + MetricTotals.HistogramBuckets);
        values.MaxLatencyUs = raw.sqlite3_column_int64(statement, offset + 8 + MetricTotals.HistogramBuckets);
        for (var i = 0; i < MetricTotals.HistogramBuckets; i++)
        {
            values.Histogram[i] = raw.sqlite3_column_int64(statement, offset + 7 + i);
        }
    }

    private sealed class RollupReader(string connectionString) : IAsyncDisposable
    {
        private readonly Dictionary<(string Table, bool Daily, bool Filtered), SqliteCommand> _queries = [];
        private readonly Dictionary<int, SqliteCommand> _directoryQueries = [];

        public SqliteConnection Connection { get; } = new(connectionString);

        public SqliteCommand DirectoryTraffic24hQuery(
            string projectId,
            long startEpoch,
            List<string> uniqueNames,
            int timeoutSeconds)
        {
            var count = uniqueNames.Count;
            if (!_directoryQueries.TryGetValue(count, out var command))
            {
                _directoryQueries[count] = command = CreateDirectoryTraffic24hQuery(count, timeoutSeconds);
            }

            command.Parameters[0].Value = projectId;
            for (var i = 0; i < DirectoryWindowHours; i++)
            {
                command.Parameters[1 + i].Value = startEpoch + (i * HourStep);
            }

            for (var i = 0; i < count; i++)
            {
                command.Parameters[1 + DirectoryWindowHours + i].Value = uniqueNames[i];
            }

            return command;
        }

        private SqliteCommand CreateDirectoryTraffic24hQuery(int databaseCount, int timeoutSeconds)
        {
            var command = Connection.CreateCommand();
            command.CommandTimeout = timeoutSeconds;
            var sql = new System.Text.StringBuilder(256 + (databaseCount * 6));
            sql.Append("SELECT database_key, SUM(requests), SUM(status_4xx + status_5xx), SUM(status_5xx) FROM ")
                .Append(AnalyticsWindow.HourTable)
                .Append(" WHERE project_id = @project AND bucket_epoch IN (")
                .Append(BucketEpochPlaceholders)
                .Append(") AND database_key IN (");

            command.Parameters.Add("@project", SqliteType.Text);
            for (var i = 0; i < DirectoryWindowHours; i++)
            {
                command.Parameters.Add(
                    string.Create(System.Globalization.CultureInfo.InvariantCulture, $"@b{i}"),
                    SqliteType.Integer);
            }

            for (var i = 0; i < databaseCount; i++)
            {
                if (i > 0)
                {
                    sql.Append(", ");
                }

                var paramName = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"@d{i}");
                sql.Append(paramName);
                command.Parameters.Add(paramName, SqliteType.Text);
            }

            sql.Append(") GROUP BY database_key;");
            command.CommandText = sql.ToString();
            return command;
        }

        public SqliteCommand Query(string projectId, AnalyticsWindow window, string? database)
        {
            var key = (Table: window.Table, Daily: window.StepSeconds == DayStep, Filtered: database is not null);
            if (!_queries.TryGetValue(key, out var command))
            {
                _queries[key] = command = CreateQuery(key);
            }

            command.Parameters[0].Value = projectId;
            command.Parameters[1].Value = window.StartEpoch;
            command.Parameters[2].Value = window.EndEpoch;
            if (database is not null)
            {
                command.Parameters[3].Value = database;
            }

            return command;
        }

        private SqliteCommand CreateQuery((string Table, bool Daily, bool Filtered) key)
        {
            var command = Connection.CreateCommand();
            var bucket = key.Daily ? "m.bucket_epoch - (m.bucket_epoch % 86400)" : "m.bucket_epoch";
            var database = key.Filtered ? "AND m.database_key = @database" : string.Empty;
            var aggregate = key.Daily || !key.Filtered;
            var columns = aggregate ? AggregateColumns : string.Join(", ", SumColumns) + ", max_latency_us";
            var group = aggregate ? "GROUP BY 1, 2" : string.Empty;
            command.CommandText =
                $"""
                SELECT {bucket}, m.endpoint_group, {columns}
                FROM (
                    SELECT DISTINCT bucket_epoch FROM {key.Table}
                    WHERE project_id = @project AND bucket_epoch >= @from AND bucket_epoch < @to
                ) b
                CROSS JOIN {key.Table} m ON m.bucket_epoch = b.bucket_epoch AND m.project_id = @project {database}
                {group};
                """;
            command.Parameters.Add("@project", SqliteType.Text);
            command.Parameters.Add("@from", SqliteType.Integer);
            command.Parameters.Add("@to", SqliteType.Integer);
            if (key.Filtered)
            {
                command.Parameters.Add("@database", SqliteType.Text);
            }

            return command;
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var command in _queries.Values)
            {
                await command.DisposeAsync();
            }

            foreach (var command in _directoryQueries.Values)
            {
                await command.DisposeAsync();
            }

            await Connection.DisposeAsync();
        }
    }
}
