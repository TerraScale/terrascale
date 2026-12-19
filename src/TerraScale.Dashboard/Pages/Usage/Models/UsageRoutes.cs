using TerraScale.Dashboard.Pages.Billing.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Usage.Models;

public static class UsageRoutes
{
    public const string Key = "usage";

    public static string PageUrl(string? projectId) => DashboardTabs.PageUrl(Key, projectId);

    public static string BillingUrl(string? projectId) => DashboardTabs.PageUrl(BillingRoutes.Key, projectId);

    public static string BudgetUrl(string? projectId) => ConsoleActions.Url(Key, "request-budget", projectId);

    public static string StorageBudgetUrl(string? projectId) => ConsoleActions.Url(Key, "storage-budget", projectId);
}
