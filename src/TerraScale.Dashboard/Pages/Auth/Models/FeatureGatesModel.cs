using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Auth.Models;

public sealed record FeatureGatesModel(
    string ProjectId,
    string SelectedKey,
    IReadOnlyList<FeatureGate> Gates,
    DashboardError? Error = null)
{
    public const string Tab = "auth";
    public const string Action = "features/change";
    public const string CreateForm = "feature-create";
    public const string OverrideForm = "feature-override";
    public const string Selection = "feature";

    public FeatureGate? Selected => Gates.FirstOrDefault(gate => string.Equals(gate.Key, SelectedKey, StringComparison.Ordinal));

    public int EnabledCount => Gates.Count(static gate => gate.Enabled);

    public int TotalOverrideCount => Gates.Sum(static gate => gate.Overrides.Count);

    public string Filter { get; } = DashboardBusy.Signal("feature-filter", ProjectId, SelectedKey);

    public string ChangeUrl => ConsoleActions.Url(Tab, Action, ProjectId, (Selection, SelectedKey));

    public string Page(string? key = null) => WorkspaceExpressions.WithQuery(DashboardTabs.PageUrl(Tab, ProjectId), (Selection, key));

    public string Navigate(string? key = null) =>
        DashboardNav.InTab(WorkspaceExpressions.WithQuery(DashboardTabs.FragmentUrl(Tab, ProjectId), (Selection, key)));

    public string Busy(string action, string? tenantId = null) => DashboardBusy.Signal(Tab, ProjectId, SelectedKey, action, tenantId);

    public static string ControlId(string prefix, string value) => $"{prefix}-{DashboardBusy.Signal(prefix, value)}";

    public static string State(bool enabled) => enabled ? "Enabled" : "Disabled";
}
