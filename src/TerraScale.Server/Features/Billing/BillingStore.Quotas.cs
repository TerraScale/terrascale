using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Infrastructure;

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
    public const string MembersResource = "members";

    private const int IdPageSize = 1000;

    private const string PlatformPlanSlug = "platform";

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
                await CountAsync(ProjectsCol, CustomerProjectsOwnedBy(ownerId), cancellationToken)),
            BillingNotFound nf => new BillingStorageError(nf.Message),
            BillingStorageError s => s,
        };
    }

    public async ValueTask<QuotaCheckOutcome> CheckDatabaseQuotaAsync(string ownerId, string projectId, CancellationToken cancellationToken)
    {
        if (PlatformIdentity.IsPlatformProject(projectId))
        {
            return PlatformExempt(DatabasesResource);
        }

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
        if (PlatformIdentity.IsPlatformProject(projectId))
        {
            return PlatformExempt(BucketsResource);
        }

        var plan = await ResolveEffectivePlanAsync(ownerId, cancellationToken);
        return plan switch
        {
            PlanInfo info => Evaluate(
                BucketsResource,
                info,
                info.Limits.MaxBucketsPerProject,
                await CountBucketsAsync(projectId, cancellationToken)),
            BillingNotFound nf => new BillingStorageError(nf.Message),
            BillingStorageError s => s,
        };
    }

    public async ValueTask<QuotaCheckOutcome> CheckMemberQuotaAsync(
        string ownerId,
        string projectId,
        long seatsInUse,
        CancellationToken cancellationToken)
    {
        if (PlatformIdentity.IsPlatformProject(projectId))
        {
            return PlatformExempt(MembersResource);
        }

        var plan = await ResolveEffectivePlanAsync(ownerId, cancellationToken);
        return plan switch
        {
            PlanInfo info => Evaluate(MembersResource, info, info.Limits.MaxMembersPerProject, seatsInUse),
            BillingNotFound nf => new BillingStorageError(nf.Message),
            BillingStorageError s => s,
        };
    }

    public async ValueTask<QuotaCheckOutcome> CheckStorageQuotaAsync(string ownerId, CancellationToken cancellationToken)
    {
        var plan = await ResolveEffectivePlanAsync(ownerId, cancellationToken);
        return plan switch
        {
            PlanInfo info => EvaluateStorage(info, await SumOwnerStorageBreakdownAsync(ownerId, cancellationToken), ReservedBytes(ownerId)),
            BillingNotFound nf => new BillingStorageError(nf.Message),
            BillingStorageError s => s,
        };
    }

    private static QuotaAvailable PlatformExempt(string resource) =>
        new(resource, PlatformPlanSlug, long.MaxValue, 0);

    private static FilterNode CustomerProjectsOwnedBy(string ownerId) =>
        new(FilterOperator.And, Children: [Eq("owner_id", ownerId), Eq("id", PlatformIdentity.ProjectId) with { Op = FilterOperator.Neq }]);

    private static QuotaCheckOutcome EvaluateStorage(PlanInfo plan, StorageSumOutcome storage, long reserved) =>
        storage switch
        {
            StorageBreakdownBytes bytes => Evaluate(StorageResource, plan, plan.Limits.MaxStorageBytes, bytes.Total + reserved),
            BillingStorageError s => s,
        };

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

    private async ValueTask<CountOutcome> CountBucketsAsync(string projectId, CancellationToken cancellationToken)
    {
        var stats = await fileCatalog.GetProjectStatsAsync(projectId, cancellationToken);
        return stats switch
        {
            ProjectFileStats s => s.BucketCount,
            FileCatalogStorageError e => new BillingStorageError(e.Message),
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
