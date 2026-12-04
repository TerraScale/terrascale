using TerraScale.Endpoints;
using TerraScale.Server.Features.Web.Dashboard.Projects;
using TerraScale.Server.Features.Web.WebShared;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Web.Dashboard;

public sealed class AppShellEndpoint(RequestAuth auth, SystemStore systemStore, ServerConfig config) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/app");
        AuthenticateInHandler();
        Tags("Web");
        Produces(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var session = await WebSession.ResolveUserAsync(auth, HttpContext, cancellationToken);
        return session switch
        {
            AuthenticatedUser user => await RenderAsync(user, cancellationToken),
            UnauthorizedCaller => Results.Redirect(AppShellTemplate.LoginRedirect),
        };
    }

    private async ValueTask<IResult> RenderAsync(AuthenticatedUser user, CancellationToken cancellationToken)
    {
        var listed = await systemStore.ListProjectsAsync(user.UserId, cancellationToken);
        return listed switch
        {
            IReadOnlyList<ProjectInfo> projects => RenderShell(user, projects),
            SystemStorageError error => WebHtml.HtmlResult(
                AppShellTemplate.RenderErrorPage($"Dashboard is temporarily unavailable: {error.Message}"),
                StatusCodes.Status503ServiceUnavailable),
        };
    }

    private IResult RenderShell(AuthenticatedUser user, IReadOnlyList<ProjectInfo> projects)
    {
        var activeProjectId = ProjectsTemplates.ResolveActiveProjectId(projects, WebSession.QueryValue(HttpContext, "projectId"));
        var initialTab = AppShellTemplate.ResolveTab(WebSession.QueryValue(HttpContext, "tab"));
        HttpContext.Response.Headers.CacheControl = "no-store";
        return WebHtml.HtmlResult(AppShellTemplate.Render(user, projects, activeProjectId, initialTab, config));
    }
}
