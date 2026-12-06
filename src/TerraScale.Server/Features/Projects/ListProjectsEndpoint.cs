using System.Diagnostics;
using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects;

public sealed class ListProjectsEndpoint(RequestAuth auth, SystemStore systemStore) : Endpoint<PageQuery, IResult>
{
    public override void Configure()
    {
        Get("/projects");
        AuthenticateInHandler();
        Tags("Projects");
        Summary("List projects");
        Description("Lists the signed-in user's projects with limit/cursor paging; an API key sees only its own project.");
        Produces<ProjectListResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
    }

    public override async ValueTask<IResult> HandleAsync(PageQuery request, CancellationToken cancellationToken)
    {
        var caller = await auth.ResolveCallerAsync(HttpContext, cancellationToken);
        return caller switch
        {
            AuthenticatedUser user => await ListForOwnerAsync(user.UserId, CursorPagination.Parse(request), cancellationToken),
            AuthenticatedApiKey key when !key.Scopes.HasFlag(ApiKeyScopes.Read) => RequestAuth.ErrorResult(
                StatusCodes.Status403Forbidden,
                "insufficient_scope",
                $"This API key lacks the '{ApiKeyScopePolicy.Describe(ApiKeyScopes.Read)}' scope required for this operation."),
            AuthenticatedApiKey key => await SingleProjectForKeyAsync(key.ProjectId, cancellationToken),
            UnauthorizedCaller u => RequestAuth.ErrorResult(StatusCodes.Status401Unauthorized, "unauthorized", u.Reason),
        };
    }

    private async ValueTask<IResult> ListForOwnerAsync(string ownerId, PageRequestOutcome paging, CancellationToken cancellationToken) =>
        paging switch
        {
            PageRequest page => await ListPageAsync(ownerId, page, cancellationToken),
            PageRequestInvalid invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", invalid.Message),
        };

    private async ValueTask<IResult> ListPageAsync(string ownerId, PageRequest page, CancellationToken cancellationToken)
    {
        var res = await systemStore.ListProjectsAsync(ownerId, page, cancellationToken);
        return res switch
        {
            ItemPage<ProjectInfo> items => Results.Json(new ProjectListResponse(items.Items, items.NextCursor), ServerJson.Options),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
    }

    private async ValueTask<IResult> SingleProjectForKeyAsync(string projectId, CancellationToken cancellationToken)
    {
        var res = await systemStore.GetProjectAsync(projectId, cancellationToken);
        return res switch
        {
            ProjectInfo p => Results.Json(new ProjectListResponse([p]), ServerJson.Options),
            SystemNotFound => Results.Json(new ProjectListResponse([]), ServerJson.Options),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
    }
}
