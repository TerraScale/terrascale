using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Billing.Models;

public sealed record SpendingCapNotice(string Reason, string Text, string ActionLabel, string ActionUrl, bool InConsole)
{
    public const string Title = "You cannot set a spending cap right now";

    public static SpendingCapNotice? For(BillingTabModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (model.Account is not { EffectivePlanSlug: "pro" } account
            || (model.SupportsGuardrails && account.SpendingCapsBlockedReason is null))
        {
            return null;
        }

        var reason = account.SpendingCapsBlockedReason ?? "unknown";
        var billing = model.PageUrl;
        return reason switch
        {
            "payment_provider" => new(reason, OtherProviderText(model), "Open billing", billing, true),
            "payment_past_due" => new(reason, $"Your last payment did not go through. Pay the open invoice in {model.ProviderName}. After that you can set a cap here.", "Open billing to pay", billing, true),
            "multiple_subscriptions" => new(reason, $"Your account has more than one active subscription. Cancel the extra one in {model.ProviderName}. After that you can set a cap here.", "Open billing", billing, true),
            "billing_customer_shared" => new(reason, "Your payment profile is linked to more than one TerraScale account. Our support team can separate them for you.", "Contact support", DashboardUrls.Support, false),
            "subscription_inactive" => new(reason, "Your Pro subscription is not active yet. Finish or renew it in Billing. After that you can set a cap here.", "Open billing", billing, true),
            "usage_billing_off" => new(reason, "Extra use cannot be billed on this server at the moment. Your subscription is fine and you cannot be charged more than the plan price: use stops at the plan limit. Ask support to turn on extra use.", "Contact support", DashboardUrls.Support, false),
            _ => new(reason, "We could not confirm that your account can pay for extra use. Use stops at the plan limit, so you are not charged more. Our support team can check this for you.", "Contact support", DashboardUrls.Support, false),
        };
    }

    private static string OtherProviderText(BillingTabModel model)
    {
        var end = model.Subscription?.CurrentPeriodEnd is { } date ? $" on {DashboardFormat.Date(date)}" : string.Empty;
        return model.IsPrepaidPass
            ? $"A spending cap needs a monthly Pro subscription paid through Stripe. You have a 30-day pass from {model.ProviderName}. When it ends{end}, choose Pro with Stripe."
            : $"A spending cap needs a monthly Pro subscription paid through Stripe. You pay through {model.ProviderName}. Cancel there, and when the paid period ends{end}, choose Pro with Stripe.";
    }
}
