using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Storage;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Databases.SchemaVersions;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Features.Tiering;

namespace TerraScale.Server.Infrastructure;

public sealed partial class SystemStore
{
    private static readonly SortSpec[] DirectoryIdOrder = [new("id")];

    private static readonly string[] ResidencySummaryFields =
    [
        "database_key",
        "tier",
        "raw_bytes",
        "compressed_bytes",
    ];

    private static readonly string[] TenantSummaryFields =
    [
        "project_id",
        "display_name",
        "type",
    ];

    private static readonly IReadOnlyDictionary<string, DatabaseStorageSummary> EmptyStorageSummaries =
        new Dictionary<string, DatabaseStorageSummary>(0, StringComparer.Ordinal);

    private static readonly IReadOnlyDictionary<string, TenantDirectorySummary> EmptyTenantSummaries =
        new Dictionary<string, TenantDirectorySummary>(0, StringComparer.Ordinal);

    private static readonly Dictionary<string, ResidencyMetadata> EmptyResidency = new(0, StringComparer.Ordinal);

    private readonly record struct ResidencyMetadata(string Tier, long RawBytes, long CompressedBytes);

    private readonly record struct LocalDiskMeasured(long Bytes);

    private readonly record struct LocalDiskMissing;

    private readonly record struct LocalDiskUnmeasured;

    private readonly union LocalDiskMeasureOutcome(LocalDiskMeasured, LocalDiskMissing, LocalDiskUnmeasured);

    private readonly record struct UnresolvedStorageItem(int Index, LocalDiskMeasureOutcome Disk);

    public ValueTask<DatabaseStorageSummaryBatchOutcome> BatchDatabaseStorageSummariesAsync(
        string projectId,
        IReadOnlyList<DatabaseInfo> databases,
        CancellationToken cancellationToken) =>
        BatchDatabaseStorageSummariesAsync(projectId, databases, knownRegions: null, replication: null, cancellationToken);

    public async ValueTask<DatabaseStorageSummaryBatchOutcome> BatchDatabaseStorageSummariesAsync(
        string projectId,
        IReadOnlyList<DatabaseInfo> databases,
        IReadOnlyList<string>? knownRegions,
        ReplicationCoordinator? replication,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectId);
        ArgumentNullException.ThrowIfNull(databases);
        if (databases.Count == 0)
        {
            return EmptyStorageSummaries;
        }

        if (databases.Count > MaxDirectorySummaryBatch)
        {
            return new StorageSummarySkipped();
        }

        var summaries = new Dictionary<string, DatabaseStorageSummary>(databases.Count, StringComparer.Ordinal);
        List<UnresolvedStorageItem>? unresolved = null;
        var engineKeys = new string[databases.Count];
        for (var i = 0; i < databases.Count; i++)
        {
            var db = databases[i];
            var effectiveRegions = knownRegions is { Count: > 0 }
                ? DatabaseRegions.EffectiveRegions(db.Regions, knownRegions)
                : db.Regions;
            if (!DatabaseRegions.AllowsRegion(effectiveRegions, config.Region))
            {
                summaries[db.Name] = new DatabaseStorageSummary(null, null, DatabaseStorageStates.Remote);
                continue;
            }

            var engineKey = ResolveEngineKey(projectId, db.Name);
            engineKeys[i] = engineKey;
            if (replication is not null && replication.IsUnfinished(engineKey))
            {
                summaries[db.Name] = new DatabaseStorageSummary(null, StorageTier.Hot, DatabaseStorageStates.Unavailable);
                continue;
            }

            var slot = engine.HotCache.Peek(engineKey);
            if (slot is { State: HotState.Hot } && PositiveOrNull(slot.DiskBytes) is { } hotBytes)
            {
                summaries[db.Name] = new DatabaseStorageSummary(hotBytes, StorageTier.Hot, DatabaseStorageStates.Measured);
                continue;
            }

            var disk = MeasureLocalDisk(engine.ResolveDatabasePath(engineKey));
            if (disk is LocalDiskMeasured measured)
            {
                summaries[db.Name] = new DatabaseStorageSummary(measured.Bytes, StorageTier.Hot, DatabaseStorageStates.Measured);
                continue;
            }

            (unresolved ??= new List<UnresolvedStorageItem>(databases.Count - i)).Add(new UnresolvedStorageItem(i, disk));
        }

