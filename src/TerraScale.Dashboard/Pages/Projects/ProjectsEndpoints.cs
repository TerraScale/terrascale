using TerraScale.Dashboard.Pages.Databases;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Projects;

public sealed class ProjectsTabEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : WorkspaceTabEndpoint(scopes)
{
    protected override string TabKey => ProjectsView.Key;

    protected override ValueTask RenderAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken) =>
        ProjectsView.RenderAsync(writer, scope, timeProvider.GetUtcNow(), null, null, cancellationToken);
}

public sealed class ProjectsStreamEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, TimeProvider timeProvider)
    : WorkspaceStreamEndpoint(scopes, live)
{
    protected override string TabKey => ProjectsView.Key;

    protected override bool Accepts(DashboardLiveEvent live, WorkspaceView view) =>
        live.Kind is DashboardLiveKinds.ProjectDeleted
            || (live.Kind is DashboardLiveKinds.SystemChange && live.Collection is "projects");

    protected override ValueTask RenderAsync(
        DatastarWriter writer,
        DashboardTabScope scope,
        WorkspaceView view,
        DashboardLiveEvent? trigger,
        CancellationToken cancellationToken) =>
        ProjectsView.RenderAsync(writer, scope, timeProvider.GetUtcNow(), trigger, null, cancellationToken);
}

public sealed class ProjectsCreateEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : WorkspaceActionEndpoint(scopes)
{
    protected override string TabKey => ProjectsView.Key;

    protected override string ActionPath => "create";

    protected override async ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken)
    {
        var name = form["name"];
        if (!SchemaForms.IsName(name))
        {
            return WorkspaceResponses.Invalid("Project names start with a lowercase letter and use a-z, 0-9 or _.");
        }

        var created = await scope.Client.Projects.CreateAsync(name, cancellationToken);
        return created switch
        {
            ProjectInfo project => Created(project),
            ApiFailure failure => WorkspaceResponses.Failure(failure, ProjectsView.For(scope, timeProvider)),
        };
    }

    private DatastarResponse Created(ProjectInfo project)
    {
        DashboardCookies.SetProject(HttpContext, project.Id);
        return DatastarResults.Redirect(DashboardTabs.PageUrl(ProjectsView.Key, project.Id));
    }
}

public sealed class ProjectsRenameEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : WorkspaceActionEndpoint(scopes)
{
    protected override string TabKey => ProjectsView.Key;

    protected override string ActionPath => "rename";

    protected override async ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken)
    {
        var target = form["target"];
        var name = form["name"];
        if (target.Length == 0)
        {
            return WorkspaceResponses.Invalid("Choose a project to rename.");
        }

        if (!SchemaForms.IsName(name))
        {
            return WorkspaceResponses.Invalid("Project names start with a lowercase letter and use a-z, 0-9 or _.");
        }

        var renamed = await scope.Client.Projects.UpdateProjectAsync(target, name, cancellationToken);
        return renamed switch
        {
            ProjectInfo => DatastarResults.Redirect(DashboardTabs.PageUrl(ProjectsView.Key, scope.ProjectId)),
            ApiFailure failure => WorkspaceResponses.Failure(failure, ProjectsView.For(scope, timeProvider)),
        };
    }
}

public sealed class ProjectsDeleteEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : WorkspaceActionEndpoint(scopes)
{
    protected override string TabKey => ProjectsView.Key;

    protected override string ActionPath => "delete";

    protected override async ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken)
    {
        var target = form["target"];
        if (target.Length == 0)
        {
            return WorkspaceResponses.Invalid("Choose a project to delete.");
        }

        var deleted = await scope.Client.Projects.DeleteAsync(target, cancellationToken);
        return deleted switch
        {
            DeletedResponse => Deleted(scope, target),
            ApiFailure failure => WorkspaceResponses.Failure(failure, ProjectsView.For(scope, timeProvider)),
        };
    }

    private DatastarResponse Deleted(DashboardTabScope scope, string target)
    {
        if (!string.Equals(target, scope.ProjectId, StringComparison.Ordinal))
        {
            return DatastarResults.Redirect(DashboardTabs.PageUrl(ProjectsView.Key, scope.ProjectId));
        }

        DashboardCookies.ClearProject(HttpContext);
        return DatastarResults.Redirect(DashboardTabs.PageUrl(ProjectsView.Key, null));
    }
}

public sealed class ProjectsSwitchEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : WorkspaceActionEndpoint(scopes)
{
    protected override string TabKey => ProjectsView.Key;

    protected override string ActionPath => "switch";

    protected override async ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken)
    {
        var target = form["target"];
        var listed = await scope.Client.Projects.ListAsync(cancellationToken);
        return listed switch
        {
            IReadOnlyList<ProjectInfo> projects => projects.FirstOrDefault(p => string.Equals(p.Id, target, StringComparison.Ordinal)) is { } project
                ? Switch(project)
                : WorkspaceResponses.Invalid("That project no longer exists."),
            ApiFailure failure => WorkspaceResponses.Failure(failure, ProjectsView.For(scope, timeProvider)),
        };
    }

    private DatastarResponse Switch(ProjectInfo project)
    {
        DashboardCookies.SetProject(HttpContext, project.Id);
        return DatastarResults.Redirect(DashboardTabs.PageUrl(ProjectsView.Key, project.Id));
    }
}

public sealed class ProjectsSeedStarterEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : WorkspaceActionEndpoint(scopes)
{
    protected override string TabKey => ProjectsView.Key;

    protected override string ActionPath => "seed-starter";

    protected override async ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken)
    {
        var target = form["target"] is { Length: > 0 } chosen ? chosen : scope.ProjectId ?? string.Empty;
        if (target.Length == 0)
        {
            return NeedProject();
        }

        var seeded = await StarterSeed.RunAsync(scope.Client, target, cancellationToken);
        var targetScope = scope with { ProjectId = target };
        return seeded switch
        {
            StarterSeedReport report => Seeded(targetScope, target, report),
            StarterSeedFailed failed => WorkspaceResponses.Failure(
                DashboardErrorMapper.Map(failed.Failure) with { Title = $"Seeding stopped at {failed.Step}" },
                ProjectsView.For(targetScope, timeProvider)),
        };
    }

    private DatastarResponse Seeded(DashboardTabScope targetScope, string target, StarterSeedReport report) =>
        DatastarResults.Stream(async (writer, ct) =>
        {
            await ProjectsView.For(targetScope, timeProvider)(writer, null, ct);
            await ProjectsView.PatchSeedReportAsync(writer, report, target, ct);
            await DashboardResponses.PatchToastAsync(
                writer,
                DashboardTones.Ok,
                $"{report.Customers} customers, {report.Orders} orders and {report.Events} events in '{report.Database}'.",
                "Starter demo seeded",
                ct);
        });
}
