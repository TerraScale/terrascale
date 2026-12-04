using System.Diagnostics;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Web.WebShared;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Web.Dashboard.Health;

public sealed class HealthPartialEndpoint(RequestAuth auth, SystemStore systemStore, ServerConfig config) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/app/_/health");
        AuthenticateInHandler();
        Tags("Web");
        ProducesSse();
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var session = await WebSession.ResolveUserAsync(auth, HttpContext, cancellationToken);
        return session switch
        {
            AuthenticatedUser user => await ProbeAsync(user, cancellationToken),
            UnauthorizedCaller => AppShellTemplate.RedirectStream(AppShellTemplate.LoginRedirect),
        };
    }

    private async ValueTask<IResult> ProbeAsync(AuthenticatedUser user, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        var listed = await systemStore.ListProjectsAsync(user.UserId, cancellationToken);
        var latency = Stopwatch.GetElapsedTime(started);
        var probe = listed switch
        {
            IReadOnlyList<ProjectInfo> projects => new HealthProbe(
                true,
                latency,
                $"{AppShellTemplate.Count(projects.Count)} project record(s) read"),
            SystemStorageError error => new HealthProbe(false, latency, error.Message),
        };
        var html = HealthTemplates.RenderWorkspace(probe, config);
        return DatastarSse.Stream(async (sse, streamCancellationToken) =>
        {
            await DatastarSse.PatchSignalsAsync(sse, HealthTemplates.ViewSignals, cancellationToken: streamCancellationToken);
            await DatastarSse.PatchElementsAsync(sse, html, cancellationToken: streamCancellationToken);
        });
    }
}
