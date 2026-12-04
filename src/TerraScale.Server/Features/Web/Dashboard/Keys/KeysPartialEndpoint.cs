using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Web.WebShared;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Web.Dashboard.Keys;

public sealed class KeysPartialEndpoint(RequestAuth auth, SystemStore systemStore, DocumentEngine engine) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/app/_/keys");
        AuthenticateInHandler();
        Tags("Web");
        ProducesSse();
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var session = await WebSession.ResolveUserAsync(auth, HttpContext, cancellationToken);
        KeysResponse response = session switch
        {
            AuthenticatedUser user => await RenderAsync(user, cancellationToken),
            UnauthorizedCaller unauthorized => new KeysLoginRedirect(unauthorized.Reason),
        };
        return KeysWorkspace.ToResult(response);
    }

    private async ValueTask<KeysResponse> RenderAsync(AuthenticatedUser user, CancellationToken cancellationToken)
    {
        var signals = await KeysWorkspace.ReadSignalsAsync(HttpContext, cancellationToken);
        var signalProjectId = signals switch
        {
            KeysSignals values => values.ActiveProjectId,
            InvalidSignalPayload => string.Empty,
        };
        var scope = await KeysWorkspace.ResolveScopeAsync(
            auth,
            systemStore,
            HttpContext,
            user,
            signalProjectId,
            allowFallback: true,
            cancellationToken);
        return scope switch
        {
            ProjectInfo project => await KeysWorkspace.LoadScreenAsync(
                systemStore,
                engine,
                project,
                KeysReveal.None,
                toast: null,
                resetKeyForm: false,
                resetOAuthForm: false,
                cancellationToken),
            UnauthorizedCaller unauthorized => new KeysLoginRedirect(unauthorized.Reason),
            KeysScopeFailure failure => KeysWorkspace.FailureScreen(failure, toast: null),
        };
    }
}
