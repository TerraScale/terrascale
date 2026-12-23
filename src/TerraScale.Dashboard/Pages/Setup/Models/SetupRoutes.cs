using TerraScale.Dashboard.Pages.Shell.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Setup.Models;

public enum SetupStep
{
    Plan,
    Project,
    Database,
    Review,
}

public static class SetupRoutes
{
    public const string Key = DashboardTabs.SetupKey;
    public const string StepQuery = "step";
    public const string PlanQuery = "plan";
    public const string DatabaseQuery = "db";
    public const string CheckoutQuery = "checkout";
    public const string CheckoutSuccess = "success";
    public const string CheckoutCanceled = "canceled";
    public const string FreeSlug = "free";
    public const string EnterpriseSlug = "enterprise";
    public const string FormId = "setup-form";
    public const string DefaultDatabaseName = "main";
    public const string DefaultProjectName = "my_project";
    public const string NameRule = "Lowercase letters, numbers and underscores, starting with a letter. Up to 63 characters.";
    public const string NameError = "Start with a lowercase letter, then use only lowercase letters, numbers and underscores.";

    private static readonly string[] StepNames = ["plan", "project", "database", "review"];

    public static string StepName(SetupStep step) => StepNames[(int)step];

    public static SetupStep? StepOf(string? raw) => raw switch
    {
        "plan" => SetupStep.Plan,
        "project" => SetupStep.Project,
        "database" => SetupStep.Database,
        "review" => SetupStep.Review,
        _ => null,
    };

    public static string? CheckoutOf(string? raw) => raw is CheckoutSuccess or CheckoutCanceled ? raw : null;

    public static bool IsPlanSlug(string? slug) =>
        slug is { Length: > 0 and <= 32 } && slug.All(static c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-');

    public static string PageUrl(
        SetupStep? step = null,
        string? projectId = null,
        string? plan = null,
        string? database = null,
        string? checkout = null)
    {
        var url = DashboardTabs.PageUrl(Key, projectId);
        url = DashboardUrls.Append(url, StepQuery, step is { } value ? StepName(value) : null);
        url = DashboardUrls.Append(url, PlanQuery, plan);
        url = DashboardUrls.Append(url, DatabaseQuery, database);
        return DashboardUrls.Append(url, CheckoutQuery, checkout);
    }

    public static string ActionUrl(string action, string? projectId) => ConsoleActions.Url(Key, action, projectId);

    public static bool StartsFirstRun(DashboardTab tab, string requestedProjectId, ShellState state)
    {
        ArgumentNullException.ThrowIfNull(tab);
        ArgumentNullException.ThrowIfNull(state);
        return tab.Key == DashboardTabs.DefaultKey
            && requestedProjectId.Length == 0
            && state.ProjectsError is null
            && state.Projects.Count == 0;
    }
}
