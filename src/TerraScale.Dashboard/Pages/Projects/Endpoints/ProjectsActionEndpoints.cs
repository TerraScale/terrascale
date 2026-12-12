using TerraScale.Dashboard.Pages.Projects.Models;
using TerraScale.Dashboard.Pages.Projects.ViewModels;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Projects.Endpoints;

public abstract class ProjectsActionEndpoint(DashboardTabScopes scopes, ProjectsViewModel viewModel) : WorkspaceActionEndpoint(scopes)
{
    protected override string TabKey => ProjectsRoutes.Key;

    protected override async ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken)
    {
        if (IsPlatformProject(form["target"]))
        {
            return DatastarResults.Status(StatusCodes.Status404NotFound, "Project not found.");
        }

        var outcome = await ExecuteCommandAsync(scope, form, cancellationToken);
        return outcome switch
        {
            ProjectRedirected redirected => Redirect(redirected),
            ProjectSeeded seeded => Seeded(scope, seeded),
            ProjectValidationFailed invalid => WorkspaceResponses.Invalid(invalid.Message),
            ProjectFailed failed => WorkspaceResponses.Failure(
                failed.Error,
                ProjectsRenderer.For(viewModel, failed.ProjectId is { Length: > 0 } projectId ? scope with { ProjectId = projectId } : scope)),
        };
    }

    protected abstract ValueTask<ProjectCommandOutcome> ExecuteCommandAsync(
        DashboardTabScope scope,
        DashboardForm form,
        CancellationToken cancellationToken);

    private DatastarResponse Redirect(ProjectRedirected redirected)
    {
        if (redirected.SetProjectId is { Length: > 0 } projectId)
        {
            DashboardCookies.SetProject(HttpContext, projectId);
        }
        else if (redirected.ClearProjectCookie)
        {
            DashboardCookies.ClearProject(HttpContext);
        }

        return DatastarResults.Redirect(redirected.Url);
    }

    private DatastarResponse Seeded(DashboardTabScope scope, ProjectSeeded seeded)
    {
        var targetScope = scope with { ProjectId = seeded.ProjectId };
        return DatastarResults.Stream(async (writer, ct) =>
        {
            await ProjectsRenderer.RenderAsync(viewModel, writer, targetScope, null, null, ct);
            await ProjectsRenderer.PatchSeedReportAsync(writer, seeded.Report, seeded.ProjectId, ct);
            await DashboardResponses.PatchToastAsync(
                writer,
                DashboardTones.Ok,
                $"Added {seeded.Report.Customers} customers, {seeded.Report.Orders} orders and {seeded.Report.Events} events to '{seeded.Report.Database}'. Rows that already existed were left as they were.",
                "Starter demo seeded",
                ct);
        });
    }
}

public sealed class ProjectsCreateEndpoint(DashboardTabScopes scopes, ProjectsViewModel viewModel) : ProjectsActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "create";

    protected override ValueTask<ProjectCommandOutcome> ExecuteCommandAsync(
        DashboardTabScope scope,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        ProjectsViewModel.CreateAsync(scope.Client, form["name"], form["onboarding"] == "1", cancellationToken);
}

public sealed class ProjectsRenameEndpoint(DashboardTabScopes scopes, ProjectsViewModel viewModel) : ProjectsActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "rename";

    protected override ValueTask<ProjectCommandOutcome> ExecuteCommandAsync(
        DashboardTabScope scope,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        ProjectsViewModel.RenameAsync(scope.Client, scope.ProjectId, new RenameProjectInput(form["target"], form["name"]), cancellationToken);
}

public sealed class ProjectsDeleteEndpoint(DashboardTabScopes scopes, ProjectsViewModel viewModel) : ProjectsActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "delete";

    protected override ValueTask<ProjectCommandOutcome> ExecuteCommandAsync(
        DashboardTabScope scope,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        ProjectsViewModel.DeleteAsync(scope.Client, scope.ProjectId, new DeleteProjectInput(form["target"], form.Raw("confirmName")), cancellationToken);
}

public sealed class ProjectsSeedStarterEndpoint(DashboardTabScopes scopes, ProjectsViewModel viewModel) : ProjectsActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "seed-starter";

    protected override ValueTask<ProjectCommandOutcome> ExecuteCommandAsync(
        DashboardTabScope scope,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        ProjectsViewModel.SeedStarterAsync(scope.Client, scope.ProjectId, form["target"], cancellationToken);
}
