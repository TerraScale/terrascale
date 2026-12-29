using System.Buffers;
using System.Buffers.Text;
using System.Runtime.InteropServices;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;
using TerraScale.Hosting;
using TerraScale.Server.Features.Backups;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public sealed record DatabaseStorage(long DatabaseCount, long HotBytes, long ColdBytes, long BackupBytes)
{
    public static readonly DatabaseStorage Empty = new(0, 0, 0, 0);

    public long DatabaseBytes => HotBytes + ColdBytes;
}

public sealed record ProjectStorage(ProjectFileStats Files, DatabaseStorage Databases, long RegistryBytes = 0)
{
    public long TotalBytes => Files.TotalBytes + Databases.DatabaseBytes + Databases.BackupBytes + RegistryBytes;
}

public readonly union ObjectStorageOutcome(IReadOnlyDictionary<string, ProjectFileStats>, BillingStorageError);

public readonly union DatabaseStorageOutcome(IReadOnlyDictionary<string, DatabaseStorage>, BillingStorageError);

public readonly union ProjectStorageOutcome(IReadOnlyDictionary<string, ProjectStorage>, BillingStorageError);

public sealed partial class StorageMeter : IDisposable
{
    private const string Db = SystemStore.SystemDb;
    private const string ProjectsCol = "projects";
    private const string UsersCol = "users";
    private const string DatabasesCol = "databases";
    private const int PageSize = 1000;
    private const int MaxCachedProjects = 32_768;

    private static readonly SortSpec[] SortById = [new("id")];
    private static readonly FilterNode CompletedBackupFilter = Eq("status", BackupStatus.Completed);
    private sealed record CachedProjectCold(long TotalExistingColdBytes, string[] ColdNodeIds);
    private readonly union RowsOutcome(IReadOnlyDictionary<string, JsonElement>[], BillingStorageError);
    private readonly union CountMapOutcome(Dictionary<string, long>, BillingStorageError);
    private readonly union ColdSummaryOutcome(Dictionary<string, CachedProjectCold>, BillingStorageError);
    private readonly union LongOutcome(long, BillingStorageError);

    private readonly DocumentEngine _engine;
    private readonly FileCatalogStore _fileCatalog;
    private readonly ProjectDatabaseCounters _databaseCounters;
    private readonly string _databasesDirectory;
    private readonly ScopedProjectCache<long> _databaseCounts = new(MaxCachedProjects);
    private readonly ScopedProjectCache<CachedProjectCold> _projectCold = new(MaxCachedProjects);
    private readonly ScopedProjectCache<long> _hostingBytes = new(MaxCachedProjects);
    private readonly ScopedProjectCache<long> _backupBytes = new(MaxCachedProjects);
    private readonly IDisposable _localCommitSub;
    private readonly IDisposable _remoteApplySub;
    private readonly IDisposable _restoredSub;
    private readonly IDisposable _deletedSub;
    private Func<string, long>? _registryBytesProvider;

    internal void SetRegistryBytesProvider(Func<string, long> provider) =>
        Volatile.Write(ref _registryBytesProvider, provider);

    public StorageMeter(DocumentEngine engine, FileCatalogStore fileCatalog, ProjectDatabaseCounters databaseCounters)
    {
        _engine = engine;
        _fileCatalog = fileCatalog;
        _databaseCounters = databaseCounters;
        _databasesDirectory = Path.GetDirectoryName(engine.ResolveDatabasePath(Db)) ?? string.Empty;
        _localCommitSub = engine.AddLocalCommitListener(OnCommit);
        _remoteApplySub = engine.AddRemoteApplyListener(OnCommit);
        _restoredSub = engine.AddDatabaseRestoredListener(OnDatabaseRestored);
        _deletedSub = engine.AddDatabaseDeletedListener(OnDatabaseDeleted);
    }

    public void Dispose()
    {
        _localCommitSub.Dispose();
        _remoteApplySub.Dispose();
        _restoredSub.Dispose();
        _deletedSub.Dispose();
    }

