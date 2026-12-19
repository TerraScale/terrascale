using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Billing.Providers;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public sealed partial class StripeCustomerSync(
    AuthStore authStore,
    BillingStore billingStore,
    StripeAdapter stripe,
    ILogger<StripeCustomerSync> logger)
{
    public async ValueTask SyncAsync(string userId, bool includeName, CancellationToken cancellationToken)
    {
        if (!stripe.IsConfigured)
        {
            return;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await using var lease = await billingStore.AcquireCustomerGateAsync(userId, timeout.Token);
            var subscription = await billingStore.GetSubscriptionAsync(userId, timeout.Token);
            var reason = subscription switch
            {
                SubscriptionInfo { StripeCustomerId: { Length: > 0 } id } when PaymentProviderIds.IsStripeCustomer(id) => await SyncSoleCustomerAsync(userId, id, includeName, timeout.Token),
                SubscriptionInfo => null,
                BillingNotFound => null,
                BillingStorageError => "Subscription lookup failed.",
            };
            if (reason is not null)
            {
                LogStripeSyncFailed(logger, reason);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            LogStripeSyncFailed(logger, "Customer sync timed out.");
        }
    }

    private async ValueTask<string?> SyncSoleCustomerAsync(string userId, string customerId, bool includeName, CancellationToken cancellationToken) =>
        await billingStore.CustomerCarriersAsync(userId, customerId, cancellationToken) switch
        {
            CustomerSoleCarrier => await authStore.GetUserByIdAsync(userId, cancellationToken) switch
            {
                UserInfo user when user.EmailVerified || includeName => await UpdateAsync(customerId, user, includeName, cancellationToken),
                UserInfo => null,
                UserNotFound => null,
                SystemStorageError => "Account lookup failed.",
            },
            CustomerShared => "The Stripe customer is linked to multiple accounts.",
            BillingStorageError => "Customer ownership lookup failed.",
        };

    private async ValueTask<string?> UpdateAsync(string customerId, UserInfo user, bool includeName, CancellationToken cancellationToken) =>
        await stripe.UpdateCustomerAsync(customerId, user.Id, user.EmailVerified ? user.Email : null, includeName ? user.Name : null, cancellationToken) switch
        {
            StripeCustomerReady => null,
            CustomerShared => "The Stripe customer metadata belongs to another account.",
            StripeCustomerGone => null,
            StripeNotConfigured => null,
            StripeApiFailure => "Stripe rejected the customer update or was unavailable.",
        };

    [LoggerMessage(Level = LogLevel.Warning, Message = "Stripe customer profile sync skipped or failed: {Reason}")]
    private static partial void LogStripeSyncFailed(ILogger logger, string reason);
}
