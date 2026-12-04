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
        Produces<DeletedResponse>(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var projectId = HttpContext.Request.RouteValues["projectId"]?.ToString() ?? string.Empty;
        var keyId = HttpContext.Request.RouteValues["keyId"]?.ToString() ?? string.Empty;
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedProjectAccess => await RevokeAsync(projectId, keyId, cancellationToken),
        };
    }

    private async ValueTask<IResult> RevokeAsync(string projectId, string keyId, CancellationToken cancellationToken)
    {
        var res = await systemStore.RevokeApiKeyAsync(projectId, keyId, cancellationToken);
        return res switch
        {
            bool => Results.Json(new DeletedResponse(keyId), ServerJsonContext.Default.DeletedResponse),
            SystemNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "key_not_found", nf.Message),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }
}
