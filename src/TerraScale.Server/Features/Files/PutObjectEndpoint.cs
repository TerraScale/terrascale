using TerraScale.Endpoints;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Files;

public sealed class PutObjectEndpoint(RequestAuth auth, SystemStore systemStore, FileBlobStore blobs) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Put("/projects/{projectId}/buckets/{bucket}/objects/{*key}");
        AuthenticateInHandler();
        Tags("Files");
        Produces<ObjectInfo>(StatusCodes.Status200OK);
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
            AuthorizedProjectAccess => await ResolveAndWriteAsync(projectId, bucketName, key, cancellationToken),
        };
    }

    private async ValueTask<IResult> ResolveAndWriteAsync(string projectId, string bucketName, string key, CancellationToken cancellationToken)
    {
        var bucket = await systemStore.GetBucketByNameAsync(projectId, bucketName, cancellationToken);
        return bucket switch
        {
            BucketInfo info => await WriteAsync(projectId, info, key, cancellationToken),
            SystemNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "bucket_not_found", nf.Message),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private async ValueTask<IResult> WriteAsync(string projectId, BucketInfo bucket, string key, CancellationToken cancellationToken)
    {
        var contentType = HttpContext.Request.ContentType is { Length: > 0 } ct ? ct : "application/octet-stream";
        var written = await blobs.WriteAsync(projectId, bucket.Name, key, HttpContext.Request.Body, cancellationToken);
        return written switch
        {
            BlobWritten ok => await RecordMetaAsync(bucket.Id, ok, contentType, cancellationToken),
            BlobInvalidKey invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_key", invalid.Message),
            BlobIoFailure io => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", io.Message),
        };
    }

    private async ValueTask<IResult> RecordMetaAsync(string bucketId, BlobWritten ok, string contentType, CancellationToken cancellationToken)
    {
        var recorded = await systemStore.UpsertObjectMetadataAsync(bucketId, ok.Key, contentType, ok.SizeBytes, ok.Sha256, cancellationToken);
        return recorded switch
        {
            ObjectInfo info => Results.Json(info, ServerJsonContext.Default.ObjectInfo),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }
}
