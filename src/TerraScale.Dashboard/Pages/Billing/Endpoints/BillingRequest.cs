using TerraScale.Dashboard.Pages.Billing.Models;

namespace TerraScale.Dashboard.Pages.Billing.Endpoints;

internal static class BillingRequest
{
    public static string? CheckoutOf(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return BillingRoutes.CheckoutOf(DashboardUrls.Query(context, BillingRoutes.CheckoutQuery));
    }

    public static string? RequestHost(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Request.Host.HasValue ? context.Request.Host.Host : null;
    }
}