    public ValueTask<ProjectStorageOutcome> MeasureAsync(IReadOnlyList<string> projectIds, CancellationToken cancellationToken)
        => MeasureAsync(projectIds, null, cancellationToken);

    internal async ValueTask<ProjectStorageOutcome> MeasureAsync(
        IReadOnlyList<string> projectIds, (string Region, bool Primary)? region, CancellationToken cancellationToken)
    {
        var objectsVt = MeasureObjectsAsync(projectIds, cancellationToken);
        var databasesVt = MeasureDatabasesAsync(projectIds, region, cancellationToken);
        ObjectStorageOutcome objectsOutcome;
        DatabaseStorageOutcome databasesOutcome;
        if (objectsVt.IsCompletedSuccessfully && databasesVt.IsCompletedSuccessfully)
        {
            objectsOutcome = objectsVt.Result;
            databasesOutcome = databasesVt.Result;
        }
        else if (objectsVt.IsCompletedSuccessfully)
        {
            objectsOutcome = objectsVt.Result;
            databasesOutcome = await databasesVt;
        }
        else if (databasesVt.IsCompletedSuccessfully)
        {
            databasesOutcome = databasesVt.Result;
            objectsOutcome = await objectsVt;
        }
        else
        {
            var objectsTask = objectsVt.AsTask();
            var databasesTask = databasesVt.AsTask();
            await Task.WhenAll(objectsTask, databasesTask);
            objectsOutcome = await objectsTask;
            databasesOutcome = await databasesTask;
        }

        return objectsOutcome switch
        {
            IReadOnlyDictionary<string, ProjectFileStats> files => databasesOutcome switch
            {
                IReadOnlyDictionary<string, DatabaseStorage> dbs => Combine(projectIds, files, dbs),
                BillingStorageError failure => failure,
            },
            BillingStorageError failure => failure,
        };
    }

    public async ValueTask<ObjectStorageOutcome> MeasureObjectsAsync(IReadOnlyList<string> projectIds, CancellationToken cancellationToken)
    {
        var stats = await _fileCatalog.GetProjectsStatsAsync(projectIds, cancellationToken);
        return stats switch
        {
            IReadOnlyList<ProjectFileStats> found => found.ToDictionary(static item => item.ProjectId, StringComparer.Ordinal),
            FileCatalogStorageError error => new BillingStorageError(error.Message),
        };
    }

    internal async ValueTask<DatabaseStorageOutcome> MeasureDatabasesAsync(
        IReadOnlyList<string> projectIds,
        (string Region, bool Primary)? region,
        CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, DatabaseStorage>(StringComparer.Ordinal);
        if (projectIds.Count == 0)
        {
            return result;
        }

        var unique = Deduplicate(projectIds);
        foreach (var chunk in unique.Chunk(QueryLimits.MaxInValues))
        {
            var failure = await MeasureChunkAsync(chunk, result, region, cancellationToken);
            if (failure is { } failed)
            {
                return failed;
            }
        }

        return result;
    }

