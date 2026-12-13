using System.Buffers;
using System.Buffers.Text;
using System.Runtime.InteropServices;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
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

public sealed class StorageMeter(DocumentEngine engine, FileCatalogStore fileCatalog)
{
    private const string Db = SystemStore.SystemDb;
    private const string DatabasesCol = "databases";
    private const int PageSize = 500;

    private readonly union PageOutcome(QueryResponse, BillingStorageError);

    private readonly union DocsOutcome(List<StoredDocument>, BillingStorageError);

    private readonly union RowsOutcome(IReadOnlyDictionary<string, JsonElement>[], BillingStorageError);

    public ValueTask<ProjectStorageOutcome> MeasureAsync(IReadOnlyList<string> projectIds, CancellationToken cancellationToken)
        => MeasureAsync(projectIds, null, cancellationToken);

    internal async ValueTask<ProjectStorageOutcome> MeasureAsync(
        IReadOnlyList<string> projectIds, (string Region, bool Primary)? region, CancellationToken cancellationToken)
    {
        var objects = await MeasureObjectsAsync(projectIds, cancellationToken);
        if (objects is BillingStorageError objectFailure)
        {
            return objectFailure;
        }

        var files = objects is IReadOnlyDictionary<string, ProjectFileStats> found ? found : new Dictionary<string, ProjectFileStats>();
        var databases = await MeasureDatabasesAsync(projectIds, null, region, cancellationToken);
        return databases switch
        {
            IReadOnlyDictionary<string, DatabaseStorage> dbs => Combine(projectIds, files, dbs),
            BillingStorageError failure => failure,
        };
    }

    public async ValueTask<ObjectStorageOutcome> MeasureObjectsAsync(IReadOnlyList<string> projectIds, CancellationToken cancellationToken)
    {
        var stats = await fileCatalog.GetProjectsStatsAsync(projectIds, cancellationToken);
        return stats switch
        {
            IReadOnlyList<ProjectFileStats> found => found.ToDictionary(static item => item.ProjectId, StringComparer.Ordinal),
            FileCatalogStorageError error => new BillingStorageError(error.Message),
        };
    }

    public ValueTask<DatabaseStorageOutcome> MeasureDatabasesAsync(IReadOnlyList<string> projectIds, CancellationToken cancellationToken) =>
        MeasureDatabasesAsync(projectIds, null, null, cancellationToken);

