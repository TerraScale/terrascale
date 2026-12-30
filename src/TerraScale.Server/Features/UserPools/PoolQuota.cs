using TerraScale.Server.Features.Billing;

namespace TerraScale.Server.Features.UserPools;

public sealed class PoolQuota(BillingStore billing, ILogger<PoolQuota> logger)
{
    public async ValueTask<PoolError?> RefusalAsync(string ownerId, string projectId, CancellationToken cancellationToken)
    {
        var storage = billing.MarkAssignedPlan(ownerId, projectId, await billing.CheckStorageQuotaCachedAsync(ownerId, projectId, cancellationToken));
        return PlanQuotaHttp.QuotaDenial(storage, projectId, logger) is { } full
            ? new PoolError(full.StatusCode, full.Error.Code, full.Error.Message)
            : null;
    }
}