    private async ValueTask<BillingStorageError?> MeasureChunkAsync(
        string[] chunk,
        Dictionary<string, DatabaseStorage> result,
        (string Region, bool Primary)? region,
        CancellationToken cancellationToken)
    {
        var regionKey = FormatRegionKey(region);
        var includeHosting = region is not { Primary: false };

        var backupsVt = MeasureBackupBytesAsync(chunk, cancellationToken);
        var countsVt = MeasureDatabaseCountsAsync(chunk, region, regionKey, cancellationToken);
        var coldVt = MeasureColdDatabasesAsync(chunk, region, regionKey, cancellationToken);
        ValueTask<CountMapOutcome> hostingVt = includeHosting ? MeasureHostingBytesAsync(chunk, cancellationToken) : default;

        var countsOutcome = countsVt.IsCompletedSuccessfully ? countsVt.Result : await countsVt;
        var databaseCounts = countsOutcome switch
        {
            Dictionary<string, long> found => found,
            BillingStorageError => null,
        };
        if (countsOutcome is BillingStorageError countFailure)
        {
            return countFailure;
        }

        var expectedCount = 0L;
        foreach (var count in databaseCounts!.Values)
        {
            expectedCount += count;
        }

        var hotVt = MeasureHotDatabasesAsync(chunk, expectedCount, region, cancellationToken);
        var pending = (!backupsVt.IsCompletedSuccessfully ? 1 : 0)
            + (!hotVt.IsCompletedSuccessfully ? 1 : 0)
            + (!coldVt.IsCompletedSuccessfully ? 1 : 0)
            + (includeHosting && !hostingVt.IsCompletedSuccessfully ? 1 : 0);

        CountMapOutcome backups;
        HotMeasurementOutcome disk;
        ColdSummaryOutcome coldOutcome;
        CountMapOutcome hostingOutcome = default;
        if (pending <= 1)
        {
            backups = backupsVt.IsCompletedSuccessfully ? backupsVt.Result : await backupsVt;
            disk = hotVt.IsCompletedSuccessfully ? hotVt.Result : await hotVt;
            coldOutcome = coldVt.IsCompletedSuccessfully ? coldVt.Result : await coldVt;
            if (includeHosting)
            {
                hostingOutcome = hostingVt.IsCompletedSuccessfully ? hostingVt.Result : await hostingVt;
            }
        }
        else
        {
            var backupsTask = backupsVt.AsTask();
            var hotTask = hotVt.AsTask();
            var coldTask = coldVt.AsTask();
            if (includeHosting)
            {
                var hostingTask = hostingVt.AsTask();
                await Task.WhenAll(backupsTask, hotTask, coldTask, hostingTask);
                hostingOutcome = await hostingTask;
            }
            else
            {
                await Task.WhenAll(backupsTask, hotTask, coldTask);
            }

            backups = await backupsTask;
            disk = await hotTask;
            coldOutcome = await coldTask;
        }

        var backupBytes = backups switch
        {
            Dictionary<string, long> found => found,
            BillingStorageError => null,
        };
        if (backups is BillingStorageError backupFailure)
        {
            return backupFailure;
        }

        var hotMeasured = disk switch
        {
            HotMeasurement found => found,
            BillingStorageError => null,
        };
        if (disk is BillingStorageError diskFailure)
        {
            return diskFailure;
        }

        var coldSummary = coldOutcome switch
        {
            Dictionary<string, CachedProjectCold> found => found,
            BillingStorageError => null,
        };
        if (coldOutcome is BillingStorageError coldFailure)
        {
            return coldFailure;
        }

        Dictionary<string, long>? hostingByProject = null;
        if (includeHosting)
        {
            hostingByProject = hostingOutcome switch
            {
                Dictionary<string, long> found => found,
                BillingStorageError => null,
            };
            if (hostingOutcome is BillingStorageError hostingFailure)
            {
                return hostingFailure;
            }
        }

        for (var i = 0; i < chunk.Length; i++)
        {
            var id = chunk[i];
            var dbCount = databaseCounts.GetValueOrDefault(id);
            var hotBytes = hotMeasured!.HotBytesByProject.GetValueOrDefault(id)
                + (hostingByProject?.GetValueOrDefault(id) ?? 0L);
            var coldBytes = 0L;
            if (coldSummary!.TryGetValue(id, out var projectCold) && projectCold.TotalExistingColdBytes > 0)
            {
                coldBytes = projectCold.TotalExistingColdBytes;
                if (hotMeasured.HotKeysByProject.TryGetValue(id, out var hotKeys) && hotKeys.Count > 0 && projectCold.ColdNodeIds.Length > 0)
                {
                    var overlap = await MeasureHotColdOverlapAsync(hotKeys, projectCold.ColdNodeIds, cancellationToken);
                    var overlapError = overlap switch
                    {
                        long bytes => SubtractClamped(ref coldBytes, bytes),
                        BillingStorageError failure => failure,
                    };
                    if (overlapError is { } failedOverlap)
                    {
                        return failedOverlap;
                    }
                }
            }

            result[id] = new DatabaseStorage(dbCount, hotBytes, coldBytes, backupBytes!.GetValueOrDefault(id));
        }

        return null;
    }

