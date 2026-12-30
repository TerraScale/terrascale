using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.UserPools;

public sealed class PoolTenantReach(SystemStore systemStore, RequestAuth auth)
{
    private static readonly PoolError Missing = new(404, "tenant_not_found", "This project has no tenant with this ID.");

    public async ValueTask<PoolEventList> WithoutTenantsAsync(HttpContext context, PoolEventList events, CancellationToken cancellationToken) =>
        await LimitedAsync(context, cancellationToken) is null
            ? events
            : events with { Items = [.. events.Items.Select(static item => item.Type.StartsWith("user.tenant_", StringComparison.Ordinal) ? item with { Detail = null } : item)] };

    private async ValueTask<AuthenticatedApiKey?> LimitedAsync(HttpContext context, CancellationToken cancellationToken) =>
        await auth.ResolveCallerAsync(context, cancellationToken) is AuthenticatedApiKey key && (!key.TenantAccess.IsAll || key.TokenTenantId is not null) ? key : null;

    public async ValueTask<PoolError?> RefusalAsync(HttpContext context, string projectId, string tenantId, bool mustExist, CancellationToken cancellationToken)
    {
        var limited = await LimitedAsync(context, cancellationToken);
        if (limited is null && !mustExist)
        {
            return null;
        }

        return await systemStore.GetTenantAsync(projectId, tenantId, cancellationToken) switch
        {
            TenantInfo tenant when limited is not { } only || only.Reaches(tenant) => null,
            TenantInfo or SystemNotFound => Missing,
            SystemStorageError => new PoolError(503, "user_pool_unavailable", "The tenant could not be read. Try again.", TimeSpan.FromSeconds(1)),
        };
    }

    public async ValueTask<PoolResult<PoolTenantLinkList>> VisibleAsync(HttpContext context, string projectId, PoolTenantLinkList links, CancellationToken cancellationToken)
    {
        var visible = new List<PoolTenantLink>(links.Items.Count);
        foreach (var link in links.Items)
        {
            switch (await RefusalAsync(context, projectId, link.TenantId, mustExist: false, cancellationToken))
            {
                case null:
                    visible.Add(link);
                    break;
                case { Status: >= 500 } unread:
                    return unread;
                default:
                    break;
            }
        }

        return new PoolTenantLinkList(visible);
    }
}
