using TerraScale.Server.Features.Auth;
using TerraScale.Server.Infrastructure;
using TerraScale.Server.Infrastructure.Mail;

namespace TerraScale.Server.Features.Billing;

public readonly record struct CheckoutEmailVerified;

public readonly record struct CheckoutEmailUnverified;

public readonly union CheckoutEmailOutcome(CheckoutEmailVerified, CheckoutEmailUnverified, UserNotFound, SystemStorageError);

public sealed class CheckoutGate(AuthStore authStore, MailOutbox mailOutbox, ServerConfig config)
{
    public const string SubscriptionExists = "subscription_exists";
    public const string EmailUnverified = "email_unverified";
    public const string CustomerShared = "billing_customer_shared";
    public const string PlatformOwner = "platform_owner";

    public static IResult SharedCustomerError() =>
        RequestAuth.ErrorResult(
            StatusCodes.Status409Conflict,
            CustomerShared,
            "This Stripe customer is linked to multiple accounts. Contact support to resolve the link before using billing.");

    public async ValueTask<CheckoutEmailOutcome> EmailAsync(string userId, CancellationToken cancellationToken)
    {
        if (!config.IsProduction && !mailOutbox.IsConfigured)
        {
            return new CheckoutEmailVerified();
        }

        var claims = await authStore.GetUserByIdAsync(userId, cancellationToken);
        return claims switch
        {
            UserInfo { EmailVerified: true } => new CheckoutEmailVerified(),
            UserInfo => new CheckoutEmailUnverified(),
            UserNotFound nf => nf,
            SystemStorageError s => s,
        };
    }

    public static bool SubscriptionBlocks(AccountBilling billing) => billing.BlocksCheckout;

    public static string? BlockedReason(bool emailVerified, AccountBilling billing) =>
        billing.IsPlatformOwner ? PlatformOwner
        : !emailVerified ? EmailUnverified
        : billing.SharedCustomer ? CustomerShared
        : SubscriptionBlocks(billing) ? SubscriptionExists
        : null;
}
