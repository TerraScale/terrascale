using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Features.Webhooks;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Members;

public sealed record MemberCreatedCredentials(int ApiKeys, int Webhooks, int OAuthClients);

public sealed record MemberRevokedCredentials(int ApiKeys, int Webhooks, int OAuthClients);

public sealed record RemovedProjectMemberResponse(
    bool Removed,
    string UserId,
    MemberCreatedCredentials CreatedCredentials,
    MemberRevokedCredentials RevokedCredentials);

public sealed record MemberCredentials(
    IReadOnlyList<ApiKeyInfo> ApiKeys,
    IReadOnlyList<WebhookRecord> Webhooks,
    IReadOnlyList<OAuthClientInfo> OAuthClients,
    IReadOnlyList<ProjectInviteInfo> PendingInvites)
{
    public MemberCreatedCredentials Counts => new(ApiKeys.Count, Webhooks.Count, OAuthClients.Count);

    public bool IsEmpty => ApiKeys.Count == 0 && Webhooks.Count == 0 && OAuthClients.Count == 0 && PendingInvites.Count == 0;

    public bool HasCredentials => ApiKeys.Count > 0 || Webhooks.Count > 0 || OAuthClients.Count > 0;
}

public sealed record MemberOffboardingApplied(MemberRevokedCredentials Revoked, int RevokedInvites);

public readonly record struct OffboardingDeferred(int Operations);

public readonly union MemberCredentialsOutcome(MemberCredentials, SystemStorageError);

public readonly union MemberCommitOutcome(MemberOffboardingApplied, OffboardingDeferred, SystemStorageError);

public readonly union MemberRevocationOutcome(MemberOffboardingApplied, SystemStorageError);

public readonly union MemberCredentialsRevocationOutcome(MemberRevokedCredentials, SystemStorageError);