        if (unresolved is null)
        {
            return summaries;
        }

        var residencyIds = new string[unresolved.Count];
        for (var i = 0; i < unresolved.Count; i++)
        {
            residencyIds[i] = TieredStorageStore.DocumentId(engine.NodeId, engineKeys[unresolved[i].Index]);
        }

        var residencyQuery = await engine.QueryAsync(
            SystemDb,
            TieredStorageStore.Collection,
            new QueryRequest(
                Where: new FilterNode(FilterOperator.In, "id", ToStringArrayElement(residencyIds)),
                Sort: DirectoryIdOrder,
                Select: ResidencySummaryFields,
                Limit: residencyIds.Length,
                IncludeTotal: false),
            cancellationToken);

        Dictionary<string, ResidencyMetadata>? residencyByKey = residencyQuery switch
        {
            QueryResponse response => ReadResidencyMetadata(response.Items),
            CollectionNotFound => EmptyResidency,
            EngineValidationFailure => null,
            StorageFailure => null,
        };

        for (var i = 0; i < unresolved.Count; i++)
        {
            var item = unresolved[i];
            var db = databases[item.Index];
            var engineKey = engineKeys[item.Index];
            var slot = engine.HotCache.Peek(engineKey);
            if (residencyByKey is null)
            {
                var tier = slot is { State: HotState.Hot } ? StorageTier.Hot : null;
                summaries[db.Name] = new DatabaseStorageSummary(null, tier, DatabaseStorageStates.Unavailable);
                continue;
            }

            var hasResidency = residencyByKey.TryGetValue(engineKey, out var residency);
            if (slot is { State: HotState.Hot })
            {
                var bytes = PositiveOrNull(slot.DiskBytes)
                    ?? (hasResidency ? PositiveOrNull(residency.RawBytes) : null);
                summaries[db.Name] = bytes is { } measuredBytes
                    ? new DatabaseStorageSummary(measuredBytes, StorageTier.Hot, DatabaseStorageStates.Measured)
                    : new DatabaseStorageSummary(null, StorageTier.Hot, DatabaseStorageStates.Unavailable);
            }
            else if (hasResidency)
            {
                if (string.Equals(residency.Tier, StorageTier.Cold, StringComparison.Ordinal))
                {
                    var bytes = PositiveOrNull(residency.RawBytes) ?? PositiveOrNull(residency.CompressedBytes);
                    summaries[db.Name] = new DatabaseStorageSummary(bytes, StorageTier.Cold, DatabaseStorageStates.Remote);
                }
                else
                {
                    var bytes = PositiveOrNull(residency.RawBytes);
                    summaries[db.Name] = bytes is { } measuredBytes
                        ? new DatabaseStorageSummary(measuredBytes, residency.Tier, DatabaseStorageStates.Measured)
                        : new DatabaseStorageSummary(null, residency.Tier, DatabaseStorageStates.Unavailable);
                }
            }
            else
            {
                summaries[db.Name] = ResolveUnmaterializedStorage(db, item.Disk);
            }
        }