    private static BillingStorageError? SubtractClamped(ref long value, long delta)
    {
        value = Math.Max(0L, value - delta);
        return null;
    }

    private void OnCommit(CommittedOpBatch batch)
    {
        if (!PlatformStorage.IsIdentityStore(batch.DatabaseKey))
        {
            return;
        }

        if (batch.SeqsChangingOtherRows.Count > 0)
        {
            ClearCaches();
            return;
        }

        var clearDatabases = false;
        var clearCold = false;
        var clearHosting = false;
        var clearBackups = false;
        HashSet<string>? dirtyDatabases = null;
        HashSet<string>? dirtyCold = null;
        HashSet<string>? dirtyHosting = null;
        HashSet<string>? dirtyBackups = null;
        for (var i = 0; i < batch.Entries.Count; i++)
        {
            var entry = batch.Entries[i];
            if (OpLogProjectParser.IsBenignDdl(entry.Kind))
            {
                continue;
            }

            var collection = entry.Collection;
            if (string.Equals(collection, DatabasesCol, StringComparison.Ordinal))
            {
                if (OpLogProjectParser.TryReadEntryProjectId(entry, ProjectsCol, out var projectId))
                {
                    MarkDirty(clearDatabases, ref dirtyDatabases, projectId);
                    MarkDirty(clearCold, ref dirtyCold, projectId);
                }
                else
                {
                    clearDatabases = true;
                    clearCold = true;
                    if (clearHosting && clearBackups)
                    {
                        break;
                    }
                }
            }
            else if (string.Equals(collection, ProjectsCol, StringComparison.Ordinal))
            {
                if (entry.Kind is OpLogKinds.DocumentInsert or OpLogKinds.DocumentUpdate or OpLogKinds.DocumentUpsert)
                {
                    continue;
                }

                if (string.Equals(entry.Kind, OpLogKinds.DocumentDelete, StringComparison.Ordinal)
                    && entry.DocId is { Length: > 0 } projectId)
                {
                    MarkDirty(clearDatabases, ref dirtyDatabases, projectId);
                    MarkDirty(clearCold, ref dirtyCold, projectId);
                    MarkDirty(clearHosting, ref dirtyHosting, projectId);
                    MarkDirty(clearBackups, ref dirtyBackups, projectId);
                }
                else
                {
                    ClearCaches();
                    return;
                }
            }
            else if (string.Equals(collection, HostingSchema.Releases, StringComparison.Ordinal)
                || string.Equals(collection, HostingSchema.Payments, StringComparison.Ordinal)
                || string.Equals(collection, HostingSchema.State, StringComparison.Ordinal))
            {
                MarkEntryDirty(entry, ref clearHosting, ref dirtyHosting);
            }
            else if (string.Equals(collection, BackupStore.BackupsCollection, StringComparison.Ordinal))
            {
                MarkEntryDirty(entry, ref clearBackups, ref dirtyBackups);
            }
            else if (string.Equals(collection, TieredStorageStore.Collection, StringComparison.Ordinal))
            {
                MarkEntryDirty(entry, ref clearCold, ref dirtyCold);
            }
            else if (string.Equals(collection, UsersCol, StringComparison.Ordinal)
                && entry.Kind is OpLogKinds.DocumentDelete or OpLogKinds.CollectionDrop or CommittedOpBatch.CollectionInvalidated)
            {
                ClearCaches();
                return;
            }
        }

        ApplyInvalidations(_databaseCounts, clearDatabases, dirtyDatabases);
        ApplyInvalidations(_projectCold, clearCold, dirtyCold);
        ApplyInvalidations(_hostingBytes, clearHosting, dirtyHosting);
        ApplyInvalidations(_backupBytes, clearBackups, dirtyBackups);
    }

