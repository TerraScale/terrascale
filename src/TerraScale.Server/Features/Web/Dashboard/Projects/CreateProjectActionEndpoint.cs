using System.Text.Json;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Web.WebShared;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Web.Dashboard.Projects;

public sealed class CreateProjectActionEndpoint(RequestAuth auth, SystemStore systemStore) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post("/app/_/projects");
        AuthenticateInHandler();
        Tags("Web");
        ProducesSse();
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var session = await WebSession.ResolveUserAsync(auth, HttpContext, cancellationToken);
        return session switch
        {
            AuthenticatedUser user => await ReadSignalsAsync(user, cancellationToken),
            UnauthorizedCaller => AppShellTemplate.RedirectStream(AppShellTemplate.LoginRedirect),
        };
    }

    private async ValueTask<IResult> ReadSignalsAsync(AuthenticatedUser user, CancellationToken cancellationToken)
    {
        var signals = await WebSignals.ReadDocumentAsync(HttpContext, cancellationToken);
        return signals switch
        {
            JsonDocument document => await CreateAsync(user, ReadProjectName(document), cancellationToken),
            InvalidSignalPayload invalid => AppShellTemplate.ToastStream("error", invalid.Message),
            null => AppShellTemplate.ToastStream("error", "Missing signals payload."),
        };
    }

    private async ValueTask<IResult> CreateAsync(AuthenticatedUser user, string name, CancellationToken cancellationToken)
    {
        if (name.Length == 0)
        {
            return AppShellTemplate.ToastStream("error", "Enter a project name first.");
        }

        var created = await systemStore.CreateProjectAsync(user.UserId, name, cancellationToken);
        return created switch
        {
            ProjectInfo project => await RefreshAsync(user, project, cancellationToken),
            SystemConflict conflict => AppShellTemplate.ToastStream("error", conflict.Message),
            SystemValidation validation => AppShellTemplate.ToastStream("error", validation.Message),
            SystemStorageError error => AppShellTemplate.ToastStream("error", $"Could not create project: {error.Message}"),
        };
    }

    private async ValueTask<IResult> RefreshAsync(AuthenticatedUser user, ProjectInfo project, CancellationToken cancellationToken)
    {
        var listed = await systemStore.ListProjectsAsync(user.UserId, cancellationToken);
        return listed switch
        {
            IReadOnlyList<ProjectInfo> projects => ProjectsTemplates.ViewStream(
                projects,
                project.Id,
                ProjectsTemplates.CreatedSignals(project.Id),
                "ok",
                $"Project '{project.Name}' created and selected."),
            SystemStorageError error => AppShellTemplate.ToastStream(
                "error",
                $"Project '{project.Name}' was created, but the list could not be refreshed: {error.Message}"),
        };
    }

    private static string ReadProjectName(JsonDocument document)
    {
        using var signals = document;
        return WebSignals.GetString(signals.RootElement, "newProjectName");
    }
}
