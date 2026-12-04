using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Storage;

namespace TerraScale.Server.Features.Billing;

public readonly record struct QuotaAvailable(string Resource, string PlanSlug, long Limit, long Used);

public readonly record struct PlanLimitExceeded(string Resource, string PlanSlug, long Limit, long Used);

public readonly union QuotaCheckOutcome(QuotaAvailable, PlanLimitExceeded, BillingStorageError);

public sealed partial class BillingStore
{
    public const string ProjectsResource = "projects";
    public const string DatabasesResource = "databases";
    public const string BucketsResource = "buckets";
    public const string StorageResource = "storage_bytes";

    private const int IdPageSize = 1000;

    private readonly union CountOutcome(long, BillingStorageError);

    private readonly union IdListOutcome(string[], BillingStorageError);

    public async ValueTask<QuotaCheckOutcome> CheckProjectQuotaAsync(string ownerId, CancellationToken cancellationToken)
    {
        var plan = await ResolveEffectivePlanAsync(ownerId, cancellationToken);
        return plan switch
        {
            PlanInfo info => Evaluate(
                ProjectsResource,
                info,
                info.Limits.MaxProjects,
                await CountAsync(ProjectsCol, Eq("owner_id", ownerId), cancellationToken)),
            BillingNotFound nf => new BillingStorageError(nf.Message),
            BillingStorageError s => s,
        };
    }

    public async ValueTask<QuotaCheckOutcome> CheckDatabaseQuotaAsync(string ownerId, string projectId, CancellationToken cancellationToken)
    {
        var plan = await ResolveEffectivePlanAsync(ownerId, cancellationToken);
        return plan switch
        {
            PlanInfo info => Evaluate(
                DatabasesResource,
                info,
                info.Limits.MaxDatabasesPerProject,
                await CountAsync(DatabasesCol, Eq("project_id", projectId), cancellationToken)),
            BillingNotFound nf => new BillingStorageError(nf.Message),
            BillingStorageError s => s,
        };
    }

    public async ValueTask<QuotaCheckOutcome> CheckBucketQuotaAsync(string ownerId, string projectId, CancellationToken cancellationToken)
    {
        var plan = await ResolveEffectivePlanAsync(ownerId, cancellationToken);
        return plan switch
        {
            PlanInfo info => Evaluate(
                BucketsResource,
                info,
                info.Limits.MaxBucketsPerProject,
                await CountAsync(BucketsCol, Eq("project_id", projectId), cancellationToken)),
            BillingNotFound nf => new BillingStorageError(nf.Message),
            BillingStorageError s => s,
        };
    }

