using TerraScale.Endpoints;
using TerraScale.Server.Features.Web.WebShared;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Web.Dashboard.Projects;

public sealed class DeleteProjectActionEndpoint(RequestAuth auth, SystemStore systemStore) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/app/_/projects/{projectId}");
        AuthenticateInHandler();
        Tags("Web");
        ProducesSse();
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var session = await WebSession.ResolveUserAsync(auth, HttpContext, cancellationToken);
        return session switch
        {
            AuthenticatedUser user => await AuthorizeAsync(user, cancellationToken),
            UnauthorizedCaller => AppShellTemplate.RedirectStream(AppShellTemplate.LoginRedirect),
        };
    }

    private async ValueTask<IResult> AuthorizeAsync(AuthenticatedUser user, CancellationToken cancellationToken)
    {
        var projectId = WebSession.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AuthorizedProjectAccess granted => await DeleteAsync(user, granted.Project, cancellationToken),
            AccessDenied denied when denied.StatusCode == StatusCodes.Status401Unauthorized =>
                AppShellTemplate.RedirectStream(AppShellTemplate.LoginRedirect),
            AccessDenied denied => AppShellTemplate.ToastStream("error", denied.Error.Message),
        };
    }

    private async ValueTask<IResult> DeleteAsync(AuthenticatedUser user, ProjectInfo project, CancellationToken cancellationToken)
    {
        var deleted = await systemStore.DeleteProjectAsync(project.Id, cancellationToken);
        return deleted switch
        {
            bool => await RefreshAsync(user, project, cancellationToken),
            SystemNotFound notFound => AppShellTemplate.ToastStream("error", notFound.Message),
            SystemStorageError error => AppShellTemplate.ToastStream("error", $"Could not delete project: {error.Message}"),
        };
    }

    private async ValueTask<IResult> RefreshAsync(AuthenticatedUser user, ProjectInfo project, CancellationToken cancellationToken)
    {
        var listed = await systemStore.ListProjectsAsync(user.UserId, cancellationToken);
        return listed switch
        {
            IReadOnlyList<ProjectInfo> projects => ShowRemaining(projects, project),
            SystemStorageError error => AppShellTemplate.ToastStream(
                "error",
                $"Project '{project.Name}' was deleted, but the list could not be refreshed: {error.Message}"),
        };
    }

    private IResult ShowRemaining(IReadOnlyList<ProjectInfo> projects, ProjectInfo project)
    {
        var activeProjectId = ProjectsTemplates.ResolveActiveProjectId(projects, WebSession.QueryValue(HttpContext, "projectId"));
        return ProjectsTemplates.ViewStream(
            projects,
            activeProjectId,
            ProjectsTemplates.ViewSignals(activeProjectId),
            "ok",
            $"Project '{project.Name}' deleted.");
    }
}
