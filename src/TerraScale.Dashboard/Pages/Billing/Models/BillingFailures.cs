using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Billing.Models;

public static class BillingFailures
{
    public const string SharedCustomerCode = "billing_customer_shared";

    public const string Unchanged = "Your plan, limits and payment details are unchanged.";

    public static BillingCommandOutcome Portal(DashboardError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return error.Code switch
        {
            ApiErrorCodes.NoBillingCustomer => new BillingUnavailable(
                "No Stripe billing account yet",
                "Invoices, receipts and payment methods appear in Stripe after your first checkout. Choose a plan under Plans to start one."),
            ApiErrorCodes.BillingNotConfigured => new BillingUnavailable(
                "Billing is unavailable",
                $"The Stripe billing portal can’t be opened right now. {Unchanged} Try again later or contact support."),
            SharedCustomerCode => new BillingApiFailed(error with
            {
                Title = "Contact support to manage billing",
                Message = "Your Stripe customer is linked to more than one TerraScale account. Support must resolve the link before the billing portal can open.",
            }),
            ApiErrorCodes.StorageError or ApiErrorCodes.StorageUnavailable => new BillingApiFailed(error with
            {
                Title = "Billing is temporarily unavailable",
                Message = $"The billing portal couldn’t be opened. {Unchanged} Try again in a moment, or contact support if it keeps failing.",
            }),
            _ when error.StatusCode >= 500 => new BillingApiFailed(error with
            {
                Title = "Stripe didn’t respond",
                Message = $"The billing portal couldn’t be opened. {Unchanged} Try again in a moment, or contact support if it keeps failing.",
            }),
            _ => new BillingApiFailed(error),
        };
    }

    public static BillingCommandOutcome Checkout(DashboardError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        return error.Code switch
        {
            ApiErrorCodes.BillingNotConfigured => new BillingUnavailable(
                "Checkout is unavailable",
                $"Stripe checkout can’t be opened right now. {Unchanged} Try again later or contact support."),
            ApiErrorCodes.PlanNotPurchasable => new BillingUnavailable(
                "Plan unavailable",
                "This plan can’t be bought through self-service checkout. Contact sales or choose another plan."),
            ApiErrorCodes.SubscriptionExists => new BillingUnavailable(
                "You already have a subscription",
                "Use Manage billing in Stripe to pay an open invoice, change plans or cancel."),
            ApiErrorCodes.EmailUnverified => new BillingValidationFailed(
                "Verify your email first",
                "Verify your email address in Account before upgrading so receipts and payment alerts reach you."),
            SharedCustomerCode => new BillingApiFailed(error with
            {
                Title = "Contact support to upgrade",
                Message = "Your Stripe customer is linked to more than one TerraScale account. Support must resolve the link before checkout can open.",
            }),
            ApiErrorCodes.StorageError or ApiErrorCodes.StorageUnavailable => new BillingApiFailed(error with
            {
                Title = "Billing is temporarily unavailable",
                Message = $"Checkout couldn’t be opened and nothing was charged. {Unchanged} Try again in a moment, or contact support if it keeps failing.",
            }),
            _ when error.StatusCode >= 500 => new BillingApiFailed(error with
            {
                Title = "Stripe didn’t respond",
                Message = $"Checkout couldn’t be opened and nothing was charged. {Unchanged} Try again in a moment, or contact support if it keeps failing.",
            }),
            _ => new BillingApiFailed(error),
        };
    }
}
