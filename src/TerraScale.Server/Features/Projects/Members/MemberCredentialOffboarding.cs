using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Features.Webhooks;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Members;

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

    private sealed record OffboardingPlan(IReadOnlyList<TransactionOperation> Operations, bool Overflow);

    private readonly union OffboardingPlanOutcome(OffboardingPlan, SystemStorageError);

    private readonly union MemberEmailOutcome(string, SystemStorageError);

    private readonly union UserProjectsOutcome(string[], SystemStorageError);

    private readonly union RevokedEntriesOutcome(List<MemberCredentialEntry>, SystemStorageError);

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
        MemberCredentials revoke,
        IReadOnlyCollection<string> keep,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(revoke);
        var planned = await PlanAsync(membership, revoke, keep, cancellationToken);
        return planned switch
        {
            SystemStorageError planFailure => planFailure,
            OffboardingPlan { Overflow: true } plan => new OffboardingDeferred(plan.Operations.Count),
            OffboardingPlan plan => await CommitPlanAsync(context, membership, revoke, plan, cancellationToken),
        };
    }

    public async ValueTask<MemberRevocationOutcome> RevokeAsync(
        HttpContext context,
        string projectId,
        string userId,
        MemberCredentials revoke,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(revoke);
        var outcome = await RevokeCredentialsAsync(context, projectId, userId, revoke, removal: true, cancellationToken);
        if (outcome is SystemStorageError failure)
        {
            return failure;
        }

        var revoked = outcome is List<MemberCredentialEntry> entries ? entries : [];
        foreach (var invite in revoke.PendingInvites)
        {
            var removed = await team.RevokeInviteAsync(invite, cancellationToken);
            if (removed is SystemStorageError inviteFailure)
            {
                return inviteFailure;
            }

            if (removed is bool)
            {
                revoked.Add(MemberCredentials.Entry(invite));
                await AuditInviteAsync(context, projectId, userId, invite, RemovalReason);
            }
        }

        return new MemberOffboardingApplied(revoked);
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

        var revoked = new List<MemberCredentialEntry>();
        foreach (var projectId in projects is string[] projectIds ? projectIds : [])
        {
            var found = await FindAsync(projectId, userId, cancellationToken);
            if (found is SystemStorageError findFailure)
            {
                return findFailure;
            }

            var credentials = found is MemberCredentials located ? located : MemberCredentials.None;
            var outcome = await RevokeCredentialsAsync(context, projectId, userId, credentials, removal: false, cancellationToken);
            if (outcome is SystemStorageError failure)
            {
                return failure;
            }

            if (outcome is List<MemberCredentialEntry> entries)
            {
                revoked.AddRange(entries);
            }
        }

        return new MemberOffboardingApplied(revoked);
    }

    private async ValueTask<RevokedEntriesOutcome> RevokeCredentialsAsync(
        HttpContext context,
        string projectId,
        string userId,
        MemberCredentials credentials,
        bool removal,
        CancellationToken cancellationToken)
    {
        var reason = removal ? RemovalReason : UnverifiedReason;
        var revoked = new List<MemberCredentialEntry>();
        foreach (var key in credentials.ApiKeys)
        {
            var outcome = await systemStore.RevokeApiKeyAsync(projectId, key.Id, cancellationToken);
            if (outcome is SystemStorageError keyFailure)
            {
                return keyFailure;
            }

            if (outcome is bool)
            {
                revoked.Add(MemberCredentials.Entry(key));
                await AuditKeyAsync(context, projectId, userId, key, reason);
            }
        }

        var hooks = removal
            ? await RemoveWebhooksAsync(context, projectId, userId, credentials.Webhooks, revoked, cancellationToken)
            : await DisableWebhooksAsync(context, projectId, userId, credentials.Webhooks, revoked, cancellationToken);
        if (hooks is { } hookFailure)
        {
            return hookFailure;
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
                revoked.Add(MemberCredentials.Entry(client));
                await AuditClientAsync(context, projectId, userId, client, reason);
            }
        }

        return revoked;
    }

    private async ValueTask<SystemStorageError?> RemoveWebhooksAsync(
        HttpContext context,
        string projectId,
        string userId,
        IReadOnlyList<WebhookRecord> hooks,
        List<MemberCredentialEntry> revoked,
        CancellationToken cancellationToken)
    {
        foreach (var hook in hooks)
        {
            if (await ledger.WriteAsync([ledger.DenyWebhook(hook.Id)], cancellationToken) is { } denyFailure)
            {
                return denyFailure;
            }

            var deleted = await webhookStore.DeleteWebhookAsync(projectId, hook.Id, cancellationToken);
            if (deleted is WebhookStorageFailure deleteFailure)
            {
                return new SystemStorageError(deleteFailure.Message);
            }

            revoked.Add(MemberCredentials.Entry(hook));
            await AuditHookAsync(context, projectId, userId, hook, AuditActions.WebhookDeleted, RemovalReason);
        }

        return null;
    }

    private async ValueTask<SystemStorageError?> DisableWebhooksAsync(
        HttpContext context,
        string projectId,
        string userId,
        IReadOnlyList<WebhookRecord> hooks,
        List<MemberCredentialEntry> revoked,
        CancellationToken cancellationToken)
    {
        foreach (var hook in hooks.Where(static hook => hook.Enabled))
        {
            var disabled = await webhookStore.UpdateWebhookAsync(hook, DisableWebhook(), cancellationToken);
            if (disabled is WebhookStorageFailure hookFailure)
            {
                return new SystemStorageError(hookFailure.Message);
            }

            if (disabled is WebhookRecord)
            {
                revoked.Add(MemberCredentials.Entry(hook));
                await AuditHookAsync(context, projectId, userId, hook, AuditActions.WebhookDisabledOnVerification, UnverifiedReason);
            }
        }

        return null;
    }

    private async ValueTask<MemberCommitOutcome> CommitPlanAsync(
        HttpContext context,
        ProjectMembership membership,
        MemberCredentials revoke,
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

        systemStore.ForgetApiKeyUsage(revoke.ApiKeys);
        webhookStore.Invalidate(membership.ProjectId);
        foreach (var key in revoke.ApiKeys)
        {
            await AuditKeyAsync(context, membership.ProjectId, membership.UserId, key, RemovalReason);
        }

        foreach (var hook in revoke.Webhooks)
        {
            await AuditHookAsync(context, membership.ProjectId, membership.UserId, hook, AuditActions.WebhookDeleted, RemovalReason);
        }

        foreach (var client in revoke.OAuthClients)
        {
            await AuditClientAsync(context, membership.ProjectId, membership.UserId, client, RemovalReason);
        }

        foreach (var invite in revoke.PendingInvites)
        {
            await AuditInviteAsync(context, membership.ProjectId, membership.UserId, invite, RemovalReason);
        }

        return new MemberOffboardingApplied(revoke.Entries);
    }

    private async ValueTask<OffboardingPlanOutcome> PlanAsync(
        ProjectMembership membership,
        MemberCredentials revoke,
        IReadOnlyCollection<string> keep,
        CancellationToken cancellationToken)
    {
        var operations = new List<TransactionOperation>
        {
            ledger.DenyMembership(membership.Grant, membership.UserId),
            new(TransactionOpKind.Delete, ProjectTeamStore.MembersCollection, membership.Id),
        };
        foreach (var invite in revoke.PendingInvites)
        {
            operations.Add(new TransactionOperation(TransactionOpKind.Delete, ProjectTeamStore.InvitesCollection, invite.Id));
        }

        foreach (var key in revoke.ApiKeys)
        {
            operations.Add(systemStore.CreateKeyRevocationLedgerOperation(key.Id));
            operations.Add(new TransactionOperation(TransactionOpKind.Delete, SystemStore.ApiKeysCol, key.Id));
        }

        foreach (var hook in revoke.Webhooks)
        {
            operations.Add(ledger.DenyWebhook(hook.Id));
            operations.Add(new TransactionOperation(TransactionOpKind.Delete, WebhookStore.WebhooksCollection, hook.Id));
        }

        foreach (var client in revoke.OAuthClients)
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

        operations.Add(ledger.RecordRemoval(membership.ProjectId, membership.UserId, keep));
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
