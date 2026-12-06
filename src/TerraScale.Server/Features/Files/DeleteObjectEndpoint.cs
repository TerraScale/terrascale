using TerraScale.Endpoints;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;
using TerraScale.Server.Infrastructure.ObjectStorage;

namespace TerraScale.Server.Features.Files;

public sealed class DeleteObjectEndpoint(
    RequestAuth auth,
    SystemStore systemStore,
    TieredBlobStore blobs,
    FileBlobStore local,
    PlatformEventBus events,
    TimeProvider timeProvider) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/projects/{projectId}/buckets/{bucket}/objects/{*key}");
        Alias("/buckets/{bucket}/objects/{*key}");
        AuthenticateInHandler();
        Tags("Files");
        Summary("Delete object");
        Description("Deletes an object by key. Requires the write scope for API keys. API keys may omit /projects/{projectId}; the project is inferred from the key.");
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
            AuthorizedProjectAccess granted => await ResolveAndDeleteAsync(granted.Project.Id, bucketName, key, cancellationToken),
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
        if (key.Length == 0)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_key", "Object key is required.");
        }

        using var gate = await local.AcquireObjectGateAsync(projectId, bucket.Name, key, cancellationToken);
        var del = await systemStore.DeleteObjectMetadataAsync(bucket.Id, key, cancellationToken);
        return del switch
        {
            bool => await RemoveBlobAndRespondAsync(projectId, bucket.Name, key, cancellationToken),
            SystemNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "object_not_found", nf.Message),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private async ValueTask<IResult> RemoveBlobAndRespondAsync(string projectId, string bucketName, string key, CancellationToken cancellationToken)
    {
        var removed = await blobs.DeleteObjectAsync(projectId, bucketName, key, CancellationToken.None);
        events.Publish(new FileDeletedEvent(projectId, bucketName, key, timeProvider.GetUtcNow()));
        return removed switch
        {
            S3Deleted => Results.Json(new DeletedResponse(key), ServerJson.Options),
            S3Error error => RequestAuth.ErrorResult(
                StatusCodes.Status502BadGateway,
                "object_storage_error",
                $"Object metadata was deleted but removing the mirrored blob failed: {error.Code}."),
        };
    }
}
