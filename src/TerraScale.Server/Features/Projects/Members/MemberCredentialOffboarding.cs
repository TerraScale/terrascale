using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Auth.OAuth;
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

    private const string InvitedByField = "invited_by";

    private sealed record OffboardingPlan(IReadOnlyList<TransactionOperation> Operations, bool Overflow);

    private readonly union OffboardingPlanOutcome(OffboardingPlan, SystemStorageError);

    private readonly union MemberEmailOutcome(string, SystemStorageError);

    private readonly union UserProjectsOutcome(string[], SystemStorageError);

    private readonly union RevokedEntriesOutcome(List<MemberCredentialEntry>, SystemStorageError);

    private readonly record struct Attribution(string? Actor, CredentialAuthor? Author);

    private readonly union AttributionsOutcome(Dictionary<string, Attribution>, SystemStorageError);

    private readonly record struct NoAttribution;

    private readonly union AttributionReadOutcome(Attribution, NoAttribution, SystemStorageError);

    public async ValueTask<MemberCredentialsOutcome> FindAsync(string projectId, string userId, CancellationToken cancellationToken)
    {
        var keys = await systemStore.ListApiKeysCreatedByAsync(projectId, userId, cancellationToken);
        if (keys is SystemStorageError keyFailure)
        {
            return keyFailure;
        }

        var keyList = keys is IReadOnlyList<ApiKeyInfo> foundKeys ? foundKeys : [];
        var keyAttributions = await AttributionsAsync(SystemStore.ApiKeysCol, CredentialAttribution.Field, [.. keyList.Select(static key => key.Id)], cancellationToken);
        if (keyAttributions is SystemStorageError keyAttributionFailure)
        {
            return keyAttributionFailure;
        }

        var authors = new Dictionary<string, CredentialAuthor>(StringComparer.Ordinal);
        var attributed = keyAttributions is Dictionary<string, Attribution> keyMap ? keyMap : new Dictionary<string, Attribution>(StringComparer.Ordinal);
        ApiKeyInfo[] ownKeys = [.. keyList.Where(key => Belongs(key.Id, attributed, userId, actor => actor == userId, authors))];
        var actors = Actors(userId, ownKeys);

        var hooks = await webhookStore.ListWebhookRecordsAsync(projectId, cancellationToken);
        if (hooks is WebhookStorageFailure hookFailure)
        {
            return new SystemStorageError(hookFailure.Message);
        }

        var hookMap = (hooks is IReadOnlyList<WebhookRecord> hookList ? hookList : []).ToDictionary(static hook => hook.Id, static hook => new Attribution(hook.CreatedBy, hook.Author), StringComparer.Ordinal);
        WebhookRecord[] ownHooks = [.. (hooks is IReadOnlyList<WebhookRecord> listed ? listed : []).Where(hook => Belongs(hook.Id, hookMap, userId, actors.Contains, authors))];

        var clients = await authStore.ListOAuthClientsCreatedByAsync(projectId, actors, cancellationToken);
        if (clients is SystemStorageError clientFailure)
        {
            return clientFailure;
        }

        var clientList = clients is IReadOnlyList<OAuthClientInfo> foundClients ? foundClients : [];
        var clientAttributions = await AttributionsAsync(AuthStore.OAuthClientsCol, CredentialAttribution.Field, [.. clientList.Select(static client => client.Id)], cancellationToken);
        if (clientAttributions is SystemStorageError clientAttributionFailure)
        {
            return clientAttributionFailure;
        }

        var clientMap = clientAttributions is Dictionary<string, Attribution> foundClientMap ? foundClientMap : new Dictionary<string, Attribution>(StringComparer.Ordinal);
        OAuthClientInfo[] ownClients = [.. clientList.Where(client => Belongs(client.Id, clientMap, userId, actors.Contains, authors))];

        var email = await EmailOfAsync(userId, cancellationToken);
        if (email is SystemStorageError emailFailure)
        {
            return emailFailure;
        }

        var address = email is string found ? found : null;
        var invites = await team.ListPendingInvitesCreatedByAsync(projectId, userId, address, cancellationToken);
        if (invites is SystemStorageError inviteFailure)
        {
            return inviteFailure;
        }

        var inviteList = invites is IReadOnlyList<ProjectInviteInfo> pending ? pending : [];
        var inviteAttributions = await AttributionsAsync(ProjectTeamStore.InvitesCollection, InvitedByField, [.. inviteList.Select(static invite => invite.Id)], cancellationToken);
        if (inviteAttributions is SystemStorageError inviteAttributionFailure)
        {
            return inviteAttributionFailure;
        }

        var inviteMap = inviteAttributions is Dictionary<string, Attribution> foundInviteMap ? foundInviteMap : new Dictionary<string, Attribution>(StringComparer.Ordinal);
        ProjectInviteInfo[] ownInvites = [.. inviteList.Where(invite => Belongs(invite.Id, inviteMap, userId, actor => address is not null && actor == address, authors))];
        return new MemberCredentials(ownKeys, ownHooks, ownClients, ownInvites) { Authors = authors };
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

    public async ValueTask<bool> HasApiKeysAsync(string userId, CancellationToken cancellationToken)
    {
        if (await ProjectIdsAsync(userId, cancellationToken) is not string[] projectIds)
        {
            return false;
        }

        foreach (var projectId in projectIds)
        {
            if (await systemStore.ListApiKeysCreatedByAsync(projectId, userId, cancellationToken) is IReadOnlyList<ApiKeyInfo> { Count: > 0 })
            {
                return true;
            }
        }

        return false;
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

            if (outcome is ApiKeyRevoked)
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
        var committed = await team.CommitMembershipAsync(plan.Operations, cancellationToken);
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
            if (operations.Count >= DocumentEngine.InternalBatchOperations)
            {
                return new OffboardingPlan([], true);
            }

            operations.Add(ledger.DenyClient(client.ClientId));
            operations.Add(new TransactionOperation(TransactionOpKind.Delete, AuthStore.OAuthClientsCol, client.Id));
            var grants = await authStore.ListClientGrantsAsync(client.Id, cancellationToken);
            if (grants is SystemStorageError grantFailure)
            {
                return grantFailure;
            }

            var grantList = grants is OAuthClientGrants listed ? listed : new OAuthClientGrants([], []);
            foreach (var tokenId in grantList.TokenIds)
            {
                operations.Add(new TransactionOperation(TransactionOpKind.Delete, OAuthGrantStore.TokensCol, tokenId));
            }

            foreach (var authorizationId in grantList.AuthorizationIds)
            {
                operations.Add(new TransactionOperation(TransactionOpKind.Delete, OAuthGrantStore.AuthorizationsCol, authorizationId));
            }
        }

        operations.Add(ledger.RecordRemoval(membership.ProjectId, membership.UserId, keep));
        return new OffboardingPlan([.. operations], operations.Count > DocumentEngine.InternalBatchOperations);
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
            AuditStore.Details(("host", WebhookEndpointSupport.HostOf(hook.Url)), ("reason", reason), ("member", userId)));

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

    private static string[] Actors(string userId, ApiKeyInfo[] keys)
    {
        var actors = new List<string>(keys.Length + 1) { userId };
        foreach (var key in keys)
        {
            actors.Add($"{CredentialAttribution.ApiKeyPrefix}{key.Id}");
        }

        return [.. actors];
    }

    private static bool Belongs(
        string id,
        IReadOnlyDictionary<string, Attribution> attributions,
        string userId,
        Func<string, bool> createdBy,
        Dictionary<string, CredentialAuthor> authors)
    {
        if (!attributions.TryGetValue(id, out var attribution))
        {
            return false;
        }

        if (attribution.Author is { } author)
        {
            if (!string.Equals(author.User, userId, StringComparison.Ordinal))
            {
                return false;
            }

            authors[id] = author;
            return true;
        }

        return attribution.Actor is { Length: > 0 } actor && createdBy(actor);
    }

    private async ValueTask<AttributionsOutcome> AttributionsAsync(string collection, string actorField, IReadOnlyList<string> ids, CancellationToken cancellationToken)
    {
        var attributions = new Dictionary<string, Attribution>(StringComparer.Ordinal);
        foreach (var id in ids)
        {
            var found = await engine.GetDocumentAsync(PlatformStorage.DatabaseForCollection(collection), collection, id, cancellationToken: cancellationToken);
            AttributionReadOutcome read = found switch
            {
                StoredDocument document => new Attribution(SystemDocuments.ReadString(document, actorField), CredentialAuthor.Read(document, actorField)),
                DocumentNotFound => new NoAttribution(),
                CollectionNotFound => new NoAttribution(),
                EngineValidationFailure v => new SystemStorageError(v.Message),
                StorageFailure f => new SystemStorageError(f.Detail),
            };
            if (read is SystemStorageError failure)
            {
                return failure;
            }

            if (read is Attribution attribution)
            {
                attributions[id] = attribution;
            }
        }

        return attributions;
    }

    private static Dictionary<string, object?> DisableWebhook() => new() { ["enabled"] = false };
}
