using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Consistency;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Tenancy;

public sealed class TenantAuthorityDatabases(
    SystemStore systemStore,
    BillingStore billingStore,
    FeatureGateStore features,
    ServerConfig config,
    PeerDiscovery discovery,
    TenantAuthority authority,
    TenantAuthorityClient authorityClient,
    StrongAuthority strong,
    TenantAudit audit)
{
    private const string RegionsResource = "regions_per_database";

    public async ValueTask<CoordinatedDatabaseOutcome> CreateAsync(
        ProjectInfo project,
        string name,
        IReadOnlyList<string>? regions,
        string consistency,
        TenantAuditActor actor,
        CancellationToken cancellationToken) =>
        authority.Resolve() switch
        {
            TenantAuthorityLocal => await ApplyAsync(project, name, regions, consistency, actor, config.Region, cancellationToken),
            TenantAuthorityRemote remote => await authorityClient.SendAsync(
                    remote.Peer,
                    new TenantAuthorityCommand(
                        consistency is DatabaseConsistency.Eventual ? TenantAuthorityKinds.Database : TenantAuthorityKinds.ConsistentDatabase,
                        project.Id,
                        remote.Peer.Node,
                        config.Region,
                        actor,
                        DatabaseName: name,
                        Regions: regions)
                    {
                        Consistency = consistency,
                    },
                    cancellationToken) switch
                {
                    TenantAuthorityReply reply => TenantAuthorityReplies.ToDatabase(reply),
                    TenancyAuthorityUnavailable unavailable => unavailable,
                },
            TenancyAuthorityUnavailable unavailable => unavailable,
        };

    internal async ValueTask<CoordinatedDatabaseOutcome> ApplyAsync(
        ProjectInfo project,
        string name,
        IReadOnlyList<string>? requested,
        string consistency,
        TenantAuditActor actor,
        string preferredRegion,
        CancellationToken cancellationToken)
    {
        if (name.Trim().StartsWith(TenantIdentity.DatabasePrefix, StringComparison.Ordinal))
        {
            return new SystemValidation($"Database names starting with '{TenantIdentity.DatabasePrefix}' are reserved for tenant databases.");
        }

        var resolved = DatabaseRegions.ResolveRequested(requested, DatabaseRegions.KnownRegions(config, discovery));
        return resolved switch
        {
            InvalidDatabaseRegions invalid => new SystemValidation(invalid.Message),
            ResolvedDatabaseRegions chosen => await PlatformFeatures.CheckAsync(features, PlatformFeatures.Databases, project.OwnerId, cancellationToken) switch
            {
                PlatformFeatureEnabled => await ReserveAsync(project, name, chosen.Regions, requested is null, consistency, actor, preferredRegion, cancellationToken),
                PlatformFeatureDisabled => new TenancyFeatureDisabled(),
                SystemStorageError error => error,
            },
        };
    }

    private async ValueTask<CoordinatedDatabaseOutcome> ReserveAsync(
        ProjectInfo project,
        string name,
        IReadOnlyList<string> regions,
        bool useDefault,
        string consistency,
        TenantAuditActor actor,
        string preferredRegion,
        CancellationToken cancellationToken)
    {
        using var gate = await billingStore.AcquireOwnerQuotaGateAsync(project.OwnerId, cancellationToken);
        var quota = await billingStore.CheckDatabaseQuotaAsync(project.OwnerId, project.Id, cancellationToken);
        return quota switch
        {
            QuotaAvailable plan when PlanLimits.RegionsFor(plan.PlanSlug) is { } limit && regions.Count > limit && !useDefault =>
                billingStore.MarkAssignedPlan(project.OwnerId, project.Id, new PlanLimitExceeded(RegionsResource, plan.PlanSlug, limit, regions.Count)),
            QuotaAvailable plan when PlanLimits.RegionsFor(plan.PlanSlug) is { } limit && regions.Count > limit =>
                await CreateAsync(
                    project.Id,
                    name,
                    [.. regions
                        .OrderByDescending(region => string.Equals(region, preferredRegion, StringComparison.OrdinalIgnoreCase))
                        .Take(limit)],
                    consistency,
                    actor,
                    cancellationToken),
            QuotaAvailable => await CreateAsync(project.Id, name, regions, consistency, actor, cancellationToken),
            PlanLimitExceeded exceeded => await systemStore.GetDatabaseByNameAsync(project.Id, name.Trim(), cancellationToken) switch
            {
                DatabaseInfo existing => new SystemConflict($"Database '{existing.Name}' already exists in project."),
                SystemNotFound => exceeded,
                SystemStorageError error => error,
            },
            BillingStorageError error => new SystemStorageError(error.Message),
        };
    }

    private async ValueTask<CoordinatedDatabaseOutcome> CreateAsync(
        string projectId,
        string name,
        IReadOnlyList<string> regions,
        string consistency,
        TenantAuditActor actor,
        CancellationToken cancellationToken)
    {
        if (consistency is not DatabaseConsistency.Eventual && await strong.WhyNotOfferedAsync(regions, consistency, cancellationToken) is { } reason)
        {
            return new SystemConflict(reason, StrongAuthority.NotOfferedCode);
        }

        var created = await systemStore.CreateDatabaseAsync(
            projectId,
            name,
            regions,
            DatabaseRegions.AllowsRegion(regions, config.Region),
            cancellationToken,
            consistency: consistency);
        if (created is DatabaseInfo recorded)
        {
            await audit.RecordAsync(
                projectId,
                actor,
                AuditActions.DatabaseCreated,
                AuditTargets.Database,
                recorded.Name,
                AuditStore.Details(("id", recorded.Id)));
        }

        return created switch
        {
            DatabaseInfo database => database,
            SystemConflict conflict => conflict,
            SystemValidation invalid => invalid,
            SystemStorageError error => error,
        };
    }
}
