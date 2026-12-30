using Microsoft.Extensions.Caching.Memory;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Abuse;

internal sealed record AppAbuseAccount(string OwnerId, AppAbusePlanQuotas Quotas);

internal sealed class AppAbuseAccounts(SystemStore store, BillingStore billing, AppAbuseLimits limits) : IDisposable
{
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = 8192 });

    public void Dispose() => _cache.Dispose();

    public async ValueTask<AppAbuseAccount?> ResolveAsync(string projectId, CancellationToken cancellationToken)
    {
        if (_cache.TryGetValue<AppAbuseAccount>(projectId, out var cached))
        {
            return cached;
        }

        var owner = await store.GetProjectAsync(projectId, cancellationToken).ConfigureAwait(false) switch
        {
            ProjectInfo project => project.OwnerId,
            SystemNotFound or SystemStorageError => null,
        };
        if (owner is null)
        {
            return null;
        }

        var plan = await billing.ReadAccountBillingAsync(owner, cancellationToken).ConfigureAwait(false) switch
        {
            AccountBilling { IsPlatformOwner: true } => BillingStore.PlatformPlanSlug,
            AccountBilling account => account.Effective.Slug,
            BillingNotFound or BillingStorageError => null,
        };
        var result = new AppAbuseAccount(owner, AppAbuseLimits.ForPlan(plan));
        _cache.Set(projectId, result, new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(30),
            Size = 1,
        });
        return result;
    }

    public bool AllowLog(string projectId) =>
        _cache.TryGetValue<AppAbuseAccount>(projectId, out var account) && account is not null
        && limits.TryConsumeLogLine(projectId, account.OwnerId, account.Quotas);

    public async ValueTask<AppQuotaRefusal?> CheckUploadAsync(string projectId, long bytes, CancellationToken cancellationToken)
    {
        var account = await ResolveAsync(projectId, cancellationToken).ConfigureAwait(false);
        return account is null
            ? new AppQuotaRefusal("Upload quota unavailable", 1)
            : limits.ConsumeUpload(projectId, account.OwnerId, bytes, account.Quotas);
    }

    public async ValueTask<(IDisposable? Lease, AppQuotaRefusal? Refusal)> CheckOutboundAsync(string projectId, CancellationToken cancellationToken)
    {
        var account = await ResolveAsync(projectId, cancellationToken).ConfigureAwait(false);
        if (account is null)
        {
            return (null, new AppQuotaRefusal("Outbound quota unavailable", 1));
        }

        var refusal = limits.AcquireOutbound(projectId, account.OwnerId, account.Quotas);
        return refusal is not null || account.Quotas.OutboundRequestsPerMinutePerProject == 0
            ? (null, refusal)
            : (new Lease(limits, projectId, account.OwnerId), null);
    }

    private sealed class Lease(AppAbuseLimits limits, string projectId, string ownerId) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                limits.ReleaseOutbound(projectId, ownerId);
            }
        }
    }
}