    private static void MarkDirty(bool clear, ref HashSet<string>? dirty, string projectId)
    {
        if (!clear)
        {
            (dirty ??= new HashSet<string>(StringComparer.Ordinal)).Add(projectId);
        }
    }

    private static void MarkEntryDirty(OpLogEntry entry, ref bool clear, ref HashSet<string>? dirty)
    {
        if (clear)
        {
            return;
        }

        if (OpLogProjectParser.TryReadEntryProjectId(entry, ProjectsCol, out var projectId))
        {
            (dirty ??= new HashSet<string>(StringComparer.Ordinal)).Add(projectId);
        }
        else
        {
            clear = true;
        }
    }

    private static void ApplyInvalidations<T>(ScopedProjectCache<T> cache, bool clear, HashSet<string>? dirty)
    {
        if (clear)
        {
            cache.Clear();
        }
        else if (dirty is not null)
        {
            cache.InvalidateProjects(dirty);
        }
    }

    private void ClearCaches()
    {
        _databaseCounts.Clear();
        _projectCold.Clear();
        _hostingBytes.Clear();
        _backupBytes.Clear();
    }

    private void OnDatabaseRestored(DatabaseRestoredEvent restored)
    {
        if (PlatformStorage.IsIdentityStore(restored.DatabaseKey))
        {
            ClearCaches();
        }
    }

    private void OnDatabaseDeleted(TerraScale.Engine.DatabaseDeletedEvent deleted)
    {
        if (PlatformStorage.IsIdentityStore(deleted.DatabaseKey))
        {
            ClearCaches();
        }
    }

