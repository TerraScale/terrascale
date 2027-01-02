using TerraScale.Endpoints;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Files;

public sealed class ListBucketsEndpoint(RequestAuth auth, FileCatalogStore catalog) : Endpoint<PageQuery, IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/buckets");
        Alias("/buckets");
        Alias("/tenants/{tenantId}/buckets");
        Alias("/projects/{projectId}/tenants/{tenantId}/buckets");
        AuthenticateInHandler();
        Tags("Files");
        Metadata(FileRouteMetadata.Instance);
        Summary("List buckets");
        Description("Lists the project's buckets with limit/cursor paging. Requires the read scope for API keys. API keys may omit /projects/{projectId}; the project is inferred from the key.");
        Produces<BucketListResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
    }

    public override async ValueTask<IResult> HandleAsync(PageQuery request, CancellationToken cancellationToken)
    {
        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeFilesAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedProjectAccess granted => await ValidateAndListAsync(granted.Project.Id, request, cancellationToken),
        };
    }

    private async ValueTask<IResult> ValidateAndListAsync(string projectId, PageQuery request, CancellationToken cancellationToken)
    {
        if (request.Limit is < 1 or > CursorPagination.MaxLimit)
        {
            return RequestAuth.ErrorResult(
                StatusCodes.Status400BadRequest,
                "validation_error",
                $"limit must be an integer between 1 and {CursorPagination.MaxLimit}.");
        }

        if (request.Cursor is { Length: > 0 } && (!FileCatalogStore.TryDecodeCursor(request.Cursor, out _, out var isPrefix) || isPrefix))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", "cursor is invalid.");
        }

        var limit = request.Limit ?? CursorPagination.DefaultLimit;
        var res = await catalog.ListBucketsAsync(projectId, limit, request.Cursor, cancellationToken, FileScope.TenantId(HttpContext));
        return res switch
        {
            FileBucketListPage listed => Results.Json(listed.ToBucketListResponse(), ServerJson.Options),
            FileCatalogStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }
}
