using Microsoft.AspNetCore.WebUtilities;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Shell;

public sealed record ShellTarget(DashboardTab? Tab, string Path, IQueryCollection Query)
{
    public string ProjectId => Query.TryGetValue(DashboardTabScopes.ProjectQuery, out var values) && values.Count > 0 && values[0] is { } value ? value : string.Empty;
}

public static class ShellProjects
{
    public static AccountSummary? SummaryOf(GetAccountSummaryOutcome outcome) => outcome switch
    {
        AccountSummary summary => summary,
        ApiFailure => null,
    };

    public static (IReadOnlyList<ProjectInfo> Projects, DashboardError? Error) Of(ListProjectsOutcome outcome) => outcome switch
    {
        IReadOnlyList<ProjectInfo> items => (items, null),
        ApiFailure failure => ([], DashboardErrorMapper.Map(failure)),
    };

    public static ProjectInfo? Select(IReadOnlyList<ProjectInfo> projects, string requested, string? remembered)
    {
        ArgumentNullException.ThrowIfNull(projects);
        return projects.FirstOrDefault(p => string.Equals(p.Id, requested, StringComparison.Ordinal))
            ?? projects.FirstOrDefault(p => string.Equals(p.Id, remembered, StringComparison.Ordinal))
            ?? (projects.Count > 0 ? projects[0] : null);
    }

    public static void Remember(HttpContext context, ProjectInfo? active)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (active is not null && !string.Equals(active.Id, DashboardCookies.Read(context, DashboardCookies.Project), StringComparison.Ordinal))
        {
            DashboardCookies.SetProject(context, active.Id);
        }
    }

    public static ShellTarget Parse(string raw)
    {
        var safe = DashboardUrls.SafeNext(raw);
        var hash = safe.IndexOf('#', StringComparison.Ordinal);
        if (hash >= 0)
        {
            safe = safe[..hash];
        }

        var queryStart = safe.IndexOf('?', StringComparison.Ordinal);
        var path = (queryStart >= 0 ? safe[..queryStart] : safe).TrimEnd('/');
        var query = new QueryCollection(QueryHelpers.ParseQuery(queryStart >= 0 ? safe[queryStart..] : string.Empty));
        var tab = string.Equals(path, DashboardUrls.AppHome, StringComparison.Ordinal) || path.Length == 0
            ? DashboardTabs.Default
            : path.StartsWith(DashboardUrls.AppHome + "/", StringComparison.Ordinal) && path.IndexOf('/', DashboardUrls.AppHome.Length + 1) < 0
                ? DashboardTabs.Find(Uri.UnescapeDataString(path[(DashboardUrls.AppHome.Length + 1)..]))
                : null;
        return new ShellTarget(tab, safe, query);
    }
}
