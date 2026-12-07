using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Shell.Models;

public sealed record ShellTarget(DashboardTab? Tab, string Path, IQueryCollection Query)
{
    public string ProjectId => Query.TryGetValue(DashboardTabScopes.ProjectQuery, out var values) && values.Count > 0 && values[0] is { } value ? value : string.Empty;
}

public sealed record ShellState(
    IReadOnlyList<ProjectInfo> Projects,
    DashboardError? ProjectsError,
    AccountSummary? Summary,
    ProjectInfo? ActiveProject);

public sealed record ShellNavigationModel(
    DashboardTab Tab,
    ShellState State,
    string? StreamUrl,
    bool NeedsProject,
    IReadOnlyDictionary<string, object?> Signals,
    string PageTitle);

public sealed record ShellMessageModel(
    string Heading,
    string? Message,
    DashboardError? Error,
    string PrimaryUrl,
    string PrimaryLabel,
    string? SecondaryUrl = null,
    string? SecondaryLabel = null);
