using System.Globalization;
using Microsoft.Data.Sqlite;

namespace TerraScale.Server.Features.Analytics;

public readonly record struct DatabaseTrafficSummary(long Requests, long Errors);

public readonly record struct AnalyticsDirectorySkipped;

public readonly union DatabaseDirectoryMetricsOutcome(
    IReadOnlyDictionary<string, DatabaseTrafficSummary>,
    AnalyticsDirectorySkipped,
    AnalyticsStorageFailure);

public sealed partial class AnalyticsStore
{
    public const int MaxDirectoryMetricsBatch = 100;

    private const int DirectoryWindowHours = 24;

    private const int DirectoryQueryTimeoutSeconds = 1;

    private static readonly TimeSpan DirectorySlotTimeout = TimeSpan.FromMilliseconds(25);

    private static readonly IReadOnlyDictionary<string, DatabaseTrafficSummary> EmptyDirectoryTraffic =
        new Dictionary<string, DatabaseTrafficSummary>(0, StringComparer.Ordinal);

    private static readonly string BucketEpochPlaceholders = string.Join(
        ", ",
        Enumerable.Range(0, DirectoryWindowHours).Select(static i => string.Create(CultureInfo.InvariantCulture, $"@b{i}")));

    public async ValueTask<DatabaseDirectoryMetricsOutcome> BatchDatabaseTraffic24hAsync(
        string projectId,
        IReadOnlyList<string> databaseNames,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectId);
        ArgumentNullException.ThrowIfNull(databaseNames);
        if (databaseNames.Count == 0)
        {
            return EmptyDirectoryTraffic;
        }

        if (databaseNames.Count > MaxDirectoryMetricsBatch || Volatile.Read(ref _disposed) != 0)
        {
            return new AnalyticsDirectorySkipped();
        }

        var uniqueNames = new List<string>(databaseNames.Count);
        var targetSet = new HashSet<string>(databaseNames.Count, StringComparer.Ordinal);
        for (var i = 0; i < databaseNames.Count; i++)
        {
            var name = databaseNames[i];
            if (name is { Length: > 0 } && targetSet.Add(name))
            {
                uniqueNames.Add(name);
            }
        }

        if (uniqueNames.Count == 0)
        {
            return EmptyDirectoryTraffic;
        }

        var endEpoch = AnalyticsWindow.Floor(timeProvider.GetUtcNow().ToUnixTimeSeconds(), HourStep) + HourStep;
        var startEpoch = endEpoch - (HourStep * DirectoryWindowHours);

        if (Volatile.Read(ref _schemaReady) == 0)
        {
            if (!File.Exists(config.DatabasePath))
            {
                return AggregateLiveDirectoryTotals(projectId, uniqueNames, targetSet, startEpoch, endEpoch);
            }

            if (!await _gate.WaitAsync(DirectorySlotTimeout, cancellationToken))
            {
                return new AnalyticsDirectorySkipped();
            }

            try
            {
                if (Volatile.Read(ref _schemaReady) == 0)
                {
                    var ready = await ExecuteAsync(static (_, _) => Task.FromResult(true), static _ => false, cancellationToken);
                    if (!ready)
                    {
                        return new AnalyticsDirectorySkipped();
                    }

                    Volatile.Write(ref _schemaReady, 1);
                }
            }
            finally
            {
                _gate.Release();
            }
        }

        if (!await _readerSlots.WaitAsync(DirectorySlotTimeout, cancellationToken))
        {
            return new AnalyticsDirectorySkipped();
        }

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

