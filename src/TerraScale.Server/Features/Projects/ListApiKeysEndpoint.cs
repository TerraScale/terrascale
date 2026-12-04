using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects;

public sealed class ListApiKeysEndpoint(RequestAuth auth, SystemStore systemStore) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/keys");
        AuthenticateInHandler();
        Tags("Projects");
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiKeyListResponse>(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var projectId = HttpContext.Request.RouteValues["projectId"]?.ToString() ?? string.Empty;
        var access = await OwnerSessionAccess.AuthorizeAsync(auth, systemStore, HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            OwnerSessionGranted => await ListAsync(projectId, cancellationToken),
        };
    }

    private async ValueTask<IResult> ListAsync(string projectId, CancellationToken cancellationToken)
    {
        var res = await systemStore.ListApiKeysAsync(projectId, cancellationToken);
        return res switch
        {
            IReadOnlyList<ApiKeyInfo> items => Results.Json(new ApiKeyListResponse(items), ServerJson.Options),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }
}
