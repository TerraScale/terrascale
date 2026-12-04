using TerraScale.Endpoints;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Files;

public sealed class DeleteObjectEndpoint(
    RequestAuth auth,
    SystemStore systemStore,
    FileBlobStore blobs,
    PlatformEventBus events,
    TimeProvider timeProvider) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/projects/{projectId}/buckets/{bucket}/objects/{*key}");
        AuthenticateInHandler();
        Tags("Files");
        Produces<DeletedResponse>(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var bucketName = DatabaseAccess.RouteValue(HttpContext, "bucket");
        var key = DatabaseAccess.RouteValue(HttpContext, "key");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedProjectAccess => await ResolveAndDeleteAsync(projectId, bucketName, key, cancellationToken),
        };
    }

    private async ValueTask<IResult> ResolveAndDeleteAsync(string projectId, string bucketName, string key, CancellationToken cancellationToken)
    {
        var bucket = await systemStore.GetBucketByNameAsync(projectId, bucketName, cancellationToken);
        return bucket switch
        {
            BucketInfo info => await DeleteAsync(projectId, info, key, cancellationToken),
            SystemNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "bucket_not_found", nf.Message),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private async ValueTask<IResult> DeleteAsync(string projectId, BucketInfo bucket, string key, CancellationToken cancellationToken)
    {
        var del = await systemStore.DeleteObjectMetadataAsync(bucket.Id, key, cancellationToken);
        return del switch
        {
            bool => RemoveDiskAndRespond(projectId, bucket.Name, key),
            SystemNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "object_not_found", nf.Message),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private IResult RemoveDiskAndRespond(string projectId, string bucketName, string key)
    {
        blobs.DeleteObject(projectId, bucketName, key);
        events.Publish(new FileDeletedEvent(projectId, bucketName, key, timeProvider.GetUtcNow()));
        return Results.Json(new DeletedResponse(key), ServerJson.Options);
    }
}
