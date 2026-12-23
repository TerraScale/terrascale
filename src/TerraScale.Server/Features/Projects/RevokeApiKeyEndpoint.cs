using TerraScale.Endpoints;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Projects.Members;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects;

public sealed class RevokeApiKeyEndpoint(RequestAuth auth, SystemStore systemStore, AuditStore audit) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/projects/{projectId}/keys/{keyId}");
        AuthenticateInHandler();
        Tags("Projects");
        Summary("Revoke API key");
        Description("Revokes a project API key immediately. Requires the user session of the project owner or an admin member; API keys are rejected.");
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<DeletedResponse>(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var projectId = HttpContext.Request.RouteValues["projectId"]?.ToString() ?? string.Empty;
        var keyId = HttpContext.Request.RouteValues["keyId"]?.ToString() ?? string.Empty;
        var access = await OwnerSessionAccess.AuthorizeAsync(auth, HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => OwnerSessionAccess.Denied(denied),
            OwnerSessionGranted => await RevokeAsync(projectId, keyId, cancellationToken),
        };
    }

    private async ValueTask<IResult> RevokeAsync(string projectId, string keyId, CancellationToken cancellationToken)
    {
        var res = await systemStore.RevokeApiKeyAsync(projectId, keyId, cancellationToken);
        return res switch
        {
            ApiKeyRevoked revoked => await audit.RecordedAsync(
                HttpContext,
                Results.Json(new DeletedResponse(keyId), ServerJson.Options),
                projectId,
                AuditActions.ApiKeyRevoked,
                AuditTargets.ApiKey,
                keyId,
                AuditStore.Details(("name", revoked.Name), ("prefix", revoked.Prefix))),
            SystemNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "key_not_found", nf.Message),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
    }
}
