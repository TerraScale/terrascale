using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class DeleteOAuthClientEndpoint(RequestAuth auth, AuthStore authStore) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/projects/{projectId}/oauth/clients/{clientId}");
        AuthenticateInHandler();
        Tags("OAuth");
        Produces<DeletedResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var projectId = AuthHttp.RouteValue(HttpContext, "projectId");
        var clientId = AuthHttp.RouteValue(HttpContext, "clientId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedProjectAccess => await DeleteAsync(projectId, clientId, cancellationToken),
        };
    }

    private async ValueTask<IResult> DeleteAsync(string projectId, string clientId, CancellationToken cancellationToken)
    {
        var deleted = await authStore.DeleteOAuthClientAsync(projectId, clientId, cancellationToken);
        return deleted switch
        {
            OAuthClientDeleted removed => Results.Json(new DeletedResponse(removed.ClientId), AuthJsonContext.Default.DeletedResponse),
            OAuthClientNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "oauth_client_not_found", $"OAuth client '{nf.ClientId}' not found."),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }
}
