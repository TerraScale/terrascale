using TerraScale.Endpoints;
using TerraScale.Server.Features.Projects;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class ListOAuthClientsEndpoint(RequestAuth auth, SystemStore systemStore, AuthStore authStore) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/oauth/clients");
        AuthenticateInHandler();
        Tags("OAuth");
        Produces<OAuthClientListResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var projectId = AuthHttp.RouteValue(HttpContext, "projectId");
        var access = await OwnerSessionAccess.AuthorizeAsync(auth, systemStore, HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            OwnerSessionGranted => await ListAsync(projectId, cancellationToken),
        };
    }

    private async ValueTask<IResult> ListAsync(string projectId, CancellationToken cancellationToken)
    {
        var listed = await authStore.ListOAuthClientsAsync(projectId, cancellationToken);
        return listed switch
        {
            IReadOnlyList<OAuthClientInfo> items =>
                Results.Json(new OAuthClientListResponse(items), ServerJson.Options),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }
}
