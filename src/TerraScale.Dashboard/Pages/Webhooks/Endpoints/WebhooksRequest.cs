using TerraScale.Dashboard.Pages.Webhooks.Models;

namespace TerraScale.Dashboard.Pages.Webhooks.Endpoints;

internal static class WebhooksRequest
{
    public static string? SelectedOf(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return DashboardUrls.Query(context, WebhooksRoutes.WebhookQuery) is { Length: > 0 } selected ? selected : null;
    }
}
