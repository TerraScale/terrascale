using TerraScale.Endpoints;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Files;

public sealed class ListObjectsEndpoint(RequestAuth auth, SystemStore systemStore) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/buckets/{bucket}/objects");
        AuthenticateInHandler();
        Tags("Files");
        Produces<ObjectListResponse>(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var bucketName = DatabaseAccess.RouteValue(HttpContext, "bucket");
        var prefix = HttpContext.Request.Query["prefix"].ToString();
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedProjectAccess => await ResolveAndListAsync(projectId, bucketName, prefix, cancellationToken),
        };
    }

    private async ValueTask<IResult> ResolveAndListAsync(string projectId, string bucketName, string prefix, CancellationToken cancellationToken)
    {
        var bucket = await systemStore.GetBucketByNameAsync(projectId, bucketName, cancellationToken);
        return bucket switch
        {
            BucketInfo info => await ListAsync(info.Id, prefix, cancellationToken),
            SystemNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "bucket_not_found", nf.Message),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private async ValueTask<IResult> ListAsync(string bucketId, string prefix, CancellationToken cancellationToken)
    {
        var res = await systemStore.ListObjectsAsync(bucketId, prefix.Length > 0 ? prefix : null, cancellationToken);
        return res switch
        {
            IReadOnlyList<ObjectInfo> items => Results.Json(new ObjectListResponse(items), ServerJsonContext.Default.ObjectListResponse),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }
}