public sealed class MemberCredentialOffboarding(
    SystemStore systemStore,
    WebhookStore webhookStore,
    AuthStore authStore,
    ProjectTeamStore team,
    DocumentEngine engine,
    AuditStore audit,
    AuthLedger ledger)
{
    public const string RemovalReason = "member_removed";

    public const string UnverifiedReason = "email_unverified";

    private static readonly MemberCredentials NoCredentials = new([], [], [], []);

    private sealed record OffboardingPlan(IReadOnlyList<TransactionOperation> Operations, bool Overflow);

    private readonly union OffboardingPlanOutcome(OffboardingPlan, SystemStorageError);

    private readonly union MemberEmailOutcome(string, SystemStorageError);

    private readonly union UserProjectsOutcome(string[], SystemStorageError);

    public async ValueTask<MemberCredentialsOutcome> FindAsync(string projectId, string userId, CancellationToken cancellationToken)
    {
        var keys = await systemStore.ListApiKeysCreatedByAsync(projectId, userId, cancellationToken);
        if (keys is SystemStorageError keyFailure)
        {
            return keyFailure;
        }

        var hooks = await webhookStore.ListWebhookRecordsAsync(projectId, cancellationToken);
        if (hooks is WebhookStorageFailure hookFailure)
        {
            return new SystemStorageError(hookFailure.Message);
        }

        var keyList = keys is IReadOnlyList<ApiKeyInfo> foundKeys ? foundKeys : [];
        var actors = Actors(userId, keyList);
        var clients = await authStore.ListOAuthClientsCreatedByAsync(projectId, actors, cancellationToken);
        if (clients is SystemStorageError clientFailure)
        {
            return clientFailure;
        }

        var email = await EmailOfAsync(userId, cancellationToken);
        if (email is SystemStorageError emailFailure)
        {
            return emailFailure;
        }

        var invites = await team.ListPendingInvitesCreatedByAsync(
            projectId,
            email is string address ? address : null,
            cancellationToken);
        return invites switch
        {
            IReadOnlyList<ProjectInviteInfo> pending => new MemberCredentials(
                keyList,
                [.. (hooks is IReadOnlyList<WebhookRecord> hookList ? hookList : []).Where(hook => CreatedByActor(hook, actors))],
                clients is IReadOnlyList<OAuthClientInfo> clientList ? clientList : [],
                pending),
            SystemStorageError s => s,
        };
    }

    public async ValueTask<MemberCommitOutcome> CommitAsync(
        HttpContext context,
        ProjectMembership membership,
        MemberCredentials credentials,
        bool revokeCreated,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        var planned = await PlanAsync(membership, credentials, revokeCreated, cancellationToken);
        return planned switch
        {
            SystemStorageError planFailure => planFailure,
            OffboardingPlan { Overflow: true } plan => new OffboardingDeferred(plan.Operations.Count),
            OffboardingPlan plan => await CommitPlanAsync(context, membership, credentials, revokeCreated, plan, cancellationToken),
        };
    }

    public async ValueTask<MemberRevocationOutcome> RevokeAsync(
        HttpContext context,
        string projectId,
        string userId,
        MemberCredentials credentials,
        bool revokeCreated,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        var revoked = new MemberRevokedCredentials(0, 0, 0);
        if (revokeCreated)
        {
            var outcome = await RevokeCredentialsAsync(
                context,
                projectId,
                userId,
                credentials,
                RemovalReason,
                AuditActions.WebhookDisabledOnMemberRemoval,
                cancellationToken);
            if (outcome is SystemStorageError failure)
            {
                return failure;
            }

            revoked = outcome is MemberRevokedCredentials counts ? counts : revoked;
        }

        var revokedInvites = 0;
        foreach (var invite in credentials.PendingInvites)
        {
            var removed = await team.RevokeInviteAsync(invite, cancellationToken);
            if (removed is SystemStorageError inviteFailure)
            {
                return inviteFailure;
            }

            if (removed is bool)
            {
                revokedInvites++;
                await AuditInviteAsync(context, projectId, userId, invite, RemovalReason);
            }
        }

        return new MemberOffboardingApplied(revoked, revokedInvites);
    }

    public async ValueTask<MemberRevocationOutcome> RevokeUnverifiedCredentialsAsync(
        HttpContext context,
        string userId,
        CancellationToken cancellationToken)
    {
        var projects = await ProjectIdsAsync(userId, cancellationToken);
        if (projects is SystemStorageError projectFailure)
        {
            return projectFailure;
        }

        var revoked = new MemberRevokedCredentials(0, 0, 0);
        foreach (var projectId in projects is string[] projectIds ? projectIds : [])
        {
            var found = await FindAsync(projectId, userId, cancellationToken);
            if (found is SystemStorageError findFailure)
            {
                return findFailure;
            }

            var credentials = found is MemberCredentials located ? located : NoCredentials;
            var outcome = await RevokeCredentialsAsync(
                context,
                projectId,
                userId,
                credentials,
                UnverifiedReason,
                AuditActions.WebhookDisabledOnVerification,
                cancellationToken);
            if (outcome is SystemStorageError failure)
            {
                return failure;
            }

            if (outcome is MemberRevokedCredentials counts)
            {
                revoked = new MemberRevokedCredentials(revoked.ApiKeys + counts.ApiKeys, revoked.Webhooks + counts.Webhooks, revoked.OAuthClients + counts.OAuthClients);
            }
        }

        return new MemberOffboardingApplied(revoked, 0);
    }

    private async ValueTask<MemberCredentialsRevocationOutcome> RevokeCredentialsAsync(
        HttpContext context,
        string projectId,
        string userId,
        MemberCredentials credentials,
        string reason,
        string webhookAction,
        CancellationToken cancellationToken)
    {
        var revokedKeys = 0;
        var disabledHooks = 0;
        var deletedClients = 0;
        foreach (var key in credentials.ApiKeys)
        {
            var revoked = await systemStore.RevokeApiKeyAsync(projectId, key.Id, cancellationToken);
            if (revoked is SystemStorageError keyFailure)
            {
                return keyFailure;
            }

            if (revoked is bool)
            {
                revokedKeys++;
                await AuditKeyAsync(context, projectId, userId, key, reason);
            }
        }

        foreach (var hook in credentials.Webhooks.Where(static hook => hook.Enabled))
        {
            var disabled = await webhookStore.UpdateWebhookAsync(projectId, hook.Id, DisableWebhook(), cancellationToken);
            if (disabled is WebhookStorageFailure hookFailure)
            {
                return new SystemStorageError(hookFailure.Message);
            }

            if (disabled is WebhookRecord)
            {
                disabledHooks++;
                await AuditHookAsync(context, projectId, userId, hook, webhookAction, reason);
            }
        }

        foreach (var client in credentials.OAuthClients)
        {
            var deleted = await authStore.DeleteOAuthClientAsync(projectId, client.ClientId, cancellationToken);
            if (deleted is SystemStorageError clientFailure)
            {
                return clientFailure;
            }

            if (deleted is OAuthClientDeleted)
            {
                deletedClients++;
                await AuditClientAsync(context, projectId, userId, client, reason);
            }
        }

        return new MemberRevokedCredentials(revokedKeys, disabledHooks, deletedClients);
    }

    private async ValueTask<MemberCommitOutcome> CommitPlanAsync(
        HttpContext context,
        ProjectMembership membership,
        MemberCredentials credentials,
        bool revokeCreated,
        OffboardingPlan plan,
        CancellationToken cancellationToken)
    {
        var committed = await engine.ExecuteTransactionAsync(SystemStore.SystemDb, new TransactionRequest(plan.Operations), cancellationToken);
        var failure = committed switch
        {
            TransactionResponse => (MemberCommitOutcome?)null,
            DocumentNotFound => new OffboardingDeferred(plan.Operations.Count),
            CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
        if (failure is { } notApplied)
        {
            return notApplied;
        }

        systemStore.ForgetApiKeyUsage(credentials.ApiKeys);
        webhookStore.Invalidate(membership.ProjectId);
        if (revokeCreated)
        {
            foreach (var key in credentials.ApiKeys)
            {
                await AuditKeyAsync(context, membership.ProjectId, membership.UserId, key, RemovalReason);
            }

            foreach (var hook in credentials.Webhooks.Where(static hook => hook.Enabled))
            {
                await AuditHookAsync(context, membership.ProjectId, membership.UserId, hook, AuditActions.WebhookDisabledOnMemberRemoval, RemovalReason);
            }

            foreach (var client in credentials.OAuthClients)
            {
                await AuditClientAsync(context, membership.ProjectId, membership.UserId, client, RemovalReason);
            }
        }

        foreach (var invite in credentials.PendingInvites)
        {
            await AuditInviteAsync(context, membership.ProjectId, membership.UserId, invite, RemovalReason);
        }

        return new MemberOffboardingApplied(
            new MemberRevokedCredentials(
                revokeCreated ? credentials.ApiKeys.Count : 0,
                revokeCreated ? credentials.Webhooks.Count(static hook => hook.Enabled) : 0,
                revokeCreated ? credentials.OAuthClients.Count : 0),
            credentials.PendingInvites.Count);
    }

    private async ValueTask<OffboardingPlanOutcome> PlanAsync(
        ProjectMembership membership,
        MemberCredentials credentials,
        bool revokeCreated,
        CancellationToken cancellationToken)
    {
        var operations = new List<TransactionOperation>
        {
            ledger.DenyMembership(membership.Grant, membership.UserId),
            new(TransactionOpKind.Delete, ProjectTeamStore.MembersCollection, membership.Id),
        };
        foreach (var invite in credentials.PendingInvites)
        {
            operations.Add(new TransactionOperation(TransactionOpKind.Delete, ProjectTeamStore.InvitesCollection, invite.Id));
        }

        if (!revokeCreated)
        {
            return new OffboardingPlan([.. operations], false);
        }

        foreach (var key in credentials.ApiKeys)
        {
            operations.Add(systemStore.CreateKeyRevocationLedgerOperation(key.Id));
            operations.Add(new TransactionOperation(TransactionOpKind.Delete, SystemStore.ApiKeysCol, key.Id));
        }

        foreach (var hook in credentials.Webhooks.Where(static hook => hook.Enabled))
        {
            operations.Add(new TransactionOperation(
                TransactionOpKind.Update,
                WebhookStore.WebhooksCollection,
                hook.Id,
                SystemDocuments.BuildJson(DisableWebhook())));
        }

        foreach (var client in credentials.OAuthClients)
        {
            if (operations.Count >= DocumentEngine.MaxTransactionOperations)
            {
                return new OffboardingPlan([], true);
            }

            operations.Add(ledger.DenyClient(client.ClientId));
            operations.Add(new TransactionOperation(TransactionOpKind.Delete, AuthStore.OAuthClientsCol, client.Id));
            var grants = await authStore.ListClientGrantsAsync(client.ClientId, cancellationToken);
            if (grants is SystemStorageError grantFailure)
            {
                return grantFailure;
            }

            var grantList = grants is OAuthClientGrants listed ? listed : new OAuthClientGrants([], []);
            foreach (var codeId in grantList.CodeIds)
            {
                operations.Add(new TransactionOperation(TransactionOpKind.Delete, AuthStore.OAuthCodesCol, codeId));
            }

            foreach (var tokenId in grantList.RefreshTokenIds)
            {
                operations.Add(new TransactionOperation(TransactionOpKind.Delete, AuthStore.RefreshTokensCol, tokenId));
            }
        }

        return new OffboardingPlan([.. operations], operations.Count > DocumentEngine.MaxTransactionOperations);
    }

    private async ValueTask<UserProjectsOutcome> ProjectIdsAsync(string userId, CancellationToken cancellationToken)
    {
        var owned = await systemStore.ListOwnedProjectIdsAsync(userId, cancellationToken);
        if (owned is SystemStorageError ownedFailure)
        {
            return ownedFailure;
        }

        var memberships = await team.ListMembershipsForUserAsync(userId, cancellationToken);
        if (memberships is SystemStorageError membershipFailure)
        {
            return membershipFailure;
        }

        var projectIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var projectId in owned is string[] ownedIds ? ownedIds : [])
        {
            projectIds.Add(projectId);
        }

        if (memberships is IReadOnlyList<ProjectMembership> joined)
        {
            foreach (var membership in joined)
            {
                projectIds.Add(membership.ProjectId);
            }
        }

        return projectIds.ToArray();
    }

    private async ValueTask<MemberEmailOutcome> EmailOfAsync(string userId, CancellationToken cancellationToken)
    {
        var found = await authStore.GetUserByIdAsync(userId, cancellationToken);
        return found switch
        {
            UserInfo user => user.Email,
            UserNotFound => string.Empty,
            SystemStorageError s => s,
        };
    }

    private ValueTask AuditKeyAsync(HttpContext context, string projectId, string userId, ApiKeyInfo key, string reason) =>
        audit.RecordAsync(
            context,
            projectId,
            AuditActions.ApiKeyRevoked,
            AuditTargets.ApiKey,
            key.Id,
            AuditStore.Details(("name", key.Name), ("prefix", key.Prefix), ("reason", reason), ("member", userId)));

    private ValueTask AuditHookAsync(HttpContext context, string projectId, string userId, WebhookRecord hook, string action, string reason) =>
        audit.RecordAsync(
            context,
            projectId,
            action,
            AuditTargets.Webhook,
            hook.Id,
            AuditStore.Details(("reason", reason), ("member", userId)));

    private ValueTask AuditClientAsync(HttpContext context, string projectId, string userId, OAuthClientInfo client, string reason) =>
        audit.RecordAsync(
            context,
            projectId,
            AuditActions.OAuthClientDeleted,
            AuditTargets.OAuthClient,
            client.ClientId,
            AuditStore.Details(("name", client.Name), ("reason", reason), ("member", userId)));

    private ValueTask AuditInviteAsync(HttpContext context, string projectId, string userId, ProjectInviteInfo invite, string reason) =>
        audit.RecordAsync(
            context,
            projectId,
            AuditActions.InviteRevoked,
            AuditTargets.Invite,
            invite.Id,
            AuditStore.Details(("email", invite.Email), ("role", invite.Role), ("reason", reason), ("member", userId)));

    private static string[] Actors(string userId, IReadOnlyList<ApiKeyInfo> keys)
    {
        var actors = new List<string>(keys.Count + 1) { userId };
        foreach (var key in keys)
        {
            actors.Add($"{CredentialAttribution.ApiKeyPrefix}{key.Id}");
        }

        return [.. actors];
    }

    private static bool CreatedByActor(WebhookRecord hook, IReadOnlyList<string> actors) =>
        hook.CreatedBy is { Length: > 0 } actor && actors.Contains(actor);

    private static Dictionary<string, object?> DisableWebhook() => new() { ["enabled"] = false };
}
