using TerraScale.Dashboard.Pages.Projects.Models;
using TerraScale.Dashboard.Pages.Shell.ViewModels;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Projects.ViewModels;

public sealed class ProjectsViewModel(TimeProvider timeProvider)
{
    private const int MaxMetricsProjects = 12;
    private const int MaxMetricsConcurrency = 6;
    private const int RegionSampleLimit = 10;
    private const string OwnershipSwitchingCode = "ownership_switching";
    private const string PlatformProtectedCode = "platform_project_protected";

    public async ValueTask<ProjectsModel> LoadAsync(
        DashboardTabScope scope,
        DashboardLiveEvent? trigger,
        DashboardError? actionError,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var now = timeProvider.GetUtcNow();
        var state = scope.InitialShell ?? await ShellViewModel.LoadAsync(scope.Client, scope.ProjectId ?? string.Empty, null, cancellationToken);
        var activeProjectId = ActiveOf(state.Projects, scope.ProjectId);
        var transfers = scope.Client.Projects.ListTransfersAsync(cancellationToken);
        var (metrics, truncated) = await LoadMetricsAsync(scope.Client, state.Projects, activeProjectId, cancellationToken);
        return new ProjectsModel(state.Projects, activeProjectId, state.ProjectsError ?? actionError, now, trigger)
        {
            Transfers = await transfers switch
            {
                ProjectTransferList list => list,
                ApiFailure => null,
            },
            Metrics = metrics,
            Summary = state.Summary,
            MetricsTruncated = truncated,
        };
    }