    public async ValueTask<QuotaCheckOutcome> CheckStorageQuotaAsync(string ownerId, CancellationToken cancellationToken)
    {
        var plan = await ResolveEffectivePlanAsync(ownerId, cancellationToken);
        return plan switch
        {
            PlanInfo info => Evaluate(
                StorageResource,
                info,
                info.Limits.MaxStorageBytes,
                await SumOwnerStorageAsync(ownerId, cancellationToken)),
            BillingNotFound nf => new BillingStorageError(nf.Message),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<PlanLookupOutcome> ResolveEffectivePlanAsync(string userId, CancellationToken cancellationToken)
    {
        var found = await FindSubscriptionDocAsync("user_id", userId, cancellationToken);
        return found switch
        {
            StoredDocument doc when GrantsPaidPlan(RequiredString(doc.Data, "status")) => IncludedPlan(doc),
            StoredDocument => await GetPlanBySlugAsync(FreePlanSlug, cancellationToken),
            BillingNotFound => await GetPlanBySlugAsync(FreePlanSlug, cancellationToken),
            BillingStorageError s => s,
        };
    }

    private static bool GrantsPaidPlan(string status) =>
        status is ActiveStatus or TrialingStatus;

    private async ValueTask<CountOutcome> SumOwnerStorageAsync(string ownerId, CancellationToken cancellationToken)
    {
        var projects = await ListAllIdsAsync(ProjectsCol, Eq("owner_id", ownerId), [], cancellationToken);
        return projects switch
        {
            string[] { Length: 0 } => 0L,
            string[] projectIds => await SumProjectsStorageAsync(projectIds, cancellationToken),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<CountOutcome> SumProjectsStorageAsync(string[] projectIds, CancellationToken cancellationToken)
    {
        var buckets = await ListBucketIdsAsync(projectIds.Chunk(QueryLimits.MaxInValues).ToArray(), 0, [], cancellationToken);
        return buckets switch
        {
            string[] { Length: 0 } => 0L,
            string[] bucketIds => await SumBucketBytesAsync(bucketIds.Chunk(QueryLimits.MaxInValues).ToArray(), 0, 0L, cancellationToken),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<IdListOutcome> ListBucketIdsAsync(
        string[][] projectChunks,
        int index,
        List<string> collected,
        CancellationToken cancellationToken)
    {
        if (index >= projectChunks.Length)
        {
            return collected.ToArray();
        }
        var page = await ListAllIdsAsync(
            BucketsCol,
            new FilterNode(FilterOperator.In, "project_id", StringArray(projectChunks[index])),
            [],
            cancellationToken);
        return page switch
        {
            string[] ids => await ListBucketIdsAsync(projectChunks, index + 1, [.. collected, .. ids], cancellationToken),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<CountOutcome> SumBucketBytesAsync(
        string[][] bucketChunks,
        int index,
        long total,
        CancellationToken cancellationToken)
    {
        if (index >= bucketChunks.Length)
        {
            return total;
        }
        var request = new AggregateRequest(
            Where: new FilterNode(FilterOperator.In, "bucket_id", StringArray(bucketChunks[index])),
            Metrics: [new AggregateMetric("total_bytes", AggregateFunction.Sum, "size_bytes")]);
        var res = await engine.AggregateAsync(Db, ObjectsCol, request, cancellationToken);
        return res switch
        {
            AggregateResponse r => await SumBucketBytesAsync(bucketChunks, index + 1, total + AggregateLong(r, "total_bytes"), cancellationToken),
            CollectionNotFound nf => Failed(nf),
            EngineValidationFailure v => Failed(v),
            StorageFailure s => Failed(s),
        };
    }

    private async ValueTask<CountOutcome> CountAsync(string collection, FilterNode filter, CancellationToken cancellationToken)
    {
        var res = await engine.QueryAsync(Db, collection, new QueryRequest(Where: filter, Limit: 1), cancellationToken);
        return res switch
        {
            QueryResponse r => r.Total,
            CollectionNotFound nf => Failed(nf),
            EngineValidationFailure v => Failed(v),
            StorageFailure s => Failed(s),
        };
    }

    private async ValueTask<IdListOutcome> ListAllIdsAsync(
        string collection,
        FilterNode filter,
        List<string> collected,
        CancellationToken cancellationToken)
    {
        var res = await engine.QueryAsync(
            Db,
            collection,
            new QueryRequest(Where: filter, Limit: IdPageSize, Offset: collected.Count),
            cancellationToken);
        return res switch
        {
            QueryResponse r => await AppendIdPageAsync(collection, filter, collected, r, cancellationToken),
            CollectionNotFound nf => Failed(nf),
            EngineValidationFailure v => Failed(v),
            StorageFailure s => Failed(s),
        };
    }

    private async ValueTask<IdListOutcome> AppendIdPageAsync(
        string collection,
        FilterNode filter,
        List<string> collected,
        QueryResponse page,
        CancellationToken cancellationToken)
    {
        collected.AddRange(page.Items.Select(static doc => doc.Id));
        if (page.Items.Count < IdPageSize || collected.Count >= page.Total)
        {
            return collected.ToArray();
        }
        return await ListAllIdsAsync(collection, filter, collected, cancellationToken);
    }

    private static QuotaCheckOutcome Evaluate(string resource, PlanInfo plan, long limit, CountOutcome used) =>
        used switch
        {
            long count when count >= limit => new PlanLimitExceeded(resource, plan.Slug, limit, count),
            long count => new QuotaAvailable(resource, plan.Slug, limit, count),
            BillingStorageError s => s,
        };
}
