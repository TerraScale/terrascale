using Microsoft.Data.Sqlite;

namespace TerraScale.Server.Features.Analytics;

public readonly record struct RollupCell(string Database, string EndpointGroup, MetricTotals Totals);

public sealed record RollupHour(long BucketEpoch, IReadOnlyList<RollupCell> Cells);

public sealed record ClosedRollup(string ProjectId, long Step, long BucketEpoch, long Version, IReadOnlyList<RollupHour> Hours);

public readonly record struct PublishBacklog(IReadOnlyList<ClosedRollup> Rollups);

public readonly union PublishBacklogOutcome(PublishBacklog, AnalyticsStorageFailure);

public readonly record struct OldestDirty(long? Hour, long? Day);

public readonly union OldestDirtyOutcome(OldestDirty, AnalyticsStorageFailure);

public sealed partial class AnalyticsStore
{
    public const long HourStep = 3600;

    public const long DayStep = 86400;

    private const string DirtyTable = "rollup_dirty";

    private long _flushSequence;

    private const string DirtyTableSql =
        """
        CREATE TABLE IF NOT EXISTS rollup_dirty (
            project_id TEXT NOT NULL,
            step INTEGER NOT NULL,
            bucket_epoch INTEGER NOT NULL,
            version INTEGER NOT NULL DEFAULT 1,
            PRIMARY KEY (project_id, step, bucket_epoch)
        ) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS ix_rollup_dirty_bucket ON rollup_dirty (bucket_epoch);
        """;

    private const string ClosedFilter = "(step = 3600 AND bucket_epoch < @closed) OR (step = 86400 AND bucket_epoch < @closedDay)";

