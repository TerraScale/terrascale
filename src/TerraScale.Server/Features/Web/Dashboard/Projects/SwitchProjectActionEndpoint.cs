using TerraScale.Endpoints;
using TerraScale.Server.Features.Web.WebShared;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Web.Dashboard.Projects;

public sealed class SwitchProjectActionEndpoint(RequestAuth auth, SystemStore systemStore) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post("/app/_/projects/{projectId}/select");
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
            AuthorizedProjectAccess granted => await SelectAsync(user, granted.Project, cancellationToken),
            AccessDenied denied when denied.StatusCode == StatusCodes.Status401Unauthorized =>
                AppShellTemplate.RedirectStream(AppShellTemplate.LoginRedirect),
            AccessDenied denied => AppShellTemplate.ToastStream("error", denied.Error.Message),
        };
    }

    private async ValueTask<IResult> SelectAsync(AuthenticatedUser user, ProjectInfo project, CancellationToken cancellationToken)
    {
        var listed = await systemStore.ListProjectsAsync(user.UserId, cancellationToken);
        return listed switch
        {
            IReadOnlyList<ProjectInfo> projects => ProjectsTemplates.ViewStream(
                projects,
                project.Id,
                ProjectsTemplates.ViewSignals(project.Id),
                "info",
                $"Switched to project '{project.Name}'."),
            SystemStorageError error => AppShellTemplate.ToastStream("error", $"Could not load projects: {error.Message}"),
        };
    }
}
