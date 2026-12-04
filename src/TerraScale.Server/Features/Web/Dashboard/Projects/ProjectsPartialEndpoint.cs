using TerraScale.Endpoints;
using TerraScale.Server.Features.Web.WebShared;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Web.Dashboard.Projects;

public sealed class ProjectsPartialEndpoint(RequestAuth auth, SystemStore systemStore) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/app/_/projects");
        AuthenticateInHandler();
        Tags("Web");
        ProducesSse();
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var session = await WebSession.ResolveUserAsync(auth, HttpContext, cancellationToken);
        return session switch
        {
            AuthenticatedUser user => await RenderAsync(user, cancellationToken),
            UnauthorizedCaller => AppShellTemplate.RedirectStream(AppShellTemplate.LoginRedirect),
        };
    }

    private async ValueTask<IResult> RenderAsync(AuthenticatedUser user, CancellationToken cancellationToken)
    {
        var requested = WebSession.QueryValue(HttpContext, "projectId");
        var listed = await systemStore.ListProjectsAsync(user.UserId, cancellationToken);
        return listed switch
        {
            IReadOnlyList<ProjectInfo> projects => ShowProjects(projects, requested),
            SystemStorageError error => AppShellTemplate.ToastStream("error", $"Could not load projects: {error.Message}"),
        };
    }

    private static IResult ShowProjects(IReadOnlyList<ProjectInfo> projects, string requested)
    {
        var activeProjectId = ProjectsTemplates.ResolveActiveProjectId(projects, requested);
        return ProjectsTemplates.ViewStream(projects, activeProjectId, ProjectsTemplates.ViewSignals(activeProjectId));
    }
}
