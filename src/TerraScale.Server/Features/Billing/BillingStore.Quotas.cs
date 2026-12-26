using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public readonly record struct QuotaAvailable(string Resource, string PlanSlug, long Limit, long Used)
{
    internal OperationAllowance? Operations { get; init; }
}

public readonly record struct PlanLimitExceeded(string Resource, string PlanSlug, long Limit, long Used)
{
    public bool AssignedPlan { get; init; }

    public bool PlatformOwned { get; init; }
}

public readonly union QuotaCheckOutcome(QuotaAvailable, PlanLimitExceeded, BillingStorageError);

public readonly record struct ProjectDatabaseCapacity(
    long Used,
    long? Limit,
    long? Standard,
    long? Tenant,
    long? People,
    long? Personal,
    long? Tenants);

public readonly union ProjectDatabaseCapacityOutcome(ProjectDatabaseCapacity, BillingStorageError);

public sealed partial class BillingStore
{
    public const string ProjectsResource = "projects";
    public const string DatabasesResource = "databases";
    public const string BucketsResource = "buckets";
    public const string StorageResource = "storage_bytes";
    public const string PersonalDashboardDatabasesResource = "personal_dashboard_databases";
    public const int PersonalDashboardDatabaseLimit = 4;

    private readonly union CountOutcome(long, BillingStorageError);

    private readonly union IdListOutcome(string[], BillingStorageError);

    public readonly union PersonalProjectOutcome(string, BillingNotFound, BillingStorageError);

    public async ValueTask<PersonalProjectOutcome> PersonalProjectAsync(string ownerId, CancellationToken cancellationToken) =>
        await ListAllDocsAsync(ProjectsCol, Eq("personal_owner", ownerId), ["id"], cancellationToken) switch
        {
            IReadOnlyList<StoredDocument> { Count: > 0 } docs => docs[0].Id,
            IReadOnlyList<StoredDocument> => new BillingNotFound("No Personal Project."),
            BillingStorageError error => error,
        };

    public async ValueTask<QuotaCheckOutcome> CheckProjectQuotaAsync(string ownerId, CancellationToken cancellationToken)
    {
        var plan = await ResolveEffectivePlanAsync(ownerId, cancellationToken);
        return plan switch
        {
            PlanInfo { Limits.MaxProjects: < 0 } info => new QuotaAvailable(ProjectsResource, info.Slug, long.MaxValue, 0),
            PlanInfo info => Evaluate(
                ProjectsResource,
                info,
                info.Limits.MaxProjects,
                await CountAsync(ProjectsCol, CustomerProjectsOwnedBy(ownerId), cancellationToken)),
            BillingNotFound nf => new BillingStorageError(nf.Message),
            BillingStorageError s => s,
        };
    }

    public async ValueTask<ProjectDatabaseCapacityOutcome> GetDatabaseCapacityAsync(
        string ownerId,
        string projectId,
        bool includeBreakdown,
        CancellationToken cancellationToken)
    {
        if (PlatformIdentity.IsPlatformProject(projectId))
        {
            return await BuildDatabaseCapacityAsync(projectId, limit: null, includeBreakdown, cancellationToken);
        }

        return await ResolveProjectPlanAsync(ownerId, projectId, cancellationToken) switch
        {
            EffectiveProjectPlan { IsPlatformExempt: true } => await BuildDatabaseCapacityAsync(projectId, limit: null, includeBreakdown, cancellationToken),
            EffectiveProjectPlan { Plan.Limits.MaxDatabasesPerProject: < 0 } => await BuildDatabaseCapacityAsync(projectId, limit: null, includeBreakdown, cancellationToken),
            EffectiveProjectPlan resolved => await BuildDatabaseCapacityAsync(projectId, resolved.Plan.Limits.MaxDatabasesPerProject, includeBreakdown, cancellationToken),
            BillingStorageError s => s,
        };
    }

    private async ValueTask<ProjectDatabaseCapacityOutcome> BuildDatabaseCapacityAsync(
        string projectId,
        long? limit,
        bool includeBreakdown,
        CancellationToken cancellationToken) =>
        includeBreakdown
            ? await databaseCounters.GetCountsAsync(projectId, cancellationToken) switch
            {
                ProjectDatabaseCounts counts => new ProjectDatabaseCapacity(
                    counts.Total,
                    limit,
                    counts.Standard,
                    counts.Tenant,
                    counts.People,
                    counts.Personal,
                    counts.Tenants),
                BillingStorageError s => s,
            }
            : await databaseCounters.GetTotalDatabasesAsync(projectId, cancellationToken) switch
            {
                long total => new ProjectDatabaseCapacity(total, limit, null, null, null, null, null),
                BillingStorageError s => s,
            };