    public async ValueTask<PublishBacklogOutcome> ReadPublishBacklogAsync(long closedBefore, int limit, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await ExecuteAsync<PublishBacklogOutcome>(
                async (conn, ct) =>
                {
                    var dirty = new List<(string Project, long Step, long Bucket, long Version)>();
                    await using (var list = conn.CreateCommand())
                    {
                        list.CommandText = $"SELECT project_id, step, bucket_epoch, version FROM {DirtyTable} WHERE {ClosedFilter} ORDER BY bucket_epoch + step, step, project_id LIMIT @limit;";
                        list.Parameters.AddWithValue("@closed", closedBefore);
                        list.Parameters.AddWithValue("@closedDay", AnalyticsWindow.Floor(closedBefore, DayStep));
                        list.Parameters.AddWithValue("@limit", Math.Max(1, limit));
                        await using var reader = await list.ExecuteReaderAsync(ct);
                        while (await reader.ReadAsync(ct))
                        {
                            dirty.Add((reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3)));
                        }
                    }

                    var rollups = new List<ClosedRollup>(dirty.Count);
                    foreach (var (project, step, bucket, version) in dirty)
                    {
                        rollups.Add(new ClosedRollup(project, step, bucket, version, await ReadHoursAsync(conn, project, bucket, step, ct)));
                    }

                    return new PublishBacklog(rollups);
                },
                static failure => failure,
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask<OldestDirtyOutcome> OldestDirtyAsync(long closedBefore, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await ExecuteAsync<OldestDirtyOutcome>(
                async (conn, ct) =>
                {
                    await using var command = conn.CreateCommand();
                    command.CommandText =
                        $"""
                        SELECT (SELECT MIN(bucket_epoch) FROM {DirtyTable} WHERE step = 3600 AND bucket_epoch < @closed),
                            (SELECT MIN(bucket_epoch) FROM {DirtyTable} WHERE step = 86400 AND bucket_epoch < @closedDay);
                        """;
                    command.Parameters.AddWithValue("@closed", closedBefore);
                    command.Parameters.AddWithValue("@closedDay", AnalyticsWindow.Floor(closedBefore, DayStep));
                    await using var reader = await command.ExecuteReaderAsync(ct);
                    return await reader.ReadAsync(ct)
                        ? new OldestDirty(reader.IsDBNull(0) ? null : reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetInt64(1))
                        : new OldestDirty(null, null);
                },
                static failure => failure,
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask<AnalyticsFlushOutcome> CompletePublishedAsync(IReadOnlyList<ClosedRollup> published, CancellationToken cancellationToken)
    {
        if (published.Count == 0)
        {
            return new AnalyticsFlushed(0, 0, new Dictionary<string, long>(StringComparer.Ordinal));
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await ExecuteAsync<AnalyticsFlushOutcome>(
                async (conn, ct) =>
                {
                    await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct);
                    await using var command = conn.CreateCommand();
                    command.Transaction = tx;
                    command.CommandText = $"DELETE FROM {DirtyTable} WHERE project_id = @project AND step = @step AND bucket_epoch = @bucket AND version = @version;";
                    var project = command.Parameters.Add(new SqliteParameter("@project", string.Empty));
                    var step = command.Parameters.Add(new SqliteParameter("@step", 0L));
                    var bucket = command.Parameters.Add(new SqliteParameter("@bucket", 0L));
                    var version = command.Parameters.Add(new SqliteParameter("@version", 0L));
                    var removed = 0;
                    foreach (var rollup in published)
                    {
                        project.Value = rollup.ProjectId;
                        step.Value = rollup.Step;
                        bucket.Value = rollup.BucketEpoch;
                        version.Value = rollup.Version;
                        removed += await command.ExecuteNonQueryAsync(ct);
                    }

                    await tx.CommitAsync(ct);
                    return new AnalyticsFlushed(removed, 0, new Dictionary<string, long>(StringComparer.Ordinal));
                },
                static failure => failure,
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask<AnalyticsFlushOutcome> MarkUnpublishedAsync(long hoursFrom, long daysFrom, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await ExecuteAsync<AnalyticsFlushOutcome>(
                async (conn, ct) =>
                {
                    await using var command = conn.CreateCommand();
                    command.CommandText =
                        $"""
                        INSERT OR IGNORE INTO {DirtyTable} (project_id, step, bucket_epoch, version)
                            SELECT DISTINCT project_id, 3600, bucket_epoch, 1 FROM {AnalyticsWindow.HourTable} WHERE bucket_epoch >= @hours;
                        INSERT OR IGNORE INTO {DirtyTable} (project_id, step, bucket_epoch, version)
                            SELECT DISTINCT project_id, 86400, bucket_epoch - (bucket_epoch % 86400), 1 FROM {AnalyticsWindow.HourTable} WHERE bucket_epoch >= @days;
                        """;
                    command.Parameters.AddWithValue("@hours", hoursFrom);
                    command.Parameters.AddWithValue("@days", daysFrom);
                    var marked = await command.ExecuteNonQueryAsync(ct);
                    return new AnalyticsFlushed(marked, 0, new Dictionary<string, long>(StringComparer.Ordinal));
                },
                static failure => failure,
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask<MetricsRollupOutcome> LocalRollupAsync(
        string projectId,
        AnalyticsWindow window,
        string? database,
        CancellationToken cancellationToken)
    {
        var sequence = Volatile.Read(ref _flushSequence);
        if ((sequence & 1) == 0)
        {
            var persisted = await ReadAsync<MetricsRollupOutcome>(
                async (conn, ct) => await ReadRollupAsync(conn, projectId, window, database, ct),
                static failure => failure,
                cancellationToken);
            var live = aggregator.SnapshotLiveDeltas(projectId, database, window.StartEpoch, window.EndEpoch);
            if (Volatile.Read(ref _flushSequence) == sequence)
            {
                return WithLive(persisted, live);
            }
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var persisted = await ExecuteAsync<MetricsRollupOutcome>(
                async (conn, ct) => await ReadRollupAsync(conn, projectId, window, database, ct),
                static failure => failure,
                cancellationToken);
            return WithLive(persisted, aggregator.SnapshotLiveDeltas(projectId, database, window.StartEpoch, window.EndEpoch));
        }
        finally
        {
            _gate.Release();
        }
    }

    private static MetricsRollupOutcome WithLive(MetricsRollupOutcome persisted, IReadOnlyList<MetricDelta> live) =>
        persisted switch
        {
            MetricsRollup rollup => MergeLive(rollup, live),
            AnalyticsStorageFailure failure => failure,
        };

    private static async Task MarkDirtyAsync(SqliteConnection conn, SqliteTransaction tx, IReadOnlyList<MetricDelta> deltas, CancellationToken cancellationToken)
    {
        var buckets = new HashSet<(string Project, long Step, long Bucket)>();
        for (var i = 0; i < deltas.Count; i++)
        {
            buckets.Add((deltas[i].Key.ProjectId, HourStep, AnalyticsWindow.Floor(deltas[i].Key.MinuteEpoch, HourStep)));
            buckets.Add((deltas[i].Key.ProjectId, DayStep, AnalyticsWindow.Floor(deltas[i].Key.MinuteEpoch, DayStep)));
        }

        if (buckets.Count == 0)
        {
            return;
        }

        await using var command = conn.CreateCommand();
        command.Transaction = tx;
        command.CommandText =
            $"""
            INSERT INTO {DirtyTable} (project_id, step, bucket_epoch, version) VALUES (@project, @step, @bucket, 1)
            ON CONFLICT(project_id, step, bucket_epoch) DO UPDATE SET version = version + 1;
            """;
        var project = command.Parameters.Add(new SqliteParameter("@project", string.Empty));
        var step = command.Parameters.Add(new SqliteParameter("@step", 0L));
        var bucket = command.Parameters.Add(new SqliteParameter("@bucket", 0L));
        foreach (var (projectId, size, start) in buckets)
        {
            project.Value = projectId;
            step.Value = size;
            bucket.Value = start;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    private static async Task<IReadOnlyList<RollupHour>> ReadHoursAsync(SqliteConnection conn, string projectId, long bucket, long step, CancellationToken cancellationToken)
    {
        await using var command = conn.CreateCommand();
        command.CommandText =
            $"""
            SELECT bucket_epoch, database_key, endpoint_group, SUM(requests), SUM(status_2xx), SUM(status_4xx), SUM(status_5xx),
                SUM(bytes_in), SUM(bytes_out), SUM(latency_sum_us), MAX(max_latency_us), {HistogramSums}
            FROM {AnalyticsWindow.HourTable}
            WHERE project_id = @project AND bucket_epoch >= @bucket AND bucket_epoch < @end
            GROUP BY bucket_epoch, database_key, endpoint_group
            ORDER BY bucket_epoch, database_key, endpoint_group;
            """;
        command.Parameters.AddWithValue("@project", projectId);
        command.Parameters.AddWithValue("@bucket", bucket);
        command.Parameters.AddWithValue("@end", bucket + step);
        var hours = new List<RollupHour>();
        List<RollupCell>? cells = null;
        var current = long.MinValue;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var hour = reader.GetInt64(0);
            if (cells is null || hour != current)
            {
                cells = [];
                current = hour;
                hours.Add(new RollupHour(hour, cells));
            }

            var values = new long[RollupValues.Length];
            for (var i = 0; i < values.Length; i++)
            {
                values[i] = reader.GetInt64(3 + i);
            }

            if (RollupValues.ToTotals(values) is { IsEmpty: false } totals)
            {
                cells.Add(new RollupCell(reader.GetString(1), reader.GetString(2), totals));
            }
        }

        return hours;
    }

    private async ValueTask<int> PruneDirtyAsync(long cutoff, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await ExecuteAsync(
                async (conn, ct) =>
                {
                    await using var command = conn.CreateCommand();
                    command.CommandText = $"DELETE FROM {DirtyTable} WHERE bucket_epoch < @cutoff;";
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
    }
}

public static class RollupValues
{
    public const int Required = 8;

    public const int Length = Required + MetricTotals.HistogramBuckets;

    public static long[] FromTotals(MetricTotals totals)
    {
        ArgumentNullException.ThrowIfNull(totals);
        var values = new long[Length];
        values[0] = totals.Requests;
        values[1] = totals.Status2xx;
        values[2] = totals.Status4xx;
        values[3] = totals.Status5xx;
        values[4] = totals.BytesIn;
        values[5] = totals.BytesOut;
        values[6] = totals.LatencySumUs;
        values[7] = totals.MaxLatencyUs;
        Array.Copy(totals.Histogram, 0, values, 8, MetricTotals.HistogramBuckets);
        return values;
    }

    public static MetricTotals? ToTotals(IReadOnlyList<long> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.Count < Required)
        {
            return null;
        }

        var totals = new MetricTotals
        {
            Requests = values[0],
            Status2xx = values[1],
            Status4xx = values[2],
            Status5xx = values[3],
            BytesIn = values[4],
            BytesOut = values[5],
            LatencySumUs = values[6],
            MaxLatencyUs = values[7],
        };
        for (var i = 0; i < MetricTotals.HistogramBuckets && 8 + i < values.Count; i++)
        {
            totals.Histogram[i] = values[8 + i];
        }

        return totals;
    }
}