    private async ValueTask<CountMapOutcome> MeasureHostingBytesAsync(string[] chunk, CancellationToken cancellationToken)
    {
        var totals = new Dictionary<string, long>(chunk.Length, StringComparer.Ordinal);
        List<string>? missing = null;
        for (var i = 0; i < chunk.Length; i++)
        {
            var id = chunk[i];
            if (_hostingBytes.TryGet(id, string.Empty, out var cached))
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

        var ticket = _hostingBytes.BeginLoad(missing);
        var loaded = false;
        try
        {
            var filter = ProjectFilter(missing);
            var measured = new Dictionary<string, long>(missing.Count, StringComparer.Ordinal);
            for (var i = 0; i < missing.Count; i++)
            {
                measured[missing[i]] = 0L;
            }

            var releasesVt = MeasureHostingCollectionAsync(HostingSchema.Releases, "component", filter, missing, 4, cancellationToken);
            var paymentsVt = MeasureHostingCollectionAsync(HostingSchema.Payments, "payment", filter, missing, 256, cancellationToken);
            var stateVt = MeasureHostingCollectionAsync(HostingSchema.State, "state", filter, missing, 256, cancellationToken);
            var pending = (!releasesVt.IsCompletedSuccessfully ? 1 : 0)
                + (!paymentsVt.IsCompletedSuccessfully ? 1 : 0)
                + (!stateVt.IsCompletedSuccessfully ? 1 : 0);

            CountMapOutcome releasesOutcome;
            CountMapOutcome paymentsOutcome;
            CountMapOutcome stateOutcome;
            if (pending <= 1)
            {
                releasesOutcome = releasesVt.IsCompletedSuccessfully ? releasesVt.Result : await releasesVt;
                paymentsOutcome = paymentsVt.IsCompletedSuccessfully ? paymentsVt.Result : await paymentsVt;
                stateOutcome = stateVt.IsCompletedSuccessfully ? stateVt.Result : await stateVt;
            }
            else
            {
                var releasesTask = releasesVt.AsTask();
                var paymentsTask = paymentsVt.AsTask();
                var stateTask = stateVt.AsTask();
                await Task.WhenAll(releasesTask, paymentsTask, stateTask);
                releasesOutcome = await releasesTask;
                paymentsOutcome = await paymentsTask;
                stateOutcome = await stateTask;
            }

            if ((MergeHostingOutcome(measured, releasesOutcome)
                ?? MergeHostingOutcome(measured, paymentsOutcome)
                ?? MergeHostingOutcome(measured, stateOutcome)) is { } hostingFailure)
            {
                return hostingFailure;
            }

            _hostingBytes.CompleteLoad(ticket, string.Empty, measured);
            loaded = true;
            foreach (var (id, bytes) in measured)
            {
                totals[id] = bytes;
            }

            return totals;
        }
        finally
        {
            if (!loaded)
            {
                _hostingBytes.AbortLoad(ticket);
            }
        }
    }

    private static BillingStorageError? MergeHostingOutcome(Dictionary<string, long> measured, CountMapOutcome outcome) =>
        outcome switch
        {
            Dictionary<string, long> partial => AddPartialHosting(measured, partial),
            BillingStorageError failure => failure,
        };

    private static BillingStorageError? AddPartialHosting(Dictionary<string, long> measured, Dictionary<string, long> partial)
    {
        foreach (var (id, bytes) in partial)
        {
            measured[id] = measured.GetValueOrDefault(id) + bytes;
        }

        return null;
    }

    private async ValueTask<CountMapOutcome> MeasureHostingCollectionAsync(
        string collection,
        string field,
        FilterNode inProjects,
        List<string> missing,
        int limit,
        CancellationToken cancellationToken)
    {
        var partial = new Dictionary<string, long>(missing.Count, StringComparer.Ordinal);
        for (var i = 0; i < missing.Count; i++)
        {
            partial[missing[i]] = 0L;
        }

        var request = new QueryRequest(Where: inProjects, Sort: SortById, Select: ["project_id", field], Limit: limit, IncludeTotal: false);
        string? cursor = null;
        do
        {
            var page = await _engine.QueryAsync(Db, collection, request with { Cursor = cursor }, cancellationToken);
            cursor = null;
            BillingStorageError? failure = page switch
            {
                QueryResponse response => AddHostingPage(response, field, partial, out cursor),
                CollectionNotFound => null,
                EngineValidationFailure or StorageFailure => new BillingStorageError("Application storage could not be measured."),
            };
            if (failure is { } failed)
            {
                return failed;
            }
        }
        while (cursor is not null);

        return partial;
    }

    private static BillingStorageError? AddHostingPage(
        QueryResponse page,
        string field,
        Dictionary<string, long> result,
        out string? cursor)
    {
        cursor = page.NextCursor;
        foreach (var document in page.Items)
        {
            var projectId = SystemDocuments.ReadRequiredString(document, "project_id");
            if (!result.TryGetValue(projectId, out var current)
                || !document.Id.StartsWith(projectId + "_", StringComparison.Ordinal)
                || !document.Data.TryGetValue(field, out var value))
            {
                return new BillingStorageError("Application storage could not be measured.");
            }

            int bytes;
            if (field == "component")
            {
                if (value.ValueKind != JsonValueKind.String || !Base64.IsValid(value.GetString(), out bytes) || bytes == 0)
                {
                    return new BillingStorageError("Application storage could not be measured.");
                }
            }
            else if (value.ValueKind == JsonValueKind.Object)
            {
                bytes = JsonMarshal.GetRawUtf8Value(value).Length;
            }
            else
            {
                return new BillingStorageError("Application storage could not be measured.");
            }

            result[projectId] = current + bytes;
        }

        return null;
    }

    private Dictionary<string, ProjectStorage> Combine(
        IReadOnlyList<string> projectIds,
        IReadOnlyDictionary<string, ProjectFileStats> files,
        IReadOnlyDictionary<string, DatabaseStorage> databases)
    {
        var registryProvider = Volatile.Read(ref _registryBytesProvider);
        var result = new Dictionary<string, ProjectStorage>(StringComparer.Ordinal);
        foreach (var id in projectIds)
        {
            var registryBytes = registryProvider is null ? 0L : Math.Max(0L, registryProvider(id));
            result[id] = new ProjectStorage(
                files.GetValueOrDefault(id) ?? new ProjectFileStats(id, 0, 0, 0),
                databases.GetValueOrDefault(id) ?? DatabaseStorage.Empty,
                registryBytes);
        }

        return result;
    }

    private static Dictionary<string, long> SumByProject(IReadOnlyList<IReadOnlyDictionary<string, JsonElement>> rows)
    {
        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (row.TryGetValue("project_id", out var project) && project.ValueKind == JsonValueKind.String && project.GetString() is { } projectId
                && OptionalLong(row, "total") is { } total)
            {
                result[projectId] = total;
            }
        }

        return result;
    }

