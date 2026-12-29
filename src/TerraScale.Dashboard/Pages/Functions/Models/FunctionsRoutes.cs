using System.Text;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Functions.Models;

public enum FunctionsView
{
    Overview,
    Code,
    Test,
    Invocations,
    Metrics,
    Versions,
    Settings,
}

public static class FunctionsRoutes
{
    public const string Key = "functions";
    public const string FunctionQuery = "fn";
    public const string ViewQuery = "view";
    public const string EnvironmentQuery = "env";
    public const string InvocationQuery = "inv";
    public const string VersionQuery = "ver";
    public const string RangeQuery = "range";
    public const string TriggerQuery = "trigger";
    public const string DatabaseQuery = "database";
    public const string Production = "production";
    public const string NamePattern = "[a-z][a-z0-9\\-]{0,62}";
    public const string NameRule = "Use 1 to 63 lowercase letters, digits or hyphens, starting with a letter.";
    public const string CreateAction = "create";
    public const string ActivateAction = "activate";
    public const string DataAccessAction = "data-access";
    public const string DataAccessField = "database:";
    public const string DeleteAction = "delete";
    public const string TestAction = "test";
    public const string DeployAction = "deploy";

    public static IReadOnlyList<FunctionsView> Views { get; } =
    [
        FunctionsView.Overview,
        FunctionsView.Code,
        FunctionsView.Test,
        FunctionsView.Invocations,
        FunctionsView.Metrics,
        FunctionsView.Versions,
        FunctionsView.Settings,
    ];

    public static string ViewKey(FunctionsView view) => view switch
    {
        FunctionsView.Overview => "overview",
        FunctionsView.Code => "code",
        FunctionsView.Test => "test",
        FunctionsView.Invocations => "invocations",
        FunctionsView.Metrics => "metrics",
        FunctionsView.Versions => "versions",
        FunctionsView.Settings => "settings",
        _ => throw new ArgumentOutOfRangeException(nameof(view)),
    };

    public static string ViewLabel(FunctionsView view) => view switch
    {
        FunctionsView.Overview => "Overview",
        FunctionsView.Code => "Code",
        FunctionsView.Test => "Test",
        FunctionsView.Invocations => "Invocations",
        FunctionsView.Metrics => "Metrics",
        FunctionsView.Versions => "Versions",
        FunctionsView.Settings => "Settings",
        _ => throw new ArgumentOutOfRangeException(nameof(view)),
    };

    public static FunctionsView ParseView(string? value) =>
        Views.FirstOrDefault(view => string.Equals(ViewKey(view), value, StringComparison.Ordinal), FunctionsView.Overview);