    public async ValueTask<QuotaCheckOutcome> CheckDatabaseQuotaAsync(string ownerId, string projectId, CancellationToken cancellationToken)
    {
        if (PlatformIdentity.IsPlatformProject(projectId))
        {
            return PlatformExempt(DatabasesResource);
        }

        return await ResolveProjectPlanAsync(ownerId, projectId, cancellationToken) switch
        {
            EffectiveProjectPlan { IsPlatformExempt: true } => PlatformExempt(DatabasesResource),
            EffectiveProjectPlan { Plan: { Limits.MaxDatabasesPerProject: < 0 } info } => new QuotaAvailable(DatabasesResource, info.Slug, long.MaxValue, 0),
            EffectiveProjectPlan resolved => Assigned(ownerId, resolved, Evaluate(
                DatabasesResource,
                resolved.Plan,
                resolved.Plan.Limits.MaxDatabasesPerProject,
                ToCountOutcome(await databaseCounters.GetTotalDatabasesAsync(projectId, cancellationToken)))),
            BillingStorageError s => s,
        };
    }

    public async ValueTask<QuotaCheckOutcome> CheckTenantDatabaseQuotaAsync(
        string ownerId,
        string projectId,
        string tenantId,
        bool personalDashboard,
        int adding,
        CancellationToken cancellationToken)
    {
        if (PlatformIdentity.IsPlatformProject(projectId))
        {
            return personalDashboard
                ? EvaluateAdding(
                    PersonalDashboardDatabasesResource,
                    PlatformPlanSlug,
                    PersonalDashboardDatabaseLimit,
                    await CountAsync(
                        DatabasesCol,
                        new FilterNode(FilterOperator.And, Children: [Eq("project_id", projectId), Eq("tenant_id", tenantId)]),
                        cancellationToken),
                    adding)
                : PlatformExempt(DatabasesResource);
        }

        return await ResolveProjectPlanAsync(ownerId, projectId, cancellationToken) switch
        {
            EffectiveProjectPlan { IsPlatformExempt: true } => PlatformExempt(DatabasesResource),
            EffectiveProjectPlan { Plan: { Limits.MaxDatabasesPerProject: < 0 } info } => new QuotaAvailable(DatabasesResource, info.Slug, long.MaxValue, 0),
            EffectiveProjectPlan resolved => Assigned(ownerId, resolved, EvaluateAdding(
                DatabasesResource,
                resolved.Plan.Slug,
                resolved.Plan.Limits.MaxDatabasesPerProject,
                ToCountOutcome(await databaseCounters.GetTotalDatabasesAsync(projectId, cancellationToken)),
                adding)),
            BillingStorageError s => s,
        };
    }

    public async ValueTask<QuotaCheckOutcome> CheckBucketQuotaAsync(string ownerId, string projectId, CancellationToken cancellationToken)
    {
        if (PlatformIdentity.IsPlatformProject(projectId))
        {
            return PlatformExempt(BucketsResource);
        }

        return await ResolveProjectPlanAsync(ownerId, projectId, cancellationToken) switch
        {
            EffectiveProjectPlan { IsPlatformExempt: true } => PlatformExempt(BucketsResource),
            EffectiveProjectPlan { Plan: { Limits.MaxBucketsPerProject: < 0 } info } => new QuotaAvailable(BucketsResource, info.Slug, long.MaxValue, 0),
            EffectiveProjectPlan resolved => Assigned(ownerId, resolved, Evaluate(
                BucketsResource,
                resolved.Plan,
                resolved.Plan.Limits.MaxBucketsPerProject,
                await CountBucketsAsync(projectId, cancellationToken))),
            BillingStorageError s => s,
        };
    }

    public async ValueTask<QuotaCheckOutcome> CheckTeamAccessAsync(string ownerId, string projectId, CancellationToken cancellationToken) =>
        await ResolveProjectPlanAsync(ownerId, projectId, cancellationToken) switch
        {
            EffectiveProjectPlan { IsPlatformExempt: true } => PlatformExempt(ProjectsResource),
            EffectiveProjectPlan { Plan: { Limits.MaxProjects: < 0 } info } => new QuotaAvailable(ProjectsResource, info.Slug, long.MaxValue, 0),
            EffectiveProjectPlan { Plan: { Limits.MaxProjects: > 1 } info } => new QuotaAvailable(ProjectsResource, info.Slug, info.Limits.MaxProjects, 0),
            EffectiveProjectPlan resolved => Assigned(ownerId, resolved, new PlanLimitExceeded(ProjectsResource, resolved.Plan.Slug, resolved.Plan.Limits.MaxProjects, 1)),
            BillingStorageError s => s,
        };

