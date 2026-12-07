using TerraScale.Dashboard.Pages.Billing.Models;

namespace TerraScale.Dashboard.Pages.Billing.Endpoints;

internal static class BillingRequest
{
    public static string? CheckoutOf(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return BillingRoutes.CheckoutOf(DashboardUrls.Query(context, BillingRoutes.CheckoutQuery));
    }

    public static Uri? RequestBase(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var request = context.Request;
        return request.Host.HasValue
            && request.Scheme is "http" or "https"
            && Uri.TryCreate($"{request.Scheme}://{request.Host.Value}/", UriKind.Absolute, out var root)
            ? root
            : null;
    }
}