    private async ValueTask<RowsOutcome> GroupedSumAsync(string collection, FilterNode filter, string field, CancellationToken cancellationToken)
    {
        var res = await _engine.AggregateAsync(
            Db,
            collection,
            new AggregateRequest(Where: filter, GroupBy: ["project_id"], Metrics: [new AggregateMetric("total", AggregateFunction.Sum, field)]),
            cancellationToken);
        return res switch
        {
            AggregateResponse r => r.Rows.ToArray(),
            CollectionNotFound => Array.Empty<IReadOnlyDictionary<string, JsonElement>>(),
            EngineValidationFailure v => new BillingStorageError(v.Message),
            StorageFailure s => new BillingStorageError(s.Detail),
        };
    }

    public static long DatabaseFileBytes(string path) => FileBytes(path) + FileBytes(path + "-wal");

    private static long FileBytes(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private static string[] Deduplicate(IReadOnlyList<string> projectIds)
    {
        if (projectIds.Count == 1)
        {
            return [projectIds[0]];
        }

        var seen = new HashSet<string>(projectIds.Count, StringComparer.Ordinal);
        var unique = new List<string>(projectIds.Count);
        for (var i = 0; i < projectIds.Count; i++)
        {
            var id = projectIds[i];
            if (seen.Add(id))
            {
                unique.Add(id);
            }
        }

        return unique.ToArray();
    }

    private static string FormatRegionKey((string Region, bool Primary)? region) =>
        region is { } sample
            ? string.Concat(sample.Primary ? "1:" : "0:", sample.Region.ToLowerInvariant())
            : string.Empty;

    private static long? OptionalLong(IReadOnlyDictionary<string, JsonElement> data, string field) =>
        data.TryGetValue(field, out var element) && element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out var value)
            ? value
            : null;

    private static string? OptionalString(IReadOnlyDictionary<string, JsonElement> data, string field) =>
        data.TryGetValue(field, out var element) && element.ValueKind == JsonValueKind.String
            ? element.GetString()
            : null;

    private static FilterNode ProjectFilter(IReadOnlyList<string> projectIds) =>
        projectIds.Count == 1
            ? Eq("project_id", projectIds[0])
            : InStrings("project_id", projectIds);

    private static FilterNode InStrings(string field, IReadOnlyList<string> values) =>
        new(FilterOperator.In, field, Element(writer =>
        {
            writer.WriteStartArray();
            for (var i = 0; i < values.Count; i++)
            {
                writer.WriteStringValue(values[i]);
            }

            writer.WriteEndArray();
        }));

    private static FilterNode Eq(string field, string value) =>
        new(FilterOperator.Eq, field, Element(writer => writer.WriteStringValue(value)));

    private static FilterNode Gt(string field, string value) =>
        new(FilterOperator.Gt, field, Element(writer => writer.WriteStringValue(value)));

    private static FilterNode Gte(string field, string value) =>
        new(FilterOperator.Gte, field, Element(writer => writer.WriteStringValue(value)));

    private static FilterNode Lt(string field, string value) =>
        new(FilterOperator.Lt, field, Element(writer => writer.WriteStringValue(value)));

    private static JsonElement Element(Action<Utf8JsonWriter> write)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            write(writer);
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }
}