    public async ValueTask<QuotaCheckOutcome> CheckStorageQuotaAsync(string ownerId, string projectId, CancellationToken cancellationToken)
    {
        var resolvedOutcome = await ResolveProjectPlanAsync(ownerId, projectId, cancellationToken);
        if (resolvedOutcome is BillingStorageError resolveError)
        {
            return resolveError;
        }

        var resolved = resolvedOutcome switch
        {
            EffectiveProjectPlan value => value,
            BillingStorageError => throw new InvalidOperationException(),
        };
        if (resolved.IsPlatformExempt || resolved.Plan.Limits.MaxStorageBytes <= 0)
        {
            return PlatformExempt(StorageResource);
        }

        if (resolved.IsProjectOverride)
        {
            return Assigned(ownerId, resolved, await WithMeasuredProjectStorageAsync(
                projectId,
                (storage, reserved) => EvaluateStorage(resolved.Plan, resolved.Plan.Limits.MaxStorageBytes, storage, reserved),
                cancellationToken));
        }

        var account = resolved.OwnerBilling!;
        var limit = await StorageLimitAsync(ownerId, account.Effective, account.Subscription, EligibleUsage(account), cancellationToken);
        return await WithMeasuredStorageAsync(
            ownerId,
            (storage, reserved) => EvaluateStorage(account.Effective, limit, storage, reserved),
            cancellationToken);
    }

    public QuotaCheckOutcome MarkAssignedPlan(string ownerId, string projectId, QuotaCheckOutcome outcome) =>
        outcome is PlanLimitExceeded exceeded ? MarkAssignedPlan(ownerId, projectId, exceeded) : outcome;

    public PlanLimitExceeded MarkAssignedPlan(string ownerId, string projectId, PlanLimitExceeded exceeded) =>
        exceeded.AssignedPlan || (_cache.TryGetCachedProjectPlanOverride(projectId, out var grant) && grant is { PlanSlug: not PlatformPlanSlug })
            ? exceeded with { AssignedPlan = true, PlatformOwned = systemStore.TryIsKnownPlatformOwner(ownerId) }
            : exceeded;

    private static QuotaAvailable PlatformExempt(string resource) =>
        new(resource, PlatformPlanSlug, long.MaxValue, 0);

    private static FilterNode CustomerProjectsOwnedBy(string ownerId) =>
        new(FilterOperator.And, Children:
        [
            Eq("owner_id", ownerId),
            Neq("id", PlatformIdentity.ProjectId),
            new FilterNode(FilterOperator.IsNull, SystemStore.DeletingAtField),
        ]);

    private static QuotaCheckOutcome EvaluateStorage(PlanInfo plan, CountOutcome limit, StorageSumOutcome storage, long reserved) =>
        (storage, limit) switch
        {
            (StorageBreakdownBytes bytes, long cap) => Evaluate(StorageResource, plan, cap, bytes.Total + reserved),
            (StorageBreakdownBytes bytes, BillingStorageError) when bytes.Total + reserved < plan.Limits.MaxStorageBytes =>
                Evaluate(StorageResource, plan, plan.Limits.MaxStorageBytes, bytes.Total + reserved),
            (StorageBreakdownBytes, BillingStorageError error) => error,
            (BillingStorageError s, _) => s,
        };

    private async ValueTask<PlanLookupOutcome> ResolveEffectivePlanAsync(string userId, CancellationToken cancellationToken)
    {
        var billing = await ReadAccountBillingAsync(userId, cancellationToken);
        return billing switch
        {
            AccountBilling account => account.Effective,
            BillingNotFound nf => nf,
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
        var res = await engine.CountDocumentsAsync(Db, collection, filter, cancellationToken);
        return res switch
        {
            long count => count,
            CollectionNotFound nf => Failed(nf),
            EngineValidationFailure v => Failed(v),
            StorageFailure s => Failed(s),
        };
    }

    private async ValueTask<IdListOutcome> ListCustomerProjectIdsAsync(string ownerId, CancellationToken cancellationToken) =>
        await ListAllDocsAsync(ProjectsCol, CustomerProjectsOwnedBy(ownerId), ["id"], cancellationToken) switch
        {
            IReadOnlyList<StoredDocument> docs => docs.Select(static doc => doc.Id).ToArray(),
            BillingStorageError s => s,
        };

    private static CountOutcome ToCountOutcome(ProjectDatabaseCountOutcome outcome) => outcome switch
    {
        long count => count,
        BillingStorageError s => s,
    };

    private static QuotaCheckOutcome Evaluate(string resource, PlanInfo plan, long limit, CountOutcome used) =>
        used switch
        {
            long count when count >= limit => new PlanLimitExceeded(resource, plan.Slug, limit, count),
            long count => new QuotaAvailable(resource, plan.Slug, limit, count),
            BillingStorageError s => s,
        };

    private QuotaCheckOutcome Assigned(string ownerId, EffectiveProjectPlan resolved, QuotaCheckOutcome outcome) =>
        resolved.IsProjectOverride && outcome is PlanLimitExceeded exceeded
            ? exceeded with { AssignedPlan = true, PlatformOwned = systemStore.TryIsKnownPlatformOwner(ownerId) }
            : outcome;

    private static QuotaCheckOutcome EvaluateAdding(string resource, string planSlug, long limit, CountOutcome used, int adding) =>
        used switch
        {
            long count when count + adding > limit => new PlanLimitExceeded(resource, planSlug, limit, count),
            long count => new QuotaAvailable(resource, planSlug, limit, count),
            BillingStorageError s => s,
        };
}