    public static bool IsValidName(string? name) =>
        name is { Length: >= 1 and <= 63 }
        && char.IsAsciiLetterLower(name[0])
        && name.All(static c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-');

    public static string ListUrl(string projectId) => DashboardTabs.PageUrl(Key, projectId);

    public static string DatabaseListUrl(string projectId, string database) =>
        WorkspaceExpressions.WithQuery(DashboardTabs.PageUrl(Key, projectId), (DatabaseQuery, database));

    public static string FunctionUrl(string projectId, string function, FunctionsView view = FunctionsView.Overview, string environment = Production, params ReadOnlySpan<(string Name, string? Value)> extra)
    {
        var url = new StringBuilder(DashboardTabs.PageUrl(Key, projectId));
        Append(url, FunctionQuery, function);
        if (view != FunctionsView.Overview)
        {
            Append(url, ViewQuery, ViewKey(view));
        }

        if (!string.Equals(environment, Production, StringComparison.Ordinal))
        {
            Append(url, EnvironmentQuery, environment);
        }

        foreach (var (name, value) in extra)
        {
            if (value is { Length: > 0 })
            {
                Append(url, name, value);
            }
        }

        return url.ToString();
    }

    public static string ActionUrl(string projectId, string action) => DashboardTabs.ActionUrl(Key, action, projectId);

    public static string LanguageLabel(FunctionCodeLanguage language) => language switch
    {
        FunctionCodeLanguage.JavaScript => "JavaScript",
        FunctionCodeLanguage.CSharp => "C#",
        _ => throw new ArgumentOutOfRangeException(nameof(language)),
    };

    public static bool IsHealthKnown(FunctionHealth health, IReadOnlyList<string> missingRegions) =>
        health != FunctionHealth.Healthy || missingRegions.Count == 0;

    public static string HealthLabel(FunctionHealth health) => health switch
    {
        FunctionHealth.Healthy => "Healthy",
        FunctionHealth.Failing => "Failing",
        FunctionHealth.Paused => "Paused",
        FunctionHealth.NeverRun => "Never run",
        _ => throw new ArgumentOutOfRangeException(nameof(health)),
    };

    public static string HealthTone(FunctionHealth health) => health switch
    {
        FunctionHealth.Healthy => DashboardTones.Ok,
        FunctionHealth.Failing => DashboardTones.Danger,
        FunctionHealth.Paused => DashboardTones.Warn,
        FunctionHealth.NeverRun => DashboardTones.Muted,
        _ => throw new ArgumentOutOfRangeException(nameof(health)),
    };

    public static string TriggerLabel(FunctionTriggerKind trigger) => trigger switch
    {
        FunctionTriggerKind.Call => "Call",
        FunctionTriggerKind.Http => "HTTP",
        FunctionTriggerKind.Schedule => "Schedule",
        FunctionTriggerKind.Change => "Change",
        FunctionTriggerKind.Queue => "Queue",
        FunctionTriggerKind.Job => "Job",
        FunctionTriggerKind.Test => "Test",
        _ => throw new ArgumentOutOfRangeException(nameof(trigger)),
    };

    public static string TriggerIcon(FunctionTriggerKind trigger) => trigger switch
    {
        FunctionTriggerKind.Call => "Terminal",
        FunctionTriggerKind.Http => "Globe",
        FunctionTriggerKind.Schedule => "Clock",
        FunctionTriggerKind.Change => "Database",
        FunctionTriggerKind.Queue => "Layers",
        FunctionTriggerKind.Job => "Send",
        FunctionTriggerKind.Test => "Play",
        _ => throw new ArgumentOutOfRangeException(nameof(trigger)),
    };

    public static string StatusLabel(FunctionInvocationStatus status) => status switch
    {
        FunctionInvocationStatus.Ok => "OK",
        FunctionInvocationStatus.UserError => "User error",
        FunctionInvocationStatus.Failed => "Failed",
        FunctionInvocationStatus.LimitExceeded => "Limit exceeded",
        FunctionInvocationStatus.Cancelled => "Cancelled",
        _ => throw new ArgumentOutOfRangeException(nameof(status)),
    };

    public static string StatusTone(FunctionInvocationStatus status) => status switch
    {
        FunctionInvocationStatus.Ok => DashboardTones.Ok,
        FunctionInvocationStatus.UserError => DashboardTones.Warn,
        FunctionInvocationStatus.Failed => DashboardTones.Danger,
        FunctionInvocationStatus.LimitExceeded => DashboardTones.Danger,
        FunctionInvocationStatus.Cancelled => DashboardTones.Muted,
        _ => throw new ArgumentOutOfRangeException(nameof(status)),
    };

    public static string VersionStateLabel(FunctionVersionState state) => state switch
    {
        FunctionVersionState.Preparing => "Preparing",
        FunctionVersionState.Ready => "Ready",
        FunctionVersionState.Rejected => "Rejected",
        _ => throw new ArgumentOutOfRangeException(nameof(state)),
    };

    public static string VersionStateTone(FunctionVersionState state) => state switch
    {
        FunctionVersionState.Preparing => DashboardTones.Info,
        FunctionVersionState.Ready => DashboardTones.Ok,
        FunctionVersionState.Rejected => DashboardTones.Danger,
        _ => throw new ArgumentOutOfRangeException(nameof(state)),
    };

    private static void Append(StringBuilder url, string name, string value) =>
        url.Append(url.ToString().Contains('?', StringComparison.Ordinal) ? '&' : '?')
            .Append(Uri.EscapeDataString(name))
            .Append('=')
            .Append(Uri.EscapeDataString(value));
}
