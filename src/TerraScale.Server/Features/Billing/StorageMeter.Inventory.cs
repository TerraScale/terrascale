using System.IO.Enumeration;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Storage;
using TerraScale.Server.Features.Backups;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public sealed partial class StorageMeter
{
    private readonly record struct DiskDatabaseKey(string ProjectId, string DatabaseName);

    private struct DiskFileTotals
    {
        public bool SeenFlat;
        public bool SeenSharded;
        public long FlatBytes;
        public long ShardedBytes;
    }

    private sealed record HotMeasurement(
        Dictionary<string, long> HotBytesByProject,
        Dictionary<string, List<string>> HotKeysByProject)
    {
        public static readonly HotMeasurement Empty = new(
            new Dictionary<string, long>(StringComparer.Ordinal),
            new Dictionary<string, List<string>>(StringComparer.Ordinal));
    }

    private readonly union HotMeasurementOutcome(HotMeasurement, BillingStorageError);

    private readonly struct ProjectMatchFilter
    {
        private readonly HashSet<string> _projects;
        private readonly string[]? _underscoreProjects;
        private readonly bool _includePlatform;

        public ProjectMatchFilter(string[] chunk)
        {
            _projects = new HashSet<string>(chunk, StringComparer.Ordinal);
            List<string>? underscores = null;
            var includePlatform = false;
            for (var i = 0; i < chunk.Length; i++)
            {
                var id = chunk[i];
                if (PlatformIdentity.IsPlatformProject(id))
                {
                    includePlatform = true;
                }

                if (id.Contains('_'))
                {
                    (underscores ??= []).Add(id);
                }
            }

            _underscoreProjects = underscores?.ToArray();
            _includePlatform = includePlatform;
        }

        public bool TryMatch(ReadOnlySpan<char> engineKey, out string projectId, out string databaseName)
        {
            if (_includePlatform)
            {
                if (engineKey.SequenceEqual(PlatformStorage.SystemDb))
                {
                    projectId = PlatformIdentity.ProjectId;
                    databaseName = PlatformIdentity.SystemDatabaseName;
                    return true;
                }

                if (PlatformStorage.IsSplit && engineKey.SequenceEqual(PlatformStorage.AuthDbKey))
                {
                    projectId = PlatformIdentity.ProjectId;
                    databaseName = PlatformIdentity.AuthDatabaseName;
                    return true;
                }

                if (PlatformStorage.IsSplit && engineKey.SequenceEqual(PlatformStorage.DashboardDbKey))
                {
                    projectId = PlatformIdentity.ProjectId;
                    databaseName = PlatformIdentity.DashboardDatabaseName;
                    return true;
                }
            }

            if (engineKey.Length > 3 && engineKey[0] == 'p' && engineKey[1] == '_')
            {
                var rest = engineKey[2..];
                var sep = rest.IndexOf('_');
                if (sep > 0 && sep + 1 < rest.Length)
                {
                    var lookup = _projects.GetAlternateLookup<ReadOnlySpan<char>>();
                    if (lookup.TryGetValue(rest[..sep], out var matched))
                    {
                        var candidateName = rest[(sep + 1)..].ToString();
                        if (engineKey.SequenceEqual(SystemStore.ResolveEngineKey(matched, candidateName)))
                        {
                            projectId = matched;
                            databaseName = candidateName;
                            return true;
                        }
                    }
                }

                if (_underscoreProjects is { } prefixed)
                {
                    for (var i = 0; i < prefixed.Length; i++)
                    {
                        var candidate = prefixed[i];
                        if (rest.Length > candidate.Length + 1
                            && rest.StartsWith(candidate, StringComparison.Ordinal)
                            && rest[candidate.Length] == '_')
                        {
                            var candidateName = rest[(candidate.Length + 1)..].ToString();
                            if (engineKey.SequenceEqual(SystemStore.ResolveEngineKey(candidate, candidateName)))
                            {
                                projectId = candidate;
                                databaseName = candidateName;
                                return true;
                            }
                        }
                    }
                }
            }

            projectId = string.Empty;
            databaseName = string.Empty;
            return false;
        }
    }

    private async ValueTask<CountMapOutcome> MeasureBackupBytesAsync(string[] chunk, CancellationToken cancellationToken)
    {
        var totals = new Dictionary<string, long>(chunk.Length, StringComparer.Ordinal);
        List<string>? missing = null;
        for (var i = 0; i < chunk.Length; i++)
        {
            var id = chunk[i];
            if (_backupBytes.TryGet(id, string.Empty, out var cached))
            {
                totals[id] = cached;
            }
            else
            {
                (missing ??= new List<string>(chunk.Length)).Add(id);
            }
        }

        if (missing is null)
        {
            return totals;
        }

        var ticket = _backupBytes.BeginLoad(missing);
        var loaded = false;
        try
        {
            var res = await GroupedSumAsync(
                BackupStore.BackupsCollection,
                new FilterNode(FilterOperator.And, Children: [ProjectFilter(missing), CompletedBackupFilter]),
                "compressed_bytes",
                cancellationToken);
            if (res is BillingStorageError failure)
            {
                return failure;
            }

            var rows = res switch
            {
                IReadOnlyDictionary<string, JsonElement>[] found => found,
                BillingStorageError => Array.Empty<IReadOnlyDictionary<string, JsonElement>>(),
            };
            var measured = SumByProject(rows);
            _backupBytes.CompleteLoad(ticket, string.Empty, id => measured.GetValueOrDefault(id));
            loaded = true;
            for (var i = 0; i < missing.Count; i++)
            {
                var id = missing[i];
                totals[id] = measured.GetValueOrDefault(id);
            }

            return totals;
        }
        finally
        {
            if (!loaded)
            {
                _backupBytes.AbortLoad(ticket);
            }
        }
    }

    private async ValueTask<CountMapOutcome> MeasureDatabaseCountsAsync(
        string[] chunk,
        (string Region, bool Primary)? region,
        string regionKey,
        CancellationToken cancellationToken)
    {
        var counts = new Dictionary<string, long>(chunk.Length, StringComparer.Ordinal);
        List<string>? missing = null;
        for (var i = 0; i < chunk.Length; i++)
        {
            var id = chunk[i];
            if (region is null && _databaseCounters.TryGetTotal(id, out var exact))
            {
                counts[id] = exact;
            }
            else if (_databaseCounts.TryGet(id, regionKey, out var cached))
            {
                counts[id] = cached;
            }
            else
            {
                (missing ??= []).Add(id);
            }
        }

        if (missing is null)
        {
            return counts;
        }

        if (region is null && missing.Count == 1)
        {
            var singleId = missing[0];
            return await _databaseCounters.GetTotalDatabasesAsync(singleId, cancellationToken) switch
            {
                long total => SetSingleCount(counts, singleId, total),
                BillingStorageError failure => failure,
            };
        }

        var ticket = _databaseCounts.BeginLoad(missing);
        var completed = false;
        try
        {
            var computed = region is { } sample
                ? await CountRegionalDatabasesAsync(missing, sample, cancellationToken)
                : await CountAllDatabasesAsync(missing, cancellationToken);
            return computed switch
            {
                Dictionary<string, long> fresh => StoreDatabaseCounts(ticket, missing, fresh, counts, regionKey, out completed),
                BillingStorageError failure => failure,
            };
        }
        finally
        {
            if (!completed)
            {
                _databaseCounts.AbortLoad(ticket);
            }
        }
    }

    private static Dictionary<string, long> SetSingleCount(Dictionary<string, long> counts, string projectId, long total)
    {
        counts[projectId] = total;
        return counts;
    }

    private Dictionary<string, long> StoreDatabaseCounts(
        ScopedLoadTicket ticket,
        List<string> missing,
        Dictionary<string, long> fresh,
        Dictionary<string, long> counts,
        string regionKey,
        out bool completed)
    {
        for (var i = 0; i < missing.Count; i++)
        {
            var id = missing[i];
            counts[id] = fresh.GetValueOrDefault(id);
        }

        _databaseCounts.CompleteLoad(ticket, regionKey, id => fresh.GetValueOrDefault(id));
        completed = true;
        return counts;
    }

    private async ValueTask<CountMapOutcome> CountAllDatabasesAsync(List<string> projectIds, CancellationToken cancellationToken)
    {
        var res = await _engine.AggregateAsync(
            Db,
            DatabasesCol,
            new AggregateRequest(
                Where: ProjectFilter(projectIds),
                GroupBy: ["project_id"],
                Metrics: [new AggregateMetric("total", AggregateFunction.Count)]),
            cancellationToken);
        return res switch
        {
            AggregateResponse r => SumByProject(r.Rows),
            CollectionNotFound nf => new BillingStorageError($"Collection '{nf.Name}' not found."),
            EngineValidationFailure v => new BillingStorageError(v.Message),
            StorageFailure s => new BillingStorageError(s.Detail),
        };
    }

    private async ValueTask<CountMapOutcome> CountRegionalDatabasesAsync(
        List<string> projectIds,
        (string Region, bool Primary) sample,
        CancellationToken cancellationToken)
    {
        var res = await _engine.AggregateAsync(
            Db,
            DatabasesCol,
            new AggregateRequest(
                Where: ProjectFilter(projectIds),
                GroupBy: ["project_id", "regions"],
                Metrics: [new AggregateMetric("total", AggregateFunction.Count)]),
            cancellationToken);
        return res switch
        {
            AggregateResponse r => SumRegionalRows(r.Rows, sample),
            CollectionNotFound nf => new BillingStorageError($"Collection '{nf.Name}' not found."),
            EngineValidationFailure => await CountRegionalDatabasesByScanAsync(projectIds, sample, cancellationToken),
            StorageFailure s => new BillingStorageError(s.Detail),
        };
    }

    private async ValueTask<CountMapOutcome> CountRegionalDatabasesByScanAsync(
        List<string> projectIds,
        (string Region, bool Primary) sample,
        CancellationToken cancellationToken)
    {
        var counts = new Dictionary<string, long>(projectIds.Count, StringComparer.Ordinal);
        var request = new QueryRequest(
            Where: ProjectFilter(projectIds),
            Sort: SortById,
            Select: ["project_id", "regions"],
            Limit: PageSize,
            IncludeTotal: false);
        string? cursor = null;
        do
        {
            var page = await _engine.QueryAsync(Db, DatabasesCol, request with { Cursor = cursor }, cancellationToken);
            cursor = null;
            BillingStorageError? failure = page switch
            {
                QueryResponse response => AccumulateRegionalCounts(response, sample, counts, out cursor),
                CollectionNotFound nf => new BillingStorageError($"Collection '{nf.Name}' not found."),
                EngineValidationFailure v => new BillingStorageError(v.Message),
                StorageFailure s => new BillingStorageError(s.Detail),
            };
            if (failure is { } failed)
            {
                return failed;
            }
        }
        while (cursor is not null);

        return counts;
    }

    private static BillingStorageError? AccumulateRegionalCounts(
        QueryResponse response,
        (string Region, bool Primary) sample,
        Dictionary<string, long> counts,
        out string? cursor)
    {
        cursor = response.Items.Count < PageSize ? null : response.NextCursor;
        for (var i = 0; i < response.Items.Count; i++)
        {
            var doc = response.Items[i];
            if (!MatchesRegion(doc.Data, sample))
            {
                continue;
            }

            var projectId = SystemDocuments.ReadRequiredString(doc, "project_id");
            counts[projectId] = counts.GetValueOrDefault(projectId) + 1;
        }

        return null;
    }

    private async ValueTask<HotMeasurementOutcome> MeasureHotDatabasesAsync(
        string[] chunk,
        long expectedCount,
        (string Region, bool Primary)? region,
        CancellationToken cancellationToken)
    {
        if (expectedCount <= 0)
        {
            return HotMeasurement.Empty;
        }

        const int directLookupLimit = 128;
        if (expectedCount <= directLookupLimit)
        {
            var request = new QueryRequest(
                Where: ProjectFilter(chunk),
                Select: region is null ? ["project_id", "name"] : ["project_id", "name", "regions"],
                Limit: directLookupLimit + 1,
                IncludeTotal: false);
            return await _engine.QueryAsync(Db, DatabasesCol, request, cancellationToken) switch
            {
                QueryResponse { Items.Count: <= directLookupLimit, NextCursor: null } small => MeasureKnownFiles(small.Items, region, cancellationToken),
                QueryResponse => await MeasureDiskInventoryAsync(chunk, region, cancellationToken),
                CollectionNotFound nf => new BillingStorageError($"Collection '{nf.Name}' not found."),
                EngineValidationFailure invalid => new BillingStorageError(invalid.Message),
                StorageFailure failure => new BillingStorageError(failure.Detail),
            };
        }

        return await MeasureDiskInventoryAsync(chunk, region, cancellationToken);
    }

    private async ValueTask<HotMeasurementOutcome> MeasureDiskInventoryAsync(
        string[] chunk,
        (string Region, bool Primary)? region,
        CancellationToken cancellationToken)
    {
        var diskCandidates = ScanDiskForProjects(chunk);
        if (diskCandidates.Count == 0)
        {
            return HotMeasurement.Empty;
        }

        var byProject = new Dictionary<string, Dictionary<string, long>>(StringComparer.Ordinal);
        foreach (var (key, bytes) in diskCandidates)
        {
            if (bytes <= 0)
            {
                continue;
            }

            if (!byProject.TryGetValue(key.ProjectId, out var projectMap))
            {
                projectMap = new Dictionary<string, long>(StringComparer.Ordinal);
                byProject[key.ProjectId] = projectMap;
            }

            projectMap[key.DatabaseName] = bytes;
        }

        if (byProject.Count == 0)
        {
            return HotMeasurement.Empty;
        }

        var hotBytes = new Dictionary<string, long>(byProject.Count, StringComparer.Ordinal);
        var hotKeys = new Dictionary<string, List<string>>(byProject.Count, StringComparer.Ordinal);
        string[] select = region is null ? ["name"] : ["name", "regions"];

        foreach (var (projectId, nameToBytes) in byProject)
        {
            var names = nameToBytes.Keys.ToArray();
            var verifiedBytes = 0L;
            List<string>? verifiedKeys = null;

            foreach (var batch in names.Chunk(QueryLimits.MaxInValues))
            {
                var filter = new FilterNode(
                    FilterOperator.And,
                    Children: [Eq("project_id", projectId), InStrings("name", batch)]);
                var res = await _engine.QueryAsync(
                    Db,
                    DatabasesCol,
                    new QueryRequest(Where: filter, Select: select, Limit: batch.Length, IncludeTotal: false),
                    cancellationToken);
                var failure = res switch
                {
                    QueryResponse response => CollectHotMatches(projectId, response.Items, nameToBytes, region, ref verifiedBytes, ref verifiedKeys),
                    CollectionNotFound nf => new BillingStorageError($"Collection '{nf.Name}' not found."),
                    EngineValidationFailure v => new BillingStorageError(v.Message),
                    StorageFailure s => new BillingStorageError(s.Detail),
                };
                if (failure is { } failed)
                {
                    return failed;
                }
            }

            if (verifiedBytes > 0)
            {
                hotBytes[projectId] = verifiedBytes;
            }

            if (verifiedKeys is not null)
            {
                hotKeys[projectId] = verifiedKeys;
            }
        }

        return new HotMeasurement(hotBytes, hotKeys);
    }

    private HotMeasurement MeasureKnownFiles(
        IReadOnlyList<StoredDocument> databases,
        (string Region, bool Primary)? region,
        CancellationToken cancellationToken)
    {
        var totals = new Dictionary<string, long>(StringComparer.Ordinal);
        var keys = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var database in databases)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (region is { } sample && !MatchesRegion(database.Data, sample))
            {
                continue;
            }

            var project = SystemDocuments.ReadRequiredString(database, "project_id");
            var name = SystemDocuments.ReadRequiredString(database, "name");
            var key = SystemStore.ResolveEngineKey(project, name);
            var bytes = DatabaseFileBytes(_engine.ResolveDatabasePath(key));
            if (bytes <= 0)
            {
                continue;
            }

            totals[project] = totals.GetValueOrDefault(project) + bytes;
            if (!keys.TryGetValue(project, out var projectKeys))
            {
                projectKeys = [];
                keys.Add(project, projectKeys);
            }

            projectKeys.Add(key);
        }

        return new HotMeasurement(totals, keys);
    }

    private static BillingStorageError? CollectHotMatches(
        string projectId,
        IReadOnlyList<StoredDocument> items,
        Dictionary<string, long> nameToBytes,
        (string Region, bool Primary)? region,
        ref long verifiedBytes,
        ref List<string>? verifiedKeys)
    {
        for (var i = 0; i < items.Count; i++)
        {
            var doc = items[i];
            if (region is { } sample && !MatchesRegion(doc.Data, sample))
            {
                continue;
            }

            var name = SystemDocuments.ReadRequiredString(doc, "name");
            if (nameToBytes.TryGetValue(name, out var bytes) && bytes > 0)
            {
                verifiedBytes += bytes;
                (verifiedKeys ??= []).Add(SystemStore.ResolveEngineKey(projectId, name));
            }
        }

        return null;
    }

    private Dictionary<DiskDatabaseKey, long> ScanDiskForProjects(string[] chunk)
    {
        var result = new Dictionary<DiskDatabaseKey, long>();
        if (string.IsNullOrEmpty(_databasesDirectory) || !Directory.Exists(_databasesDirectory))
        {
            return result;
        }

        var filter = new ProjectMatchFilter(chunk);
        var totals = new Dictionary<DiskDatabaseKey, DiskFileTotals>();

        ScanDatabaseDirectory(_databasesDirectory, sharded: false, filter, totals);

        try
        {
            foreach (var level1 in Directory.EnumerateDirectories(_databasesDirectory))
            {
                if (!IsShardDirectory(level1))
                {
                    continue;
                }

                try
                {
                    foreach (var level2 in Directory.EnumerateDirectories(level1))
                    {
                        if (!IsShardDirectory(level2))
                        {
                            continue;
                        }

                        ScanDatabaseDirectory(level2, sharded: true, filter, totals);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        foreach (var (key, entry) in totals)
        {
            long bytes;
            if (entry.SeenFlat && entry.SeenSharded)
            {
                var engineKey = SystemStore.ResolveEngineKey(key.ProjectId, key.DatabaseName);
                bytes = DatabaseFileBytes(_engine.ResolveDatabasePath(engineKey));
            }
            else
            {
                bytes = entry.SeenSharded ? entry.ShardedBytes : entry.FlatBytes;
            }

            if (bytes > 0)
            {
                result[key] = bytes;
            }
        }

        return result;
    }

    private static void ScanDatabaseDirectory(
        string directory,
        bool sharded,
        ProjectMatchFilter filter,
        Dictionary<DiskDatabaseKey, DiskFileTotals> totals)
    {
        try
        {
            var enumerable = new FileSystemEnumerable<byte>(
                directory,
                static (ref FileSystemEntry _) => 0,
                new EnumerationOptions
                {
                    IgnoreInaccessible = true,
                    RecurseSubdirectories = false,
                    ReturnSpecialDirectories = false,
                })
            {
                ShouldIncludePredicate = (ref FileSystemEntry entry) =>
                {
                    if (entry.IsDirectory)
                    {
                        return false;
                    }

                    var fileName = entry.FileName;
                    ReadOnlySpan<char> engineKey;
                    if (fileName.EndsWith(".db", StringComparison.Ordinal))
                    {
                        engineKey = fileName[..^3];
                    }
                    else if (fileName.EndsWith(".db-wal", StringComparison.Ordinal))
                    {
                        engineKey = fileName[..^7];
                    }
                    else
                    {
                        return false;
                    }

                    if (!filter.TryMatch(engineKey, out var projectId, out var databaseName))
                    {
                        return false;
                    }

                    long length;
                    try
                    {
                        length = entry.Length;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        return false;
                    }

                    var key = new DiskDatabaseKey(projectId, databaseName);
                    totals.TryGetValue(key, out var current);
                    if (sharded)
                    {
                        current.SeenSharded = true;
                        current.ShardedBytes += length;
                    }
                    else
                    {
                        current.SeenFlat = true;
                        current.FlatBytes += length;
                    }

                    totals[key] = current;
                    return false;
                },
            };

            foreach (var _ in enumerable)
            {
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static bool IsShardDirectory(string path)
    {
        var name = Path.GetFileName(path);
        return name.Length == 2 && char.IsAsciiHexDigitLower(name[0]) && char.IsAsciiHexDigitLower(name[1]);
    }

    private static Dictionary<string, long> SumRegionalRows(
        IReadOnlyList<IReadOnlyDictionary<string, JsonElement>> rows,
        (string Region, bool Primary) sample)
    {
        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (OptionalString(row, "project_id") is { } projectId
                && OptionalLong(row, "total") is { } total
                && MatchesRegion(row, sample))
            {
                result[projectId] = result.GetValueOrDefault(projectId) + total;
            }
        }

        return result;
    }

    private static bool MatchesRegion(IReadOnlyDictionary<string, JsonElement> data, (string Region, bool Primary) sample) =>
        data.TryGetValue("regions", out var regions) ? MatchesRegionElement(regions, sample) : sample.Primary;

    private static bool MatchesRegionElement(JsonElement regions, (string Region, bool Primary) sample)
    {
        if (regions.ValueKind == JsonValueKind.Array)
        {
            return regions.GetArrayLength() > 0
                ? regions[0].ValueKind == JsonValueKind.String
                    && string.Equals(regions[0].GetString(), sample.Region, StringComparison.OrdinalIgnoreCase)
                : sample.Primary;
        }

        if (regions.ValueKind == JsonValueKind.String && regions.GetString() is { Length: > 0 } raw)
        {
            try
            {
                using var parsed = JsonDocument.Parse(raw);
                if (parsed.RootElement.ValueKind == JsonValueKind.Array && parsed.RootElement.GetArrayLength() > 0)
                {
                    var first = parsed.RootElement[0];
                    return first.ValueKind == JsonValueKind.String
                        && string.Equals(first.GetString(), sample.Region, StringComparison.OrdinalIgnoreCase);
                }
            }
            catch (JsonException)
            {
                return sample.Primary;
            }
        }

        return sample.Primary;
    }
}
