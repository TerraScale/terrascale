namespace TerraScale.Dashboard.Pages.Auth.Endpoints;

internal static class AuthRequest
{
    public static string NextFrom(HttpContext context, DashboardForm? form = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        var fromForm = form?["next"];
        return DashboardUrls.SafeNext(fromForm is { Length: > 0 } ? fromForm : DashboardUrls.Query(context, "next"));
    }
}