        return summaries;
    }

    public async ValueTask<TenantDirectorySummaryBatchOutcome> BatchTenantSummariesAsync(
        string projectId,
        IReadOnlyList<DatabaseInfo> databases,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectId);
        ArgumentNullException.ThrowIfNull(databases);
        if (databases.Count == 0)
        {
            return EmptyTenantSummaries;
        }

        if (databases.Count > MaxDirectoryTenantBatch)
        {
            return new TenantSummarySkipped();
        }

        List<string>? tenantIds = null;
        HashSet<string>? seen = null;
        for (var i = 0; i < databases.Count; i++)
        {
            if (databases[i].Tenant?.TenantId is { Length: > 0 } tenantId)
            {
                seen ??= new HashSet<string>(StringComparer.Ordinal);
                if (seen.Add(tenantId))
                {
                    (tenantIds ??= []).Add(tenantId);
                }
            }
        }

        if (tenantIds is null || tenantIds.Count == 0)
        {
            return EmptyTenantSummaries;
        }

        var query = await engine.QueryAsync(
            SystemDb,
            TenantsCol,
            new QueryRequest(
                Where: new FilterNode(FilterOperator.In, "id", ToStringArrayElement(tenantIds)),
                Sort: DirectoryIdOrder,
                Select: TenantSummaryFields,
                Limit: tenantIds.Count,
                IncludeTotal: false),
            cancellationToken);

        return query switch
        {
            QueryResponse response => ReadTenantSummaries(projectId, response.Items),
            CollectionNotFound => EmptyTenantSummaries,
            EngineValidationFailure => new TenantSummarySkipped(),
            StorageFailure => new TenantSummarySkipped(),
        };
    }

    private static DatabaseStorageSummary ResolveUnmaterializedStorage(
        DatabaseInfo db,
        LocalDiskMeasureOutcome disk) =>
        disk switch
        {
            LocalDiskMeasured measured => new DatabaseStorageSummary(measured.Bytes, StorageTier.Hot, DatabaseStorageStates.Measured),
            LocalDiskUnmeasured => new DatabaseStorageSummary(null, null, DatabaseStorageStates.Unavailable),
            LocalDiskMissing => SchemaRolloutService.IsCatalogPending(db)
                ? new DatabaseStorageSummary(null, null, DatabaseStorageStates.Empty)
                : new DatabaseStorageSummary(null, null, DatabaseStorageStates.Unavailable),
        };

    private static LocalDiskMeasureOutcome MeasureLocalDisk(string path)
    {
        try
        {
            var main = new FileInfo(path);
            if (!main.Exists)
            {
                return new LocalDiskMissing();
            }

            var total = main.Length;
            var wal = new FileInfo($"{path}-wal");
            if (wal.Exists)
            {
                total += wal.Length;
            }

            var shm = new FileInfo($"{path}-shm");
            if (shm.Exists)
            {
                total += shm.Length;
            }

            return total > 0 ? new LocalDiskMeasured(total) : new LocalDiskUnmeasured();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new LocalDiskUnmeasured();
        }
    }

    private static Dictionary<string, ResidencyMetadata> ReadResidencyMetadata(IReadOnlyList<StoredDocument> docs)
    {
        var map = new Dictionary<string, ResidencyMetadata>(docs.Count, StringComparer.Ordinal);
        for (var i = 0; i < docs.Count; i++)
        {
            var doc = docs[i];
            if (GetOptionalString(doc, "database_key") is not { Length: > 0 } key)
            {
                continue;
            }

            var tier = GetOptionalString(doc, "tier") ?? StorageTier.Hot;
            var rawBytes = GetOptionalLong(doc, "raw_bytes");
            var compressedBytes = GetOptionalLong(doc, "compressed_bytes");
            map[key] = new ResidencyMetadata(tier, rawBytes, compressedBytes);
        }

        return map;
    }

    private static Dictionary<string, TenantDirectorySummary> ReadTenantSummaries(string projectId, IReadOnlyList<StoredDocument> docs)
    {
        var map = new Dictionary<string, TenantDirectorySummary>(docs.Count, StringComparer.Ordinal);
        for (var i = 0; i < docs.Count; i++)
        {
            var doc = docs[i];
            if (!string.Equals(projectId, GetOptionalString(doc, "project_id"), StringComparison.Ordinal)
                || GetOptionalString(doc, "display_name") is not { Length: > 0 } displayName
                || GetOptionalString(doc, "type") is not { Length: > 0 } type)
            {
                continue;
            }

            map[doc.Id] = new TenantDirectorySummary(displayName, type);
        }

        return map;
    }

    private static long GetOptionalLong(StoredDocument doc, string field) =>
        doc.Data.TryGetValue(field, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var value)
            ? value
            : 0L;

    private static long? PositiveOrNull(long value) => value > 0 ? value : null;
}
