using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Files;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Tenancy;

public readonly union TenantBucketOutcome(
    BucketInfo,
    SystemValidation,
    SystemNotFound,
    SystemConflict,
    PlanLimitExceeded,
    SystemStorageError,
    TenancyAuthorityUnavailable);

public sealed partial class TenantCatalog
{
    internal async ValueTask<TenantBucketOutcome> CreateBucketAsync(
        ProjectInfo project,
        string tenantId,
        string name,
        TenantAuditActor actor,
        CancellationToken cancellationToken) =>
        authority.Resolve() switch
        {
            TenantAuthorityLocal => await ApplyBucketAsync(project, tenantId, name, actor, cancellationToken),
            TenantAuthorityRemote remote => await authorityClient.SendAsync(
                    remote.Peer,
                    new TenantAuthorityCommand(TenantAuthorityKinds.TenantBucket, project.Id, remote.Peer.Node, config.Region, actor, TenantId: tenantId)
                    {
                        BucketName = name,
                    },
                    cancellationToken) switch
                {
                    TenantAuthorityReply reply => TenantAuthorityReplies.ToBucket(reply),
                    TenancyAuthorityUnavailable unavailable => unavailable,
                },
            TenancyAuthorityUnavailable unavailable => unavailable,
        };

    internal async ValueTask<TenantBucketOutcome> ApplyBucketAsync(
        ProjectInfo project,
        string tenantId,
        string name,
        TenantAuditActor actor,
        CancellationToken cancellationToken)
    {
        if (FileScope.Reserved(name.Trim()))
        {
            return new SystemValidation("This bucket name is reserved.");
        }

        using var quotaGate = await billingStore.AcquireOwnerQuotaGateAsync(project.OwnerId, cancellationToken);
        using var projectGate = await systemStore.AcquireProjectDatabasesGateAsync(project.Id, cancellationToken);
        if (await FileCatalogRefusalAsync(cancellationToken) is { } refusal)
        {
            return refusal;
        }

        return await systemStore.GetTenantAsync(project.Id, tenantId, cancellationToken) switch
        {
            TenantInfo tenant => await billingStore.CheckBucketQuotaAsync(project.OwnerId, project.Id, cancellationToken) switch
            {
                QuotaAvailable => await InsertBucketAsync(tenant, name.Trim(), actor, cancellationToken),
                PlanLimitExceeded exceeded => exceeded,
                BillingStorageError error => new SystemStorageError(error.Message),
            },
            SystemNotFound missing => missing,
            SystemStorageError error => error,
        };
    }

    private async ValueTask<TenantBucketOutcome> InsertBucketAsync(
        TenantInfo tenant,
        string name,
        TenantAuditActor actor,
        CancellationToken cancellationToken)
    {
        var result = await files.CreateBucketAsync(tenant.ProjectId, FileCatalogStore.TenantBucketName(tenant.Id, name), cancellationToken);
        if (result is FileBucketRecord created)
        {
            await audit.RecordAsync(tenant.ProjectId, actor, AuditActions.BucketCreated, AuditTargets.Bucket, created.Name);
        }

        return result switch
        {
            FileBucketRecord bucket => bucket.ToBucketInfo(),
            FileCatalogConflict conflict => new SystemConflict(conflict.Message),
            FileCatalogValidation invalid => new SystemValidation(invalid.Message),
            FileCatalogStorageError error => new SystemStorageError(error.Message),
        };
    }

    internal async ValueTask<TenancyAuthorityUnavailable?> FileCatalogRefusalAsync(CancellationToken cancellationToken)
    {
        if (files.LocalWritesSealed || files.AnySnapshotCopying())
        {
            return TenantAuthority.Syncing();
        }

        var peers = discovery.GetPeers();
        var contacts = new FilePeerContact[peers.Count];
        var needContacts = !files.FileRoutesOpenLatched;
        for (var i = 0; i < peers.Count; i++)
        {
            var node = peers[i].Node;
            contacts[i] = new FilePeerContact(node, needContacts ? discovery.FirstContactAt(node) : null);
        }

        if (!await files.AllPeersCaughtUpAsync(contacts, cancellationToken))
        {
            return TenantAuthority.Syncing();
        }

        return await files.ReadinessAsync(contacts, cancellationToken) switch
        {
            FileRoutesOpen => null,
            FileRoutesImporting => TenantAuthority.Syncing(),
            FileRoutesSyncing => TenantAuthority.Syncing(),
        };
    }
}
