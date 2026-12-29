using TerraScale.Endpoints;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Projects.Members;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects;

public sealed class ListApiKeysEndpoint(RequestAuth auth, SystemStore systemStore, PlatformProductAccess products) : Endpoint<PageQuery, IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/keys");
        AuthenticateInHandler();
        Tags("Projects");
        Summary("List API keys");
        Description("Lists a project's API keys (never their secrets) with limit/cursor paging. Requires the user session of the project owner or an admin member; API keys are rejected.");
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiKeyListResponse>(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(PageQuery request, CancellationToken cancellationToken)
    {
        var projectId = HttpContext.Request.RouteValues["projectId"]?.ToString() ?? string.Empty;
        var access = await OwnerSessionAccess.AuthorizeAsync(auth, HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => OwnerSessionAccess.Denied(denied),
            OwnerSessionGranted => await ListAsync(projectId, CursorPagination.Parse(request), cancellationToken),
        };
    }

    private async ValueTask<IResult> ListAsync(string projectId, PageRequestOutcome paging, CancellationToken cancellationToken) =>
        paging switch
        {
            PageRequest page => await ListPageAsync(projectId, page, cancellationToken),
            PageRequestInvalid invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", invalid.Message),
        };

    private async ValueTask<IResult> ListPageAsync(string projectId, PageRequest page, CancellationToken cancellationToken)
    {
        var res = await systemStore.ListApiKeysAsync(projectId, page, cancellationToken);
        return res switch
        {
            ItemPage<ApiKeyInfo> items => Results.Json(new ApiKeyListResponse(await products.ShownAsync(projectId, items.Items, cancellationToken), items.NextCursor), ServerJson.Options),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
    }
}
