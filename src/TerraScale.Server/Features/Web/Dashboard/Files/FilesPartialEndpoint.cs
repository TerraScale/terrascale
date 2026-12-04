using TerraScale.Endpoints;
using TerraScale.Server.Features.Web.WebShared;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Web.Dashboard.Files;

public sealed class FilesPartialEndpoint(RequestAuth auth, SystemStore systemStore) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/app/_/files");
        AuthenticateInHandler();
        Tags("Web");
        ProducesSse();
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var session = await WebSession.ResolveUserAsync(auth, HttpContext, cancellationToken);
        FilesResponse response = session switch
        {
            AuthenticatedUser user => await RenderAsync(user, cancellationToken),
            UnauthorizedCaller unauthorized => new FilesLoginRedirect(unauthorized.Reason),
        };
        return FilesWorkspace.ToResult(response);
    }

    private async ValueTask<FilesResponse> RenderAsync(AuthenticatedUser user, CancellationToken cancellationToken)
    {
        var signals = await FilesWorkspace.ReadSignalsAsync(HttpContext, cancellationToken);
        var signalProjectId = signals switch
        {
            FilesSignals values => values.ActiveProjectId,
            InvalidSignalPayload => string.Empty,
        };
        var scope = await FilesWorkspace.ResolveScopeAsync(
            auth,
            systemStore,
            HttpContext,
            user,
            signalProjectId,
            allowFallback: true,
            cancellationToken);
        return scope switch
        {
            ProjectInfo project => await FilesWorkspace.LoadScreenAsync(
                systemStore,
                project,
                WebSession.QueryValue(HttpContext, "bucket"),
                FilesWorkspace.QueryPrefix(HttpContext),
                toast: null,
                resetForm: false,
                cancellationToken),
            UnauthorizedCaller unauthorized => new FilesLoginRedirect(unauthorized.Reason),
            FilesScopeFailure failure => FilesWorkspace.FailureScreen(failure, toast: null),
        };
    }
}
