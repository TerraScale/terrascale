using TerraScale.Endpoints;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Projects.Members;
using TerraScale.Server.Features.Projects;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class DeleteOAuthClientEndpoint(RequestAuth auth, AuthStore authStore, AuditStore audit) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/projects/{projectId}/oauth/clients/{clientId}");
        AuthenticateInHandler();
        Tags("OAuth");
        Summary("Delete OAuth client");
        Description("Deletes a project's OAuth client; its tokens stop working. Requires the user session of the project owner or an admin member; API keys are rejected.");
        Produces<DeletedResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var projectId = AuthHttp.RouteValue(HttpContext, "projectId");
        var clientId = AuthHttp.RouteValue(HttpContext, "clientId");
        var access = await OwnerSessionAccess.AuthorizeAsync(auth, HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            OwnerSessionGranted => await DeleteAsync(projectId, clientId, cancellationToken),
        };
    }

    private async ValueTask<IResult> DeleteAsync(string projectId, string clientId, CancellationToken cancellationToken)
    {
        var deleted = await authStore.DeleteOAuthClientAsync(projectId, clientId, cancellationToken);
        return deleted switch
        {
            OAuthClientDeleted removed => await audit.RecordedAsync(
                HttpContext,
                Results.Json(new DeletedResponse(removed.ClientId), ServerJson.Options),
                projectId,
                AuditActions.OAuthClientDeleted,
                AuditTargets.OAuthClient,
                removed.ClientId,
                AuditStore.Details(("name", removed.Name))),
            OAuthClientNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "oauth_client_not_found", $"OAuth client '{nf.ClientId}' not found."),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }
}
