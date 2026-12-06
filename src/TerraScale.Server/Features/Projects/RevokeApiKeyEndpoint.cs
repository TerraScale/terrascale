using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects;

public sealed class RevokeApiKeyEndpoint(RequestAuth auth, SystemStore systemStore) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/projects/{projectId}/keys/{keyId}");
        AuthenticateInHandler();
        Tags("Projects");
        Summary("Revoke API key");
        Description("Revokes a project API key immediately. Requires the project owner's user session; API keys are rejected.");
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<DeletedResponse>(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var projectId = HttpContext.Request.RouteValues["projectId"]?.ToString() ?? string.Empty;
        var keyId = HttpContext.Request.RouteValues["keyId"]?.ToString() ?? string.Empty;
        var access = await OwnerSessionAccess.AuthorizeAsync(auth, systemStore, HttpContext, projectId, cancellationToken);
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
            bool => Results.Json(new DeletedResponse(keyId), ServerJson.Options),
            SystemNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "key_not_found", nf.Message),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
    }
}
