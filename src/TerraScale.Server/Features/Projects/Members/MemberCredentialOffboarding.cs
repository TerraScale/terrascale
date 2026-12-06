using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Webhooks;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Members;

public sealed record MemberCreatedCredentials(int ApiKeys, int Webhooks, int OAuthClients);

public sealed record MemberRevokedCredentials(int ApiKeys, int Webhooks);

public sealed record RemovedProjectMemberResponse(
    bool Removed,
    string UserId,
    MemberCreatedCredentials CreatedCredentials,
    MemberRevokedCredentials RevokedCredentials);

public sealed record MemberCredentials(IReadOnlyList<ApiKeyInfo> ApiKeys, IReadOnlyList<WebhookRecord> Webhooks, int OAuthClients)
{
    public MemberCreatedCredentials Counts => new(ApiKeys.Count, Webhooks.Count, OAuthClients);
}

public readonly union MemberCredentialsOutcome(MemberCredentials, SystemStorageError);

public readonly union MemberRevocationOutcome(MemberRevokedCredentials, SystemStorageError);

public sealed class MemberCredentialOffboarding(SystemStore systemStore, WebhookStore webhookStore, AuthStore authStore, AuditStore audit)
{
    public const string RemovalReason = "member_removed";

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

        var clients = await authStore.CountOAuthClientsCreatedByAsync(projectId, userId, cancellationToken);
        if (clients is SystemStorageError clientFailure)
        {
            return clientFailure;
        }

        var keyList = keys is IReadOnlyList<ApiKeyInfo> list ? list : [];
        var actors = new HashSet<string>(StringComparer.Ordinal) { userId };
        foreach (var key in keyList)
        {
            actors.Add($"{CredentialAttribution.ApiKeyPrefix}{key.Id}");
        }

        return new MemberCredentials(
            keyList,
            [.. (hooks is IReadOnlyList<WebhookRecord> hookList ? hookList : []).Where(hook => hook.CreatedBy is { Length: > 0 } actor && actors.Contains(actor))],
            clients is long count ? (int)Math.Min(count, int.MaxValue) : 0);
    }

    public async ValueTask<MemberRevocationOutcome> RevokeAsync(
        HttpContext context,
        string projectId,
        string userId,
        MemberCredentials credentials,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(credentials);
        var revokedKeys = 0;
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
                await audit.RecordAsync(
                    context,
                    projectId,
                    AuditActions.ApiKeyRevoked,
                    AuditTargets.ApiKey,
                    key.Id,
                    AuditStore.Details(("name", key.Name), ("prefix", key.Prefix), ("reason", RemovalReason), ("member", userId)));
            }
        }

        var disabledHooks = 0;
        foreach (var hook in credentials.Webhooks.Where(static hook => hook.Enabled))
        {
            var disabled = await webhookStore.UpdateWebhookAsync(
                projectId,
                hook.Id,
                new Dictionary<string, object?> { ["enabled"] = false },
                cancellationToken);
            if (disabled is WebhookStorageFailure hookFailure)
            {
                return new SystemStorageError(hookFailure.Message);
            }

            if (disabled is WebhookRecord)
            {
                disabledHooks++;
                await audit.RecordAsync(
                    context,
                    projectId,
                    AuditActions.WebhookDisabledOnMemberRemoval,
                    AuditTargets.Webhook,
                    hook.Id,
                    AuditStore.Details(("reason", RemovalReason), ("member", userId)));
            }
        }

        return new MemberRevokedCredentials(revokedKeys, disabledHooks);
    }
}
