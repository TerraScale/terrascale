using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Projects.Models;

public sealed record ProjectsModel(
    IReadOnlyList<ProjectInfo> Projects,
    string? ActiveProjectId,
    DashboardError? Error,
    DateTimeOffset RenderedAt,
    DashboardLiveEvent? LastEvent,
    DashboardUser? User = null,
    AccountSummary? Summary = null)
{
    public ProjectInfo? Active => Projects.FirstOrDefault(p => string.Equals(p.Id, ActiveProjectId, StringComparison.Ordinal));

    public string ActionUrl(string action) => ProjectsRoutes.ActionUrl(action, ActiveProjectId);

    public bool Filterable => Projects.Count > 5;

    public string CreateBusy => DashboardBusy.Signal(ActionUrl("create"));

    public string SeedBusy => DashboardBusy.Signal(ActionUrl("seed-starter"));

    public static bool IsOwner(ProjectInfo project)
    {
        ArgumentNullException.ThrowIfNull(project);
        return string.Equals(project.Role, ProjectRoles.Owner, StringComparison.Ordinal);
    }

    public static string RoleOf(ProjectInfo project)
    {
        ArgumentNullException.ThrowIfNull(project);
        return project.Role is { Length: > 0 } role ? role : "—";
    }

    public int OwnedCount => Projects.Count(IsOwner);

    public static bool CanCreateDatabase(ProjectInfo project)
    {
        ArgumentNullException.ThrowIfNull(project);
        return project.Role is ProjectRoles.Owner or ProjectRoles.Admin or ProjectRoles.Member;
    }

    public static bool CanManageKeys(ProjectInfo project)
    {
        ArgumentNullException.ThrowIfNull(project);
        return project.Role is ProjectRoles.Owner or ProjectRoles.Admin;
    }

    public bool IsActive(ProjectInfo project)
    {
        ArgumentNullException.ThrowIfNull(project);
        return string.Equals(project.Id, ActiveProjectId, StringComparison.Ordinal);
    }
}
