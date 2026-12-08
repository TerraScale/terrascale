using TerraScale.Endpoints;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Projects.Members;
using TerraScale.Server.Features.Projects;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class RotateOAuthClientSecretEndpoint(RequestAuth auth, AuthStore authStore, AuditStore audit, CredentialAuthors authors) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/oauth/clients/{clientId}/rotate-secret");
        AuthenticateInHandler();
        Tags("OAuth");
        Summary("Rotate OAuth client secret");
        Description("Issues a new client secret for a project's OAuth client and returns it once. Requires the user session of the project owner or an admin member; API keys are rejected.");
        Produces<CreatedOAuthClientResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        var projectId = AuthHttp.RouteValue(HttpContext, "projectId");
        var clientId = AuthHttp.RouteValue(HttpContext, "clientId");
        var access = await OwnerSessionAccess.AuthorizeAsync(auth, HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            OwnerSessionGranted granted => await RotateAsync(projectId, clientId, granted.User.UserId, cancellationToken),
        };
    }

    private async ValueTask<IResult> RotateAsync(string projectId, string clientId, string rotatedBy, CancellationToken cancellationToken)
    {
        var author = await authors.OfUserAsync(projectId, rotatedBy, rotatedBy, cancellationToken);
        return author switch
        {
            CredentialAuthor resolved => await RotateClientSecretAsync(projectId, clientId, resolved, cancellationToken),
            NoCredentialAuthor => await RotateClientSecretAsync(projectId, clientId, null, cancellationToken),
            CredentialAuthorDenied denied => RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, MemberCredentialOffboarding.RemovalReason, denied.Message),
            SystemStorageError failure => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", failure.Message),
        };
    }

    private async ValueTask<IResult> RotateClientSecretAsync(string projectId, string clientId, CredentialAuthor? rotatedBy, CancellationToken cancellationToken)
    {
        var rotated = await authStore.RotateOAuthClientSecretAsync(projectId, clientId, rotatedBy, cancellationToken);
        return rotated switch
        {
            CreatedOAuthClientResponse response => await audit.RecordedAsync(
                HttpContext,
                Results.Json(response, ServerJson.Options),
                projectId,
                AuditActions.OAuthClientSecretRotated,
                AuditTargets.OAuthClient,
                response.Client.ClientId,
                AuditStore.Details(("name", response.Client.Name))),
            OAuthClientNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "oauth_client_not_found", $"OAuth client '{nf.ClientId}' not found."),
            OAuthClientIsPublic pub => RequestAuth.ErrorResult(
                StatusCodes.Status400BadRequest,
                "public_client",
                $"OAuth client '{pub.ClientId}' is public and has no secret to rotate."),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }
}
