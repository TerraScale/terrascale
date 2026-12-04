using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Projects;

public sealed record ProjectsModel(
    IReadOnlyList<ProjectInfo> Projects,
    string? ActiveProjectId,
    DashboardError? Error,
    DateTimeOffset RenderedAt,
    DashboardLiveEvent? LastEvent,
    StarterSeedReport? Seed)
{
    public ProjectInfo? Active => Projects.FirstOrDefault(p => string.Equals(p.Id, ActiveProjectId, StringComparison.Ordinal));

    public string ActionUrl(string action) => DashboardTabs.ActionUrl(ProjectsView.Key, action, ActiveProjectId);
}

public static class ProjectsView
{
    public const string Key = "projects";

    public static async ValueTask RenderAsync(
        DatastarWriter writer,
        DashboardTabScope scope,
        DateTimeOffset now,
        DashboardLiveEvent? trigger,
        DashboardError? actionError,
        StarterSeedReport? seed,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var listed = await scope.Client.Projects.ListAsync(cancellationToken);
        var model = listed switch
        {
            IReadOnlyList<ProjectInfo> projects => new ProjectsModel(projects, ActiveOf(projects, scope.ProjectId), actionError, now, trigger, seed),
            ApiFailure failure => new ProjectsModel([], scope.ProjectId, DashboardErrorMapper.Map(failure), now, trigger, seed),
        };
        await DashboardResponses.PatchTabAsync<ProjectsTab>(
            writer,
            DashboardResponses.Parameters((nameof(ProjectsTab.Model), model)),
            cancellationToken);
    }

    public static WorkspaceRender For(DashboardTabScope scope, TimeProvider timeProvider, StarterSeedReport? seed = null) =>
        (writer, error, cancellationToken) => RenderAsync(writer, scope, timeProvider.GetUtcNow(), null, error, seed, cancellationToken);

    private static string? ActiveOf(IReadOnlyList<ProjectInfo> projects, string? requested) =>
        projects.FirstOrDefault(p => string.Equals(p.Id, requested, StringComparison.Ordinal))?.Id
            ?? (projects.Count > 0 ? projects[0].Id : null);
}
