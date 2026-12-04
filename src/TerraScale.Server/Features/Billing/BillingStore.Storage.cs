using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Storage;
using TerraScale.Server.Features.Backups;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public readonly record struct StorageBreakdownBytes(long ObjectBytes, long DatabaseBytes, long BackupBytes)
{
    public long Total => ObjectBytes + DatabaseBytes + BackupBytes;
}

public sealed partial class BillingStore
{
    private const int DocPageSize = 500;

    private readonly union StorageSumOutcome(StorageBreakdownBytes, BillingStorageError);

    private readonly union DocListOutcome(List<StoredDocument>, BillingStorageError);

    private async ValueTask<StorageSumOutcome> SumOwnerStorageBreakdownAsync(string ownerId, CancellationToken cancellationToken)
    {
        var projects = await ListAllIdsAsync(ProjectsCol, Eq("owner_id", ownerId), [], cancellationToken);
        return projects switch
        {
            string[] { Length: 0 } => new StorageBreakdownBytes(0, 0, 0),
            string[] projectIds => await SumProjectsBreakdownAsync(projectIds, cancellationToken),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<StorageSumOutcome> SumProjectsBreakdownAsync(string[] projectIds, CancellationToken cancellationToken)
    {
        long objectBytes = 0;
        long databaseBytes = 0;
        long backupBytes = 0;
        foreach (var chunk in projectIds.Chunk(QueryLimits.MaxInValues))
        {
            var inProjects = new FilterNode(FilterOperator.In, "project_id", StringArray(chunk));
            var buckets = await ListAllIdsAsync(BucketsCol, inProjects, [], cancellationToken);
            if (buckets is BillingStorageError bucketFailure)
            {
                return bucketFailure;
            }

            var bucketIds = buckets is string[] ids ? ids : [];
            var objects = bucketIds.Length == 0
                ? 0L
                : await SumBucketBytesAsync(bucketIds.Chunk(QueryLimits.MaxInValues).ToArray(), 0, 0L, cancellationToken);
            if (objects is BillingStorageError objectFailure)
            {
                return objectFailure;
            }

            var databases = await SumDatabaseBytesAsync(inProjects, cancellationToken);
            if (databases is BillingStorageError databaseFailure)
            {
                return databaseFailure;
            }

            var backups = await SumFieldAsync(
                BackupStore.BackupsCollection,
                new FilterNode(FilterOperator.And, Children: [inProjects, Eq("status", BackupStatus.Completed)]),
                "compressed_bytes",
                cancellationToken);
            if (backups is BillingStorageError backupFailure)
            {
                return backupFailure;
            }

            objectBytes += objects is long o ? o : 0;
            databaseBytes += databases is long d ? d : 0;
            backupBytes += backups is long b ? b : 0;
        }

        return new StorageBreakdownBytes(objectBytes, databaseBytes, backupBytes);
    }

    private async ValueTask<CountOutcome> SumDatabaseBytesAsync(FilterNode inProjects, CancellationToken cancellationToken)
    {
        var databases = await ListAllDocsAsync(DatabasesCol, inProjects, cancellationToken);
        if (databases is not List<StoredDocument> databaseDocs)
        {
            return databases is BillingStorageError failure ? failure : 0L;
        }

        var cold = await ColdDatabaseBytesAsync(inProjects, cancellationToken);
        if (cold is not Dictionary<string, long> coldBytes)
        {
            return cold is BillingStorageError coldFailure ? coldFailure : 0L;
        }

        long total = 0;
        for (var i = 0; i < databaseDocs.Count; i++)
        {
            var key = SystemStore.ProjectDbKey(RequiredString(databaseDocs[i].Data, "project_id"), RequiredString(databaseDocs[i].Data, "name"));
            var local = DatabaseFileBytes(engine.ResolveDatabasePath(key));
            total += local > 0 ? local : coldBytes.GetValueOrDefault(key);
        }

        return total;
    }

    private readonly union ColdBytesOutcome(Dictionary<string, long>, BillingStorageError);

    private async ValueTask<ColdBytesOutcome> ColdDatabaseBytesAsync(FilterNode inProjects, CancellationToken cancellationToken)
    {
        var states = await ListAllDocsAsync(
            TieredStorageStore.Collection,
            new FilterNode(FilterOperator.And, Children: [inProjects, Eq("tier", StorageTier.Cold)]),
            cancellationToken,
            missingIsEmpty: true);
        return states switch
        {
            List<StoredDocument> docs => DeduplicateColdBytes(docs),
            BillingStorageError s => s,
        };
    }

    private static Dictionary<string, long> DeduplicateColdBytes(List<StoredDocument> docs)
    {
        var result = new Dictionary<string, long>(StringComparer.Ordinal);
        for (var i = 0; i < docs.Count; i++)
        {
            var key = RequiredString(docs[i].Data, "database_key");
            var bytes = OptionalLong(docs[i].Data, "raw_bytes") ?? OptionalLong(docs[i].Data, "compressed_bytes") ?? 0L;
            if (!result.TryGetValue(key, out var existing) || bytes > existing)
            {
                result[key] = bytes;
            }
        }

        return result;
    }

    private async ValueTask<CountOutcome> SumFieldAsync(string collection, FilterNode filter, string field, CancellationToken cancellationToken)
    {
        var request = new AggregateRequest(Where: filter, Metrics: [new AggregateMetric("total", AggregateFunction.Sum, field)]);
        var res = await engine.AggregateAsync(Db, collection, request, cancellationToken);
        return res switch
        {
            AggregateResponse r => AggregateLong(r, "total"),
            CollectionNotFound => 0L,
            EngineValidationFailure v => Failed(v),
            StorageFailure s => Failed(s),
        };
    }

    private readonly union PageOutcome(QueryResponse, BillingStorageError);

    private async ValueTask<DocListOutcome> ListAllDocsAsync(
        string collection,
        FilterNode filter,
        CancellationToken cancellationToken,
        bool missingIsEmpty = false)
    {
        var collected = new List<StoredDocument>();
        while (true)
        {
            var res = await engine.QueryAsync(
                Db,
                collection,
                new QueryRequest(Where: filter, Limit: DocPageSize, Offset: collected.Count),
                cancellationToken);
            PageOutcome outcome = res switch
            {
                QueryResponse r => r,
                CollectionNotFound when missingIsEmpty => new QueryResponse([], 0, DocPageSize, 0),
                CollectionNotFound nf => Failed(nf),
                EngineValidationFailure v => Failed(v),
                StorageFailure s => Failed(s),
            };
            if (outcome is BillingStorageError failure)
            {
                return failure;
            }

            var page = outcome is QueryResponse response ? response : new QueryResponse([], 0, DocPageSize, 0);
            collected.AddRange(page.Items);
            if (page.Items.Count < DocPageSize || collected.Count >= page.Total)
            {
                return collected;
            }
        }
    }

    private static long DatabaseFileBytes(string path) => FileBytes(path) + FileBytes(path + "-wal");

    private static long FileBytes(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : 0;
        }
        catch (IOException)
        {
            return 0;
        }
        catch (UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private static long? OptionalLong(IReadOnlyDictionary<string, JsonElement> data, string field) =>
        data.TryGetValue(field, out var element) && element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out var value)
            ? value
            : null;
}