    public static async ValueTask<ProjectCommandOutcome> CreateAsync(
        TerraScaleClient sdk,
        string name,
        bool onboarding,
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
            ProjectInfo project => new ProjectRedirected(
                onboarding ? DashboardTabs.PageUrl("databases", project.Id) + "#databases-create" : ProjectsRoutes.PageUrl(project.Id),
                project.Id,
                false),
            ApiFailure failure when IsDuplicateName(failure) => new ProjectValidationFailed(DuplicateName(name)),
            ApiFailure failure => new ProjectFailed(null, CreateRefusal(failure)),
        };
    }

    private static bool IsDuplicateName(ApiFailure failure) =>
        failure is Conflict { Code: ApiErrorCodes.Conflict or ApiErrorCodes.UniqueViolation } conflict &&
        conflict.Message.EndsWith("already exists.", StringComparison.Ordinal);

    private static string DuplicateName(string name) => $"A project named {name} already exists. Choose a different name.";

    private static DashboardError CreateRefusal(ApiFailure failure) =>
        failure is Forbidden { Code: ApiErrorCodes.FeatureDisabled }
            ? new DashboardError(
                "Project creation is turned off",
                "Creating new projects is turned off for your account right now, so this project was not created. Your existing projects still work.",
                StatusCodes.Status403Forbidden,
                DashboardTones.Warn,
                ApiErrorCodes.FeatureDisabled)
            : DashboardErrorMapper.Map(failure);

    public static ValueTask<ProjectCommandOutcome> CreateAsync(
        TerraScaleClient sdk,
        string name,
        CancellationToken cancellationToken) =>
        CreateAsync(sdk, name, false, cancellationToken);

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
            ApiFailure failure when IsDuplicateName(failure) => new ProjectValidationFailed(DuplicateName(input.Name)),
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
            ProjectInfo project => await DeleteConfirmedAsync(sdk, activeProjectId, project, cancellationToken),
            ApiFailure failure when failure is NotFound => AlreadyDeleted(activeProjectId, input.Target),
            ApiFailure failure => new ProjectFailed(null, DashboardErrorMapper.Map(failure)),
        };
    }

    private static async ValueTask<ProjectCommandOutcome> DeleteConfirmedAsync(
        TerraScaleClient sdk,
        string? activeProjectId,
        ProjectInfo project,
        CancellationToken cancellationToken) =>
        await sdk.Projects.DeleteAsync(project.Id, cancellationToken) switch
        {
            DeletedResponse => Deleted(activeProjectId, project.Id, $"Project '{project.Name}' was deleted. Its data is being removed in the background."),
            ApiFailure failure when failure is NotFound => AlreadyDeleted(activeProjectId, project.Id),
            ApiFailure failure => new ProjectFailed(null, DeleteRefusal(failure)),
        };

    private static ProjectRedirected AlreadyDeleted(string? activeProjectId, string target) =>
        Deleted(activeProjectId, target, "This project is already deleted.");

    private static ProjectRedirected Deleted(string? activeProjectId, string target, string notice) =>
        string.Equals(target, activeProjectId, StringComparison.Ordinal)
            ? new ProjectRedirected(ProjectsRoutes.PageUrl(null), null, true, notice)
            : new ProjectRedirected(ProjectsRoutes.PageUrl(activeProjectId), null, false, notice);

    private static DashboardError DeleteRefusal(ApiFailure failure)
    {
        var error = DashboardErrorMapper.Map(failure);
        return error with { Title = "Project not deleted", Message = DeleteRefusalMessage(failure, error.Message) };
    }

    private static string DeleteRefusalMessage(ApiFailure failure, string fallback)
    {
        if (failure.OutcomeUnknown)
        {
            return "We could not confirm the deletion. Refresh this page: if the project is still listed, delete it again.";
        }

        if (failure is Conflict { Code: OwnershipSwitchingCode } switching)
        {
            return switching.Message;
        }

        if (failure is Conflict { Code: PlatformProtectedCode })
        {
            return "This is the internal TerraScale project. It cannot be deleted.";
        }

        if (failure is Conflict { Code: ApiErrorCodes.DatabaseBusy })
        {
            return "The project is busy right now, so it was not deleted. Try again in a few seconds.";
        }

        if (failure is Forbidden)
        {
            return "Only the owner of this project can delete it. Ask the owner to delete it, or to transfer it to you first.";
        }

        return failure is ServiceUnavailable
            ? "The project was not deleted because the server is briefly unavailable. Nothing was changed. Try again in a few seconds."
            : fallback;
    }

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

    private static async ValueTask<(IReadOnlyDictionary<string, ProjectMetrics> Metrics, bool Truncated)> LoadMetricsAsync(
        TerraScaleClient sdk,
        IReadOnlyList<ProjectInfo> projects,
        string? activeProjectId,
        CancellationToken cancellationToken)
    {
        if (projects.Count == 0)
        {
            return (new Dictionary<string, ProjectMetrics>(StringComparer.Ordinal), false);
        }

        var targets = new List<ProjectInfo>(Math.Min(projects.Count, MaxMetricsProjects));
        if (activeProjectId is { Length: > 0 } activeId
            && projects.FirstOrDefault(p => string.Equals(p.Id, activeId, StringComparison.Ordinal)) is { } activeProject)
        {
            targets.Add(activeProject);
        }

        foreach (var project in projects)
        {
            if (targets.Count >= MaxMetricsProjects)
            {
                break;
            }

            if (targets.All(existing => !string.Equals(existing.Id, project.Id, StringComparison.Ordinal)))
            {
                targets.Add(project);
            }
        }

        using var gate = new SemaphoreSlim(MaxMetricsConcurrency, MaxMetricsConcurrency);
        var tasks = targets.Select(project => LoadProjectMetricsAsync(sdk, project, gate, cancellationToken)).ToArray();
        var results = await Task.WhenAll(tasks);
        var map = new Dictionary<string, ProjectMetrics>(results.Length, StringComparer.Ordinal);
        foreach (var (projectId, metrics) in results)
        {
            if (metrics is not null)
            {
                map[projectId] = metrics;
            }
        }

        return (map, projects.Count > targets.Count || results.Any(static result => result.Metrics is null));
    }

    private static async Task<(string ProjectId, ProjectMetrics? Metrics)> LoadProjectMetricsAsync(
        TerraScaleClient sdk,
        ProjectInfo project,
        SemaphoreSlim gate,
        CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            var projectId = project.Id;
            var counts = sdk.Projects.GetDatabaseCapacityAsync(projectId, cancellationToken);
            var directory = sdk.Tenancy(projectId).ListDatabaseDirectoryAsync(
                new DatabaseDirectoryQuery(Limit: RegionSampleLimit),
                cancellationToken);
            ProjectMetrics? sampled = await directory switch
            {
                DatabaseDirectoryPage page => MetricsOf(page),
                ApiFailure => null,
            };
            var result = await counts switch
            {
                DatabaseCapacity { Used: { } total } capacity => new ProjectMetrics(
                    (int)Math.Min(total, int.MaxValue),
                    sampled?.Regions ?? [],
                    Breakdown: ProjectMetrics.DatabaseBreakdown(capacity, project.IsPlatform)),
                DatabaseCapacity or ApiFailure => sampled is null ? null : sampled with { AtLeast = true },
            };
            return (projectId, result);
        }
        finally
        {
            gate.Release();
        }
    }

    private static ProjectMetrics MetricsOf(DatabaseDirectoryPage page)
    {
        var regions = page.Items
            .SelectMany(static entry => entry.Database.Regions)
            .Where(static region => !string.IsNullOrWhiteSpace(region))
            .Select(static region => region.Trim().ToUpperInvariant())
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToArray();
        return page.NextCursor is not { Length: > 0 }
            ? new ProjectMetrics((int)Math.Min(page.Total ?? page.Items.Count, int.MaxValue), regions)
            : new ProjectMetrics(page.Items.Count, regions, AtLeast: true);
    }

    private static string? ActiveOf(IReadOnlyList<ProjectInfo> projects, string? requested) =>
        requested is { Length: > 0 }
            ? projects.FirstOrDefault(p => string.Equals(p.Id, requested, StringComparison.Ordinal))?.Id
            : projects.Count > 0 ? projects[0].Id : null;
}