            var result = await ReadConsistentDirectoryTotalsAsync(
                reader,
                projectId,
                uniqueNames,
                targetSet,
                startEpoch,
                endEpoch,
                cancellationToken);
            _readers.Add(reader);
            reader = null;
            return result;
        }
        catch (SqliteException ex)
        {
            return new AnalyticsStorageFailure($"Analytics directory read error {ex.SqliteErrorCode}: {ex.Message}");
        }
        catch (IOException ex)
        {
            return new AnalyticsStorageFailure($"Analytics directory I/O error: {ex.Message}");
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

    private async ValueTask<DatabaseDirectoryMetricsOutcome> ReadConsistentDirectoryTotalsAsync(
        RollupReader reader,
        string projectId,
        List<string> uniqueNames,
        HashSet<string> targetSet,
        long startEpoch,
        long endEpoch,
        CancellationToken cancellationToken)
    {
        var sequence = Volatile.Read(ref _flushSequence);
        if ((sequence & 1) == 0)
        {
            var snapshot = await QueryDirectoryTotalsAsync(
                reader,
                projectId,
                uniqueNames,
                targetSet,
                startEpoch,
                endEpoch,
                cancellationToken);
            if (Volatile.Read(ref _flushSequence) == sequence)
            {
                return snapshot;
            }
        }

        if (!await _gate.WaitAsync(DirectorySlotTimeout, cancellationToken))
        {
            return new AnalyticsDirectorySkipped();
        }

        try
        {
            return await QueryDirectoryTotalsAsync(
                reader,
                projectId,
                uniqueNames,
                targetSet,
                startEpoch,
                endEpoch,
                cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async ValueTask<Dictionary<string, DatabaseTrafficSummary>> QueryDirectoryTotalsAsync(
        RollupReader source,
        string projectId,
        List<string> uniqueNames,
        HashSet<string> targetSet,
        long startEpoch,
        long endEpoch,
        CancellationToken cancellationToken)
    {
        var totals = new Dictionary<string, DatabaseTrafficSummary>(uniqueNames.Count, StringComparer.Ordinal);
        for (var i = 0; i < uniqueNames.Count; i++)
        {
            totals[uniqueNames[i]] = default;
        }

        var command = source.DirectoryTraffic24hQuery(projectId, startEpoch, uniqueNames, DirectoryQueryTimeoutSeconds);
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var database = reader.GetString(0);
                var requests = reader.IsDBNull(1) ? 0L : reader.GetInt64(1);
                var errors = reader.IsDBNull(2) ? 0L : reader.GetInt64(2);
                totals[database] = new DatabaseTrafficSummary(requests, errors);
            }
        }

        AddLiveDirectoryDeltas(totals, projectId, uniqueNames, targetSet, startEpoch, endEpoch);
        return totals;
    }

    private Dictionary<string, DatabaseTrafficSummary> AggregateLiveDirectoryTotals(
        string projectId,
        List<string> uniqueNames,
        HashSet<string> targetSet,
        long startEpoch,
        long endEpoch)
    {
        var totals = new Dictionary<string, DatabaseTrafficSummary>(uniqueNames.Count, StringComparer.Ordinal);
        for (var i = 0; i < uniqueNames.Count; i++)
        {
            totals[uniqueNames[i]] = default;
        }

        AddLiveDirectoryDeltas(totals, projectId, uniqueNames, targetSet, startEpoch, endEpoch);
        return totals;
    }

    private void AddLiveDirectoryDeltas(
        Dictionary<string, DatabaseTrafficSummary> totals,
        string projectId,
        List<string> uniqueNames,
        HashSet<string> targetSet,
        long startEpoch,
        long endEpoch)
    {
        var databaseFilter = uniqueNames.Count == 1 ? uniqueNames[0] : null;
        foreach (var delta in aggregator.SnapshotLiveDeltas(projectId, databaseFilter, startEpoch, endEpoch))
        {
            var database = delta.Key.Database;
            if (databaseFilter is null && !targetSet.Contains(database))
            {
                continue;
            }

            var existing = totals.GetValueOrDefault(database);
            totals[database] = new DatabaseTrafficSummary(
                existing.Requests + delta.Totals.Requests,
                existing.Errors + delta.Totals.Errors);
        }
    }
}
