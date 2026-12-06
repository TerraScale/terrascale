using TerraScale.Endpoints;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Files;

public sealed class ListBucketsEndpoint(RequestAuth auth, SystemStore systemStore) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/buckets");
        Alias("/buckets");
        AuthenticateInHandler();
        Tags("Files");
        Produces<BucketListResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedProjectAccess granted => CursorPagination.Parse(HttpContext.Request) switch
            {
                PageRequest page => await ListAsync(granted.Project.Id, page, cancellationToken),
                PageRequestInvalid invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", invalid.Message),
            },
        };
    }

    private async ValueTask<IResult> ListAsync(string projectId, PageRequest page, CancellationToken cancellationToken)
    {
        var res = await systemStore.ListBucketsAsync(projectId, page, cancellationToken);
        return res switch
        {
            BucketPage listed => Results.Json(new BucketListResponse(listed.Items, listed.NextCursor), ServerJson.Options),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }
}
