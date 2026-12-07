using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Projects.Models;

public sealed record ProjectsModel(
    IReadOnlyList<ProjectInfo> Projects,
    string? ActiveProjectId,
    DashboardError? Error,
    DateTimeOffset RenderedAt,
    DashboardLiveEvent? LastEvent)
{
    public ProjectInfo? Active => Projects.FirstOrDefault(p => string.Equals(p.Id, ActiveProjectId, StringComparison.Ordinal));

    public string ActionUrl(string action) => ProjectsRoutes.ActionUrl(action, ActiveProjectId);

    public bool Filterable => Projects.Count > 5;

    public string CreateBusy => DashboardBusy.Signal(ActionUrl("create"));

    public string SeedBusy => DashboardBusy.Signal(ActionUrl("seed-starter"));

    public bool IsActive(ProjectInfo project)
    {
        ArgumentNullException.ThrowIfNull(project);
        return string.Equals(project.Id, ActiveProjectId, StringComparison.Ordinal);
    }
}
