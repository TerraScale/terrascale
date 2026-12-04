using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Web.WebShared;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Web.Dashboard.Keys;

public sealed class DeleteOAuthClientActionEndpoint(RequestAuth auth, SystemStore systemStore, DocumentEngine engine) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/app/_/oauth-clients/{clientId}");
        AuthenticateInHandler();
        Tags("Web");
        ProducesSse();
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var session = await WebSession.ResolveUserAsync(auth, HttpContext, cancellationToken);
        KeysResponse response = session switch
        {
            AuthenticatedUser user => await ScopeAndDeleteAsync(user, cancellationToken),
            UnauthorizedCaller unauthorized => new KeysLoginRedirect(unauthorized.Reason),
        };
        return KeysWorkspace.ToResult(response);
    }

    private async ValueTask<KeysResponse> ScopeAndDeleteAsync(AuthenticatedUser user, CancellationToken cancellationToken)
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
            allowFallback: false,
            cancellationToken);
        return scope switch
        {
            ProjectInfo project => await DeleteAsync(project, WebSession.RouteValue(HttpContext, "clientId"), cancellationToken),
            UnauthorizedCaller unauthorized => new KeysLoginRedirect(unauthorized.Reason),
            KeysScopeFailure failure => KeysWorkspace.FailureScreen(failure, new KeysToast("error", failure.Message)),
        };
    }

    private async ValueTask<KeysScreen> DeleteAsync(ProjectInfo project, string clientId, CancellationToken cancellationToken)
    {
        var deleted = await OAuthClientStore.DeleteAsync(engine, project.Id, clientId, cancellationToken);
        var toast = deleted switch
        {
            bool => new KeysToast("ok", "OAuth client deleted."),
            OAuthClientNotFound notFound => new KeysToast("error", notFound.Message),
            OAuthClientStorageError error => new KeysToast("error", error.Message),
        };
        return await KeysWorkspace.LoadScreenAsync(
            systemStore,
            engine,
            project,
            KeysReveal.None,
            toast,
            resetKeyForm: false,
            resetOAuthForm: false,
            cancellationToken);
    }
}
