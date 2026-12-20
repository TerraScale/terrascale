namespace TerraScale.Server.Features.Billing;

public sealed partial class BillingStore
{
    internal ValueTask ReviewAccountDeletionUsageAsync(AccountBilling account, CancellationToken ct) =>
        ReviewDepartingUsageAsync(
            account,
            account with { Subscription = account.Subscription with { StripeSubscriptionId = null } },
            ct);
}