    internal async ValueTask<DatabaseStorageOutcome> MeasureDatabasesAsync(
        IReadOnlyList<string> projectIds,
        List<string>? databaseKeys,
        (string Region, bool Primary)? region, CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, DatabaseStorage>(StringComparer.Ordinal);
        foreach (var chunk in projectIds.Chunk(QueryLimits.MaxInValues))
        {
            var failure = await MeasureChunkAsync(chunk, result, databaseKeys, region, cancellationToken);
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
        List<string>? databaseKeys,
        (string Region, bool Primary)? region, CancellationToken cancellationToken)
    {
        var inProjects = new FilterNode(FilterOperator.In, "project_id", Element(writer =>
        {
            writer.WriteStartArray();
            foreach (var id in chunk)
            {
                writer.WriteStringValue(id);
            }

            writer.WriteEndArray();
        }));
        var databases = await ListAllAsync(DatabasesCol, inProjects, ["project_id", "name", "regions"], missingIsEmpty: false, cancellationToken);
        if (databases is BillingStorageError databaseFailure)
        {
            return databaseFailure;
        }

        var coldStates = await ListAllAsync(
            TieredStorageStore.Collection,
            new FilterNode(FilterOperator.And, Children: [inProjects, Eq("tier", StorageTier.Cold)]),
            null,
            missingIsEmpty: true,
            cancellationToken);
        if (coldStates is BillingStorageError coldFailure)
        {
            return coldFailure;
        }

        var backups = await GroupedSumAsync(
            BackupStore.BackupsCollection,
            new FilterNode(FilterOperator.And, Children: [inProjects, Eq("status", BackupStatus.Completed)]),
            "compressed_bytes",
            cancellationToken);
        if (backups is BillingStorageError backupFailure)
        {
            return backupFailure;
        }

        var cold = ColdBytesByDatabase(coldStates is List<StoredDocument> states ? states : []);
        var backupBytes = SumByProject(backups is IReadOnlyDictionary<string, JsonElement>[] rows ? rows : []);
        foreach (var id in chunk)
        {
            result[id] = backupBytes.TryGetValue(id, out var bytes) ? DatabaseStorage.Empty with { BackupBytes = bytes } : DatabaseStorage.Empty;
        }

        foreach (var database in databases is List<StoredDocument> docs ? docs : [])
        {
            if (region is { } sample)
            {
                var selected = database.Data.TryGetValue("regions", out var regions)
                    && regions.ValueKind == JsonValueKind.Array && regions.GetArrayLength() > 0
                    ? string.Equals(regions[0].GetString(), sample.Region, StringComparison.OrdinalIgnoreCase)
                    : sample.Primary;
                if (!selected)
                {
                    continue;
                }
            }

            var projectId = SystemDocuments.ReadRequiredString(database, "project_id");
            var key = SystemStore.ResolveEngineKey(projectId, SystemDocuments.ReadRequiredString(database, "name"));
            databaseKeys?.Add(key);
            var local = DatabaseFileBytes(engine.ResolveDatabasePath(key));
            var current = result.GetValueOrDefault(projectId) ?? DatabaseStorage.Empty;
            result[projectId] = local > 0
                ? current with { DatabaseCount = current.DatabaseCount + 1, HotBytes = current.HotBytes + local }
                : current with { DatabaseCount = current.DatabaseCount + 1, ColdBytes = current.ColdBytes + cold.GetValueOrDefault(key) };
        }

        if (region is { Primary: false })
        {
            return null;
        }

        return await AddHostingBytesAsync(HostingSchema.Releases, "component", inProjects, result, cancellationToken)
            ?? await AddHostingBytesAsync(HostingSchema.Payments, "payment", inProjects, result, cancellationToken)
            ?? await AddHostingBytesAsync(HostingSchema.State, "state", inProjects, result, cancellationToken);
    }

    private async ValueTask<BillingStorageError?> AddHostingBytesAsync(
        string collection,
        string field,
        FilterNode inProjects,
        Dictionary<string, DatabaseStorage> result,
        CancellationToken cancellationToken)
    {
        var request = new QueryRequest(Where: inProjects, Sort: [new SortSpec("id")], Select: ["project_id", field], Limit: 4, IncludeTotal: false);
        string? cursor = null;
        do
        {
            var page = await engine.QueryAsync(Db, collection, request with { Cursor = cursor }, cancellationToken);
            cursor = null;
            BillingStorageError? failure = page switch
            {
                QueryResponse response => AddHostingPage(response, field, result, out cursor),
                CollectionNotFound => null,
                EngineValidationFailure or StorageFailure => new BillingStorageError("Application storage could not be measured."),
            };
            if (failure is not null)
            {
                return failure;
            }
        }
        while (cursor is not null);

        return null;
    }

    private static BillingStorageError? AddHostingPage(
        QueryResponse page,
        string field,
        Dictionary<string, DatabaseStorage> result,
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

            result[projectId] = current with { HotBytes = current.HotBytes + bytes };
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

    private static Dictionary<string, long> ColdBytesByDatabase(List<StoredDocument> states)
    {
        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var state in states)
        {
            var key = SystemDocuments.ReadRequiredString(state, "database_key");
            var bytes = OptionalLong(state.Data, "raw_bytes") ?? OptionalLong(state.Data, "compressed_bytes") ?? 0L;
            if (!result.TryGetValue(key, out var existing) || bytes > existing)
            {
                result[key] = bytes;
            }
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
        var res = await engine.AggregateAsync(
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

    private async ValueTask<DocsOutcome> ListAllAsync(
        string collection,
        FilterNode filter,
        string[]? select,
        bool missingIsEmpty,
        CancellationToken cancellationToken)
    {
        var collected = new List<StoredDocument>();
        while (true)
        {
            var res = await engine.QueryAsync(
                Db,
                collection,
                new QueryRequest(Where: filter, Sort: [new SortSpec("id")], Select: select, Limit: PageSize, Offset: collected.Count, IncludeTotal: false),
                cancellationToken);
            PageOutcome page = res switch
            {
                QueryResponse r => r,
                CollectionNotFound when missingIsEmpty => new QueryResponse([], 0, PageSize, 0),
                CollectionNotFound nf => new BillingStorageError($"Collection '{nf.Name}' not found."),
                EngineValidationFailure v => new BillingStorageError(v.Message),
                StorageFailure s => new BillingStorageError(s.Detail),
            };
            var finished = page switch
            {
                QueryResponse response => Collect(collected, response.Items),
                BillingStorageError => true,
            };
            if (finished)
            {
                return page switch
                {
                    QueryResponse => collected,
                    BillingStorageError failure => failure,
                };
            }
        }
    }

    private static bool Collect(List<StoredDocument> collected, IReadOnlyList<StoredDocument> items)
    {
        collected.AddRange(items);
        return items.Count < PageSize;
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

    private static long? OptionalLong(IReadOnlyDictionary<string, JsonElement> data, string field) =>
        data.TryGetValue(field, out var element) && element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out var value)
            ? value
            : null;

    private static FilterNode Eq(string field, string value) =>
        new(FilterOperator.Eq, field, Element(writer => writer.WriteStringValue(value)));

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
