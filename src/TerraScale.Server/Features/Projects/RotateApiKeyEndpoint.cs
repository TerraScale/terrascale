using TerraScale.Endpoints;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Projects.Members;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects;

public sealed class RotateApiKeyEndpoint(RequestAuth auth, SystemStore systemStore, AuditStore audit, CredentialAuthors authors) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/keys/{keyId}/rotate");
        AuthenticateInHandler();
        Tags("Projects");
        Summary("Rotate API key");
        Description("Replaces an API key's secret, keeping its scopes, and returns the new secret once. Requires the user session of the project owner or an admin member; API keys are rejected.");
        Produces<CreatedApiKeyResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var projectId = HttpContext.Request.RouteValues["projectId"]?.ToString() ?? string.Empty;
        var keyId = HttpContext.Request.RouteValues["keyId"]?.ToString() ?? string.Empty;
        var access = await OwnerSessionAccess.AuthorizeAsync(auth, HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => OwnerSessionAccess.Denied(denied),
            OwnerSessionGranted granted => await RotateAsync(projectId, keyId, granted.User.UserId, cancellationToken),
        };
    }

    private async ValueTask<IResult> RotateAsync(string projectId, string keyId, string rotatedBy, CancellationToken cancellationToken)
    {
        var author = await authors.OfUserAsync(projectId, rotatedBy, rotatedBy, cancellationToken);
        return author switch
        {
            CredentialAuthor resolved => await RotateKeyAsync(projectId, keyId, resolved, cancellationToken),
            NoCredentialAuthor => await RotateKeyAsync(projectId, keyId, null, cancellationToken),
            CredentialAuthorDenied denied => RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, MemberCredentialOffboarding.RemovalReason, denied.Message),
            SystemStorageError failure => RequestAuth.StorageErrorResult(failure.Message),
        };
    }

    private async ValueTask<IResult> RotateKeyAsync(string projectId, string keyId, CredentialAuthor? rotatedBy, CancellationToken cancellationToken)
    {
        var res = await systemStore.RotateApiKeyAsync(projectId, keyId, rotatedBy, cancellationToken);
        return res switch
        {
            CreatedApiKeyResponse rotated => await audit.RecordedAsync(
                HttpContext,
                Results.Json(rotated, ServerJson.Options),
                projectId,
                AuditActions.ApiKeyRotated,
                AuditTargets.ApiKey,
                rotated.Key.Id,
                AuditStore.Details(("name", rotated.Key.Name), ("prefix", rotated.Key.Prefix))),
            SystemNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "key_not_found", nf.Message),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
    }
}
