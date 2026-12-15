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

public sealed record ProjectStorage(ProjectFileStats Files, DatabaseStorage Databases)
{
    public long TotalBytes => Files.TotalBytes + Databases.DatabaseBytes + Databases.BackupBytes;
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

    private readonly record struct CachedProjectCold(long TotalExistingColdBytes, string[] ColdNodeIds);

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
    private readonly IDisposable _localCommitSub;
    private readonly IDisposable _remoteApplySub;
    private readonly IDisposable _restoredSub;
    private readonly IDisposable _deletedSub;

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
        var objectsTask = MeasureObjectsAsync(projectIds, cancellationToken).AsTask();
        var databasesTask = MeasureDatabasesAsync(projectIds, region, cancellationToken).AsTask();
        await Task.WhenAll(objectsTask, databasesTask);
        return await objectsTask switch
        {
            IReadOnlyDictionary<string, ProjectFileStats> files => await databasesTask switch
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

    public ValueTask<DatabaseStorageOutcome> MeasureDatabasesAsync(IReadOnlyList<string> projectIds, CancellationToken cancellationToken) =>
        MeasureDatabasesAsync(projectIds, null, cancellationToken);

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
        var inProjects = ProjectFilter(chunk);
        var regionKey = FormatRegionKey(region);
        var includeHosting = region is not { Primary: false };

        var backupsTask = GroupedSumAsync(
            BackupStore.BackupsCollection,
            new FilterNode(FilterOperator.And, Children: [inProjects, Eq("status", BackupStatus.Completed)]),
            "compressed_bytes",
            cancellationToken).AsTask();
        var countsTask = MeasureDatabaseCountsAsync(chunk, region, regionKey, cancellationToken).AsTask();
        var coldTask = MeasureColdDatabasesAsync(chunk, region, regionKey, cancellationToken).AsTask();
        var hostingTask = includeHosting ? MeasureHostingBytesAsync(chunk, cancellationToken).AsTask() : null;

        var countsOutcome = await countsTask;
        var databaseCounts = countsOutcome switch
        {
            Dictionary<string, long> found => found,
            BillingStorageError => null,
        };
        if (countsOutcome is BillingStorageError countFailure)
        {
            return countFailure;
        }

        var hotTask = MeasureHotDatabasesAsync(chunk, databaseCounts!.Values.Sum(), region, cancellationToken).AsTask();
        if (hostingTask is not null)
        {
            await Task.WhenAll(backupsTask, hotTask, coldTask, hostingTask);
        }
        else
        {
            await Task.WhenAll(backupsTask, hotTask, coldTask);
        }

        var backups = await backupsTask;
        var backupRows = backups switch
        {
            IReadOnlyDictionary<string, JsonElement>[] found => found,
            BillingStorageError => null,
        };
        if (backups is BillingStorageError backupFailure)
        {
            return backupFailure;
        }

        var disk = await hotTask;
        var hotMeasured = disk switch
        {
            HotMeasurement found => found,
            BillingStorageError => null,
        };
        if (disk is BillingStorageError diskFailure)
        {
            return diskFailure;
        }

        var coldOutcome = await coldTask;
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
        if (hostingTask is not null)
        {
            var hostingOutcome = await hostingTask;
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

        var backupBytes = SumByProject(backupRows!);

        for (var i = 0; i < chunk.Length; i++)
        {
            var id = chunk[i];
            var dbCount = databaseCounts!.GetValueOrDefault(id);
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

            result[id] = new DatabaseStorage(dbCount, hotBytes, coldBytes, backupBytes.GetValueOrDefault(id));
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
            _databaseCounts.Clear();
            _projectCold.Clear();
            _hostingBytes.Clear();
            return;
        }

        var clearDatabases = false;
        var clearCold = false;
        var clearHosting = false;
        HashSet<string>? dirtyDatabases = null;
        HashSet<string>? dirtyCold = null;
        HashSet<string>? dirtyHosting = null;
        for (var i = 0; i < batch.Entries.Count; i++)
        {
            var entry = batch.Entries[i];
            var collection = entry.Collection;
            if (string.Equals(collection, DatabasesCol, StringComparison.Ordinal))
            {
                if (OpLogProjectParser.IsBenignDdl(entry.Kind))
                {
                    continue;
                }

                if (OpLogProjectParser.TryReadEntryProjectId(entry, ProjectsCol, out var projectId))
                {
                    if (!clearDatabases)
                    {
                        (dirtyDatabases ??= new HashSet<string>(StringComparer.Ordinal)).Add(projectId);
                    }

                    if (!clearCold)
                    {
                        (dirtyCold ??= new HashSet<string>(StringComparer.Ordinal)).Add(projectId);
                    }
                }
                else
                {
                    clearDatabases = true;
                    clearCold = true;
                    break;
                }
            }
            else if (string.Equals(collection, ProjectsCol, StringComparison.Ordinal))
            {
                if (OpLogProjectParser.IsBenignDdl(entry.Kind)
                    || entry.Kind is OpLogKinds.DocumentInsert or OpLogKinds.DocumentUpdate or OpLogKinds.DocumentUpsert)
                {
                    continue;
                }

                if (string.Equals(entry.Kind, OpLogKinds.DocumentDelete, StringComparison.Ordinal)
                    && entry.DocId is { Length: > 0 } projectId)
                {
                    if (!clearDatabases)
                    {
                        (dirtyDatabases ??= new HashSet<string>(StringComparer.Ordinal)).Add(projectId);
                    }

                    if (!clearCold)
                    {
                        (dirtyCold ??= new HashSet<string>(StringComparer.Ordinal)).Add(projectId);
                    }

                    if (!clearHosting)
                    {
                        (dirtyHosting ??= new HashSet<string>(StringComparer.Ordinal)).Add(projectId);
                    }
                }
                else
                {
                    clearDatabases = true;
                    clearCold = true;
                    clearHosting = true;
                    break;
                }
            }
            else if (string.Equals(collection, HostingSchema.Releases, StringComparison.Ordinal)
                || string.Equals(collection, HostingSchema.Payments, StringComparison.Ordinal)
                || string.Equals(collection, HostingSchema.State, StringComparison.Ordinal))
            {
                if (OpLogProjectParser.IsBenignDdl(entry.Kind))
                {
                    continue;
                }

                if (!clearHosting)
                {
                    if (OpLogProjectParser.TryReadEntryProjectId(entry, ProjectsCol, out var projectId))
                    {
                        (dirtyHosting ??= new HashSet<string>(StringComparer.Ordinal)).Add(projectId);
                    }
                    else
                    {
                        clearHosting = true;
                    }
                }
            }
            else if (string.Equals(collection, TieredStorageStore.Collection, StringComparison.Ordinal))
            {
                if (OpLogProjectParser.IsBenignDdl(entry.Kind))
                {
                    continue;
                }

                if (!clearCold)
                {
                    if (OpLogProjectParser.TryReadEntryProjectId(entry, ProjectsCol, out var projectId))
                    {
                        (dirtyCold ??= new HashSet<string>(StringComparer.Ordinal)).Add(projectId);
                    }
                    else
                    {
                        clearCold = true;
                    }
                }
            }
            else if (string.Equals(collection, UsersCol, StringComparison.Ordinal)
                && entry.Kind is OpLogKinds.DocumentDelete or OpLogKinds.CollectionDrop or CommittedOpBatch.CollectionInvalidated)
            {
                clearDatabases = true;
                clearCold = true;
                clearHosting = true;
                break;
            }
        }

        if (clearDatabases)
        {
            _databaseCounts.Clear();
        }
        else if (dirtyDatabases is not null)
        {
            _databaseCounts.InvalidateProjects(dirtyDatabases);
        }

        if (clearCold)
        {
            _projectCold.Clear();
        }
        else if (dirtyCold is not null)
        {
            _projectCold.InvalidateProjects(dirtyCold);
        }

        if (clearHosting)
        {
            _hostingBytes.Clear();
        }
        else if (dirtyHosting is not null)
        {
            _hostingBytes.InvalidateProjects(dirtyHosting);
        }
    }

    private void OnDatabaseRestored(DatabaseRestoredEvent restored)
    {
        if (PlatformStorage.IsIdentityStore(restored.DatabaseKey))
        {
            _databaseCounts.Clear();
            _projectCold.Clear();
            _hostingBytes.Clear();
        }
    }

    private void OnDatabaseDeleted(TerraScale.Engine.DatabaseDeletedEvent deleted)
    {
        if (PlatformStorage.IsIdentityStore(deleted.DatabaseKey))
        {
            _databaseCounts.Clear();
            _projectCold.Clear();
            _hostingBytes.Clear();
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

            var releasesTask = MeasureHostingCollectionAsync(HostingSchema.Releases, "component", filter, missing, cancellationToken).AsTask();
            var paymentsTask = MeasureHostingCollectionAsync(HostingSchema.Payments, "payment", filter, missing, cancellationToken).AsTask();
            var stateTask = MeasureHostingCollectionAsync(HostingSchema.State, "state", filter, missing, cancellationToken).AsTask();
            await Task.WhenAll(releasesTask, paymentsTask, stateTask);

            foreach (var outcome in new[] { await releasesTask, await paymentsTask, await stateTask })
            {
                switch (outcome)
                {
                    case Dictionary<string, long> partial:
                        foreach (var (id, bytes) in partial)
                        {
                            measured[id] = measured.GetValueOrDefault(id) + bytes;
                        }
                        break;
                    case BillingStorageError failure:
                        return failure;
                }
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

    private async ValueTask<CountMapOutcome> MeasureHostingCollectionAsync(
        string collection,
        string field,
        FilterNode inProjects,
        List<string> missing,
        CancellationToken cancellationToken)
    {
        var partial = new Dictionary<string, long>(missing.Count, StringComparer.Ordinal);
        for (var i = 0; i < missing.Count; i++)
        {
            partial[missing[i]] = 0L;
        }

        var request = new QueryRequest(Where: inProjects, Sort: [new SortSpec("id")], Select: ["project_id", field], Limit: 4, IncludeTotal: false);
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

    private static Dictionary<string, ProjectStorage> Combine(
        IReadOnlyList<string> projectIds,
        IReadOnlyDictionary<string, ProjectFileStats> files,
        IReadOnlyDictionary<string, DatabaseStorage> databases)
    {
        var result = new Dictionary<string, ProjectStorage>(StringComparer.Ordinal);
        foreach (var id in projectIds)
        {
            result[id] = new ProjectStorage(
                files.GetValueOrDefault(id) ?? new ProjectFileStats(id, 0, 0, 0),
                databases.GetValueOrDefault(id) ?? DatabaseStorage.Empty);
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
