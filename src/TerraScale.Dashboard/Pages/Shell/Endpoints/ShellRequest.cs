namespace TerraScale.Dashboard.Pages.Shell.Endpoints;

internal static class ShellRequest
{
    public static void RememberProject(HttpContext context, ProjectInfo? active)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (active is not null && !string.Equals(active.Id, DashboardCookies.Read(context, DashboardCookies.Project), StringComparison.Ordinal))
        {
            DashboardCookies.SetProject(context, active.Id);
        }
    }
}
