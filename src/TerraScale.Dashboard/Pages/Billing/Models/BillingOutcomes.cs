using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Billing.Models;

public sealed record CreateCheckoutInput(string PlanSlug, string? RequestHost, string? Provider = null);

public readonly record struct BillingRedirected(string Url);

public readonly record struct BillingApplied(string Title, string Message);

public readonly record struct BillingValidationFailed(string Title, string Message);

public readonly record struct BillingUnavailable(string Title, string Message);

public readonly record struct BillingRedirectBlocked(string Destination);

public readonly record struct BillingApiFailed(DashboardError Error);

public readonly union BillingCommandOutcome(
    BillingRedirected,
    BillingApplied,
    BillingValidationFailed,
    BillingUnavailable,
    BillingRedirectBlocked,
    BillingApiFailed);
