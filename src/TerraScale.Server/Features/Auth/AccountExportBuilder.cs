using TerraScale.Engine.Storage;
using TerraScale.Server.Features.Auth.Mfa;
using TerraScale.Server.Features.Auth.Passkeys;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Features.Projects;
using TerraScale.Server.Features.Projects.Members;
using TerraScale.Server.Features.Webhooks;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public readonly union AccountExportOutcome(AccountExport, UserNotFound, SystemStorageError);

public sealed class AccountExportBuilder(
    SystemStore systemStore,
    FileCatalogStore fileCatalog,
    AuthStore authStore,
    MfaStore mfaStore,
    PasskeyStore passkeyStore,
    BillingStore billingStore,
    WebhookStore webhookStore,
    ProjectTeamStore teamStore,
    TimeProvider timeProvider,
    PlatformProductAccess products)
{
    private readonly union ProjectExportOutcome(AccountExportProject, SystemStorageError);

    private readonly union ExportPage<T>(ItemPage<T>, SystemStorageError);

    private readonly union ExportItems<T>(IReadOnlyList<T>, SystemStorageError);

    private readonly union MembershipExportOutcome(IReadOnlyList<AccountExportMembership>, SystemStorageError);

    public async ValueTask<AccountExportOutcome> BuildAsync(string userId, string? currentToken, CancellationToken cancellationToken)
    {
        var user = await authStore.GetUserByIdAsync(userId, cancellationToken);
        return user switch
        {
            UserInfo found => await BuildForAsync(found, currentToken, cancellationToken),
            UserNotFound missing => missing,
            SystemStorageError s => s,
        };
    }

    private async ValueTask<AccountExportOutcome> BuildForAsync(UserInfo user, string? currentToken, CancellationToken cancellationToken)
    {
        var userId = user.Id;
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

        var projects = await AllPagesAsync<ProjectInfo>(async page =>
            await systemStore.ListProjectsAsync(userId, page, cancellationToken) switch
            {
                ItemPage<ProjectInfo> items => items,
                SystemStorageError failure => failure,
            });
        if (projects is SystemStorageError projectFailure)
        {
            return projectFailure;
        }

        var memberships = await ExportMembershipsAsync(userId, cancellationToken);
        if (memberships is SystemStorageError membershipFailure)
        {
            return membershipFailure;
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

            var clients = await AllPagesAsync<OAuthClientInfo>(async page =>
                await authStore.ListOAuthClientsAsync(project.Id, page, cancellationToken) switch
                {
                    ItemPage<OAuthClientInfo> items => items,
                    SystemStorageError failure => failure,
                });
            if (clients is SystemStorageError clientFailure)
            {
                return clientFailure;
            }

            oauthClients.AddRange((clients is IReadOnlyList<OAuthClientInfo> found ? found : []).Select(static client => new AccountExportOAuthClient(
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

        var socialAccounts = await authStore.ListSocialIdentitiesAsync(userId, cancellationToken);
        if (socialAccounts is SystemStorageError socialFailure)
        {
            return socialFailure;
        }

        var passkeys = await passkeyStore.ListAsync(userId, cancellationToken);
        if (passkeys is SystemStorageError passkeyFailure)
        {
            return passkeyFailure;
        }

        return new AccountExport(
            timeProvider.GetUtcNow(),
            new AccountExportProfile(userId, user.Email, user.Name, user.CreatedAt, user.EmailVerified, mfaEnabled),
            [.. (sessions is IReadOnlyList<SessionInfo> list ? list : []).Select(static s => new AccountExportSession(s.Id, s.CreatedAt, s.ExpiresAt, s.Browser, s.System, s.Country))],
            oauthClients,
            exportedProjects,
            subscription is SubscriptionInfo info
                ? new AccountExportSubscription(info.PlanSlug, info.PlanName, info.Status, info.CurrentPeriodEnd, info.CancelAtPeriodEnd)
                : null,
            usage is AccountUsageResponse accountUsage ? accountUsage : null,
            memberships is IReadOnlyList<AccountExportMembership> joined ? joined : [],
            [.. (socialAccounts is IReadOnlyList<SocialIdentityInfo> linked ? linked : []).Select(static s => new AccountExportSocialAccount(s.Provider, s.Email, s.CreatedAt))],
            [.. (passkeys is IReadOnlyList<PasskeyInfo> keys ? keys : []).Select(static p => new AccountExportPasskey(p.Id, p.Name, p.CreatedAt, p.LastUsedAt))]);
    }

    private static async ValueTask<ExportItems<T>> AllPagesAsync<T>(Func<PageRequest, ValueTask<ExportPage<T>>> load, int limit = CursorPagination.MaxLimit)
    {
        var items = new List<T>();
        var request = new PageRequest(limit, 0);
        while (true)
        {
            var result = await load(request);
            var completed = result switch
            {
                ItemPage<T> page => AppendPage(items, page),
                SystemStorageError failure => (ExportItems<T>?)failure,
            };
            if (completed is { } done)
            {
                return done;
            }

            request = request with { Offset = request.Offset + request.Limit };
        }
    }

    private static ExportItems<T>? AppendPage<T>(List<T> items, ItemPage<T> page)
    {
        items.AddRange(page.Items);
        return page.NextCursor is null ? (ExportItems<T>)items : null;
    }

    private async ValueTask<MembershipExportOutcome> ExportMembershipsAsync(string userId, CancellationToken cancellationToken)
    {
        var listed = await teamStore.ListMembershipsForUserAsync(userId, cancellationToken);
        if (listed is SystemStorageError failure)
        {
            return failure;
        }

        var exported = new List<AccountExportMembership>();
        foreach (var membership in listed is IReadOnlyList<ProjectMembership> found ? found : [])
        {
            var project = await systemStore.GetProjectAsync(membership.ProjectId, cancellationToken);
            if (project is SystemStorageError lookupFailure)
            {
                return lookupFailure;
            }

            if (project is ProjectInfo info)
            {
                exported.Add(new AccountExportMembership(membership.ProjectId, info.Name, ProjectRoles.Name(membership.Role), membership.CreatedAt));
            }
        }

        return exported;
    }

    private async ValueTask<ProjectExportOutcome> ExportProjectAsync(ProjectInfo project, CancellationToken cancellationToken)
    {
        var keys = await AllPagesAsync<ApiKeyInfo>(async page =>
            await systemStore.ListApiKeysAsync(project.Id, page, cancellationToken) switch
            {
                ItemPage<ApiKeyInfo> items => items,
                SystemStorageError failure => failure,
            }, QueryLimits.MaxInValues / 2);
        if (keys is SystemStorageError keyFailure)
        {
            return keyFailure;
        }

        var databases = await AllPagesAsync<DatabaseInfo>(async page =>
            await systemStore.ListDatabasesAsync(project.Id, page, cancellationToken) switch
            {
                ItemPage<DatabaseInfo> items => items,
                SystemStorageError failure => failure,
            });
        if (databases is SystemStorageError databaseFailure)
        {
            return databaseFailure;
        }

        var buckets = await fileCatalog.ListAllBucketsAsync(project.Id, cancellationToken);
        if (buckets is FileCatalogStorageError bucketFailure)
        {
            return new SystemStorageError(bucketFailure.Message);
        }

        var webhooks = await webhookStore.ListWebhookRecordsAsync(project.Id, cancellationToken);
        if (webhooks is WebhookStorageFailure webhookFailure)
        {
            return new SystemStorageError(webhookFailure.Message);
        }

        var exportedBuckets = buckets switch
        {
            FileBucketListPage bucketPage => bucketPage.Items.Select(static b => new AccountExportBucket(b.Id, FileCatalogStore.LogicalBucketName(b.Name), b.CreatedAt) { TenantId = FileCatalogStore.BucketTenantId(b.Name) }).ToList(),
            FileCatalogStorageError => [],
        };

        return new AccountExportProject(
            project.Id,
            project.Name,
            project.CreatedAt,
            [.. (keys is IReadOnlyList<ApiKeyInfo> keyList ? await products.ShownAsync(project.Id, keyList, cancellationToken) : []).Select(static k => new AccountExportApiKey(k.Id, k.Name, k.Prefix, k.Scopes, k.CreatedAt, k.ExpiresAt, k.LastUsedAt))],
            [.. (databases is IReadOnlyList<DatabaseInfo> dbList ? dbList : []).Select(static d => new AccountExportDatabase(d.Id, d.Name, d.CreatedAt))],
            exportedBuckets,
            [.. (webhooks is IReadOnlyList<WebhookRecord> hooks ? hooks : []).Select(static w => new AccountExportWebhook(w.Id, w.Url, w.Events, w.Enabled, w.Description, w.CreatedAt, w.UpdatedAt))]);
    }
}
