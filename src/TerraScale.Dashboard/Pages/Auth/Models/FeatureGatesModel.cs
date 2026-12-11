using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Auth.Models;

public sealed record FeatureGatesModel(
    string ProjectId,
    string SelectedKey,
    IReadOnlyList<FeatureGate> Gates,
    bool IsPlatform = false,
    DashboardError? Error = null)
{
    public const string Tab = "auth";
    public const string Action = "features/change";
    public const string CreateForm = "feature-create";
    public const string OverrideForm = "feature-override";
    public const string Selection = "feature";

    public static IReadOnlyList<string> PlatformKeys { get; } = ["signups", "checkout", "create-projects", "create-databases", "create-webhooks"];

    public bool GlobalOnly => IsPlatform && SelectedKey == "signups";

    public string DefaultLabel => IsPlatform ? "Global default" : "Project default";

    public string DeleteEffect => IsPlatform && PlatformKeys.Contains(SelectedKey, StringComparer.Ordinal)
        ? "TerraScale will enable this feature for everyone again."
        : "The feature will evaluate as disabled for everyone.";

    public FeatureGate? Selected => Gates.FirstOrDefault(gate => string.Equals(gate.Key, SelectedKey, StringComparison.Ordinal));

    public string Filter { get; } = DashboardBusy.Signal("feature-filter", ProjectId, SelectedKey);

    public string ChangeUrl => ConsoleActions.Url(Tab, Action, ProjectId, (Selection, SelectedKey));

    public string Page(string? key = null) => WorkspaceExpressions.WithQuery(DashboardTabs.PageUrl(Tab, ProjectId), (Selection, key));

    public string Navigate(string? key = null) =>
        DashboardNav.InTab(WorkspaceExpressions.WithQuery(DashboardTabs.FragmentUrl(Tab, ProjectId), (Selection, key)));

    public string Busy(string action, string? tenantId = null) => DashboardBusy.Signal(Tab, ProjectId, SelectedKey, action, tenantId);

    public static string State(bool enabled) => enabled ? "Enabled" : "Disabled";
}
