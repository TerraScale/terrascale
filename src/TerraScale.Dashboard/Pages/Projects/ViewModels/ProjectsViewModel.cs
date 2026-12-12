using TerraScale.Dashboard.Pages.Projects.Models;
using TerraScale.Dashboard.Runtime;
using TerraScale.Dashboard.Pages.Shell.ViewModels;

namespace TerraScale.Dashboard.Pages.Projects.ViewModels;

public sealed class ProjectsViewModel(TimeProvider timeProvider)
{
    public async ValueTask<ProjectsModel> LoadAsync(
        TerraScaleClient sdk,
        string? requestedProjectId,
        DashboardLiveEvent? trigger,
        DashboardError? actionError,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        var now = timeProvider.GetUtcNow();
        var listed = await PagedListing.ProjectsAsync(sdk, cancellationToken);
        return listed switch
        {
            IReadOnlyList<ProjectInfo> projects => new ProjectsModel(projects, ActiveOf(projects, requestedProjectId), actionError, now, trigger),
            ApiFailure failure => new ProjectsModel([], requestedProjectId, DashboardErrorMapper.Map(failure), now, trigger),
        };
    }

    public static async ValueTask<ProjectCommandOutcome> CreateAsync(
        TerraScaleClient sdk,
        string name,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(name);
        if (!SchemaForms.IsName(name))
        {
            return new ProjectValidationFailed("Project names start with a lowercase letter and use a-z, 0-9 or _.");
        }

        return await sdk.Projects.CreateAsync(name, cancellationToken) switch
        {
            ProjectInfo project => new ProjectRedirected(ProjectsRoutes.PageUrl(project.Id), project.Id, false),
            ApiFailure failure => new ProjectFailed(null, DashboardErrorMapper.Map(failure)),
        };
    }

    public static async ValueTask<ProjectCommandOutcome> RenameAsync(
        TerraScaleClient sdk,
        string? activeProjectId,
        RenameProjectInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        if (input.Target.Length == 0)
        {
            return new ProjectValidationFailed("Choose a project to rename.");
        }

        if (!SchemaForms.IsName(input.Name))
        {
            return new ProjectValidationFailed("Project names start with a lowercase letter and use a-z, 0-9 or _.");
        }

        return await sdk.Projects.UpdateProjectAsync(input.Target, input.Name, cancellationToken) switch
        {
            ProjectInfo => new ProjectRedirected(ProjectsRoutes.PageUrl(activeProjectId), null, false),
            ApiFailure failure => new ProjectFailed(null, DashboardErrorMapper.Map(failure)),
        };
    }

    public static async ValueTask<ProjectCommandOutcome> DeleteAsync(
        TerraScaleClient sdk,
        string? activeProjectId,
        DeleteProjectInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(input);
        if (input.Target.Length == 0)
        {
            return new ProjectValidationFailed("Choose a project to delete.");
        }

        if (input.ConfirmName.Length == 0)
        {
            return new ProjectValidationFailed("Type the project name to confirm the deletion.");
        }

        return await sdk.Projects.GetProjectAsync(input.Target, cancellationToken) switch
        {
            ProjectInfo project when !string.Equals(project.Name, input.ConfirmName, StringComparison.Ordinal) =>
                new ProjectValidationFailed($"The name you typed does not match '{project.Name}'. Nothing was deleted."),
            ProjectInfo project => await DeleteConfirmedAsync(sdk, activeProjectId, project.Id, cancellationToken),
            ApiFailure failure => new ProjectFailed(null, DashboardErrorMapper.Map(failure)),
        };
    }

    private static async ValueTask<ProjectCommandOutcome> DeleteConfirmedAsync(
        TerraScaleClient sdk,
        string? activeProjectId,
        string target,
        CancellationToken cancellationToken) =>
        await sdk.Projects.DeleteAsync(target, cancellationToken) switch
        {
            DeletedResponse => string.Equals(target, activeProjectId, StringComparison.Ordinal)
                ? new ProjectRedirected(ProjectsRoutes.PageUrl(null), null, true)
                : new ProjectRedirected(ProjectsRoutes.PageUrl(activeProjectId), null, false),
            ApiFailure failure => new ProjectFailed(null, DashboardErrorMapper.Map(failure)),
        };

    public static async ValueTask<ProjectCommandOutcome> SeedStarterAsync(
        TerraScaleClient sdk,
        string? activeProjectId,
        string requestedTarget,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(requestedTarget);
        var target = requestedTarget.Length > 0 ? requestedTarget : activeProjectId ?? string.Empty;
        if (target.Length == 0)
        {
            return new ProjectValidationFailed("Select or create a project first.");
        }

        return await StarterSeed.RunAsync(sdk, target, cancellationToken) switch
        {
            StarterSeedReport report => new ProjectSeeded(target, report),
            StarterSeedFailed failed => new ProjectFailed(
                target,
                DashboardErrorMapper.Map(failed.Failure) with { Title = $"Seeding stopped at {failed.Step}" }),
        };
    }

    private static string? ActiveOf(IReadOnlyList<ProjectInfo> projects, string? requested) =>
        requested is { Length: > 0 }
            ? projects.FirstOrDefault(p => string.Equals(p.Id, requested, StringComparison.Ordinal))?.Id
            : projects.Count > 0 ? projects[0].Id : null;
}
