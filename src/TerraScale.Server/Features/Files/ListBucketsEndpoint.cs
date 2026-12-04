using TerraScale.Endpoints;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Files;

public sealed class ListBucketsEndpoint(RequestAuth auth, SystemStore systemStore) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/buckets");
        AuthenticateInHandler();
        Tags("Files");
        Produces<BucketListResponse>(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedProjectAccess => await ListAsync(projectId, cancellationToken),
        };
    }

    private async ValueTask<IResult> ListAsync(string projectId, CancellationToken cancellationToken)
    {
        var res = await systemStore.ListBucketsAsync(projectId, cancellationToken);
        return res switch
        {
            IReadOnlyList<BucketInfo> items => Results.Json(new BucketListResponse(items), ServerJsonContext.Default.BucketListResponse),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }
}
