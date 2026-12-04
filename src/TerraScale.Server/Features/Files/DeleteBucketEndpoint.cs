using TerraScale.Endpoints;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Files;

public sealed class DeleteBucketEndpoint(RequestAuth auth, SystemStore systemStore, FileBlobStore blobs) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/projects/{projectId}/buckets/{bucket}");
        AuthenticateInHandler();
        Tags("Files");
        Produces<DeletedResponse>(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var bucket = DatabaseAccess.RouteValue(HttpContext, "bucket");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedProjectAccess => await DeleteAsync(projectId, bucket, cancellationToken),
        };
    }

    private async ValueTask<IResult> DeleteAsync(string projectId, string bucket, CancellationToken cancellationToken)
    {
        var res = await systemStore.DeleteBucketAsync(projectId, bucket, cancellationToken);
        return res switch
        {
            bool => DeleteDiskAndRespond(projectId, bucket),
            SystemNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "bucket_not_found", nf.Message),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private IResult DeleteDiskAndRespond(string projectId, string bucket)
    {
        blobs.DeleteBucket(projectId, bucket);
        return Results.Json(new DeletedResponse(bucket), ServerJsonContext.Default.DeletedResponse);
    }
}
