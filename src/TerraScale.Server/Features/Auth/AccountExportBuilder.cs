using TerraScale.Server.Features.Auth.Mfa;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Projects;
using TerraScale.Server.Features.Webhooks;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public readonly union AccountExportOutcome(AccountExport, UserNotFound, SystemStorageError);

public sealed class AccountExportBuilder(
    SystemStore systemStore,
    AuthStore authStore,
    MfaStore mfaStore,
    BillingStore billingStore,
    WebhookStore webhookStore,
    TimeProvider timeProvider)
{
    private static readonly PageRequest AllItems = new(CursorPagination.MaxLimit, 0);

    private readonly union ProjectExportOutcome(AccountExportProject, SystemStorageError);

    public async ValueTask<AccountExportOutcome> BuildAsync(string userId, string? currentToken, CancellationToken cancellationToken)
    {
        var claims = await authStore.GetUserClaimsAsync(userId, cancellationToken);
        return claims switch
        {
            OidcUserClaims found => await BuildForAsync(found, currentToken, cancellationToken),
            UserNotFound missing => missing,
            SystemStorageError s => s,
        };
    }

    private async ValueTask<AccountExportOutcome> BuildForAsync(OidcUserClaims claims, string? currentToken, CancellationToken cancellationToken)
    {
        var userId = claims.User.Id;
        var mfa = await mfaStore.IsEnabledAsync(userId, cancellationToken);
        if (mfa is SystemStorageError mfaFailure)
        {
            return mfaFailure;
        }

        var mfaEnabled = mfa is bool enabled && enabled;
        var sessions = await systemStore.ListSessionsAsync(userId, currentToken, cancellationToken);
        if (sessions is SystemStorageError sessionFailure)
        {
            return sessionFailure;
        }

        var projects = await systemStore.ListProjectsAsync(userId, cancellationToken);
        if (projects is SystemStorageError projectFailure)
        {
            return projectFailure;
        }

        var exportedProjects = new List<AccountExportProject>();
        var oauthClients = new List<AccountExportOAuthClient>();
        foreach (var project in projects is IReadOnlyList<ProjectInfo> owned ? owned : [])
        {
            switch (await ExportProjectAsync(project, cancellationToken))
            {
                case AccountExportProject item:
                    exportedProjects.Add(item);
                    break;
                case SystemStorageError exportFailure:
                    return exportFailure;
            }

            var clients = await authStore.ListOAuthClientsAsync(project.Id, AllItems, cancellationToken);
            if (clients is SystemStorageError clientFailure)
            {
                return clientFailure;
            }

            oauthClients.AddRange((clients is OAuthClientPage page ? page.Items : []).Select(static client => new AccountExportOAuthClient(
                client.Id,
                client.ProjectId,
                client.ClientId,
                client.Name,
                client.RedirectUris,
                client.Scopes,
                client.IsPublic,
                client.CreatedAt)));
        }

        var subscription = await billingStore.GetSubscriptionAsync(userId, cancellationToken);
        if (subscription is BillingStorageError subscriptionFailure)
        {
            return new SystemStorageError(subscriptionFailure.Message);
        }

        var usage = await billingStore.GetAccountUsageAsync(userId, cancellationToken);
        if (usage is BillingStorageError usageFailure)
        {
            return new SystemStorageError(usageFailure.Message);
        }

        return new AccountExport(
            timeProvider.GetUtcNow(),
            new AccountExportProfile(userId, claims.User.Email, claims.User.Name, claims.User.CreatedAt, claims.EmailVerified, mfaEnabled),
            [.. (sessions is IReadOnlyList<SessionInfo> list ? list : []).Select(static s => new AccountExportSession(s.Id, s.CreatedAt, s.ExpiresAt))],
            oauthClients,
            exportedProjects,
            subscription is SubscriptionInfo info
                ? new AccountExportSubscription(info.PlanSlug, info.PlanName, info.Status, info.CurrentPeriodEnd, info.CancelAtPeriodEnd)
                : null,
            usage is AccountUsageResponse accountUsage ? accountUsage : null);
    }

    private async ValueTask<ProjectExportOutcome> ExportProjectAsync(ProjectInfo project, CancellationToken cancellationToken)
    {
        var keys = await systemStore.ListApiKeysAsync(project.Id, cancellationToken);
        if (keys is SystemStorageError keyFailure)
        {
            return keyFailure;
        }

        var databases = await systemStore.ListDatabasesAsync(project.Id, cancellationToken);
        if (databases is SystemStorageError databaseFailure)
        {
            return databaseFailure;
        }

        var buckets = await systemStore.ListBucketsAsync(project.Id, AllItems, cancellationToken);
        if (buckets is SystemStorageError bucketFailure)
        {
            return bucketFailure;
        }

        var webhooks = await webhookStore.ListWebhookRecordsAsync(project.Id, cancellationToken);
        if (webhooks is WebhookStorageFailure webhookFailure)
        {
            return new SystemStorageError(webhookFailure.Message);
        }

        return new AccountExportProject(
            project.Id,
            project.Name,
            project.CreatedAt,
            [.. (keys is IReadOnlyList<ApiKeyInfo> keyList ? keyList : []).Select(static k => new AccountExportApiKey(k.Id, k.Name, k.Prefix, k.Scopes, k.CreatedAt, k.ExpiresAt, k.LastUsedAt))],
            [.. (databases is IReadOnlyList<DatabaseInfo> dbList ? dbList : []).Select(static d => new AccountExportDatabase(d.Id, d.Name, d.CreatedAt))],
            [.. (buckets is BucketPage bucketPage ? bucketPage.Items : []).Select(static b => new AccountExportBucket(b.Id, b.Name, b.CreatedAt))],
            [.. (webhooks is IReadOnlyList<WebhookRecord> hooks ? hooks : []).Select(static w => new AccountExportWebhook(w.Id, w.Url, w.Events, w.Enabled, w.Description, w.CreatedAt, w.UpdatedAt))]);
    }
}
