using System.ComponentModel;
using System.Globalization;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Files;

public sealed record CopyObjectRequest(
    [property: Description("Key of the object to copy.")] string SourceKey,
    [property: Description("Key of the copy, in the bucket of the path.")] string Key,
    [property: Description("Bucket of the object to copy. Default: the bucket of the path.")] string? SourceBucket = null,
    [property: Description("Copy only when the source still has this ETag, else 412.")] string? IfMatch = null,
    [property: Description("* copies only when the target key does not exist yet, else 412.")] string? IfNoneMatch = null,
    [property: Description("Replace the target only when it still has this ETag, else 412.")] string? TargetIfMatch = null);

public sealed class CopyObjectEndpoint(
    RequestAuth auth, FileCatalogStore catalog, FileObjectService files, ReplicatedBlobSync blobSync, ObjectUploader uploader, SecurityConfig security)
    : Endpoint<CopyObjectRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/buckets/{bucket}/copy");
        Alias("/buckets/{bucket}/copy");
        Alias("/tenants/{tenantId}/buckets/{bucket}/copy");
        Alias("/projects/{projectId}/tenants/{tenantId}/buckets/{bucket}/copy");
        AuthenticateInHandler();
        Tags("Files");
        Metadata(FileRouteMetadata.Instance);
        Summary("Copy object");
        Description("Copies an object inside the project on the server, with its content type. ifMatch copies only a source that still has that ETag, ifNoneMatch * never replaces an object, and targetIfMatch replaces only the version you read. Requires the files read and write scopes for API keys.");
        Produces<ObjectInfo>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status402PaymentRequired);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status412PreconditionFailed);
    }

    public override async ValueTask<IResult> HandleAsync(CopyObjectRequest request, CancellationToken cancellationToken)
    {
        var access = await auth.AuthorizeFilesAsync(HttpContext, DatabaseAccess.RouteValue(HttpContext, "projectId"), cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedProjectAccess granted => await FindAsync(granted.Project, request, cancellationToken),
        };
    }

    private async ValueTask<IResult> FindAsync(ProjectInfo project, CopyObjectRequest request, CancellationToken cancellationToken)
    {
        if (ObjectKeys.Validate(request.SourceKey) is InvalidObjectKey badSource) { return InvalidKey(badSource); }
        if (ObjectKeys.Validate(request.Key) is InvalidObjectKey badTarget) { return InvalidKey(badTarget); }
        if (request.IfNoneMatch is not (null or "*")) { return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", "ifNoneMatch accepts only *."); }
        var bucket = DatabaseAccess.RouteValue(HttpContext, "bucket");
        var sourceBucket = string.IsNullOrEmpty(request.SourceBucket) ? bucket : request.SourceBucket;
        if (FileScope.Reserved(sourceBucket.Trim())) { return RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "bucket_not_found", $"Bucket '{sourceBucket}' not found."); }
        return await ObjectLookup.ResolveObjectAsync(
            HttpContext, catalog, project.Id, FileScope.Bucket(HttpContext, sourceBucket), request.SourceKey,
            source => CheckAsync(project, FileScope.Bucket(HttpContext, bucket), request, source, cancellationToken),
            cancellationToken);
    }

    private async ValueTask<IResult> CheckAsync(ProjectInfo project, string bucket, CopyObjectRequest request, FileObjectRecord source, CancellationToken cancellationToken)
    {
        if (request.IfMatch is { } expected && ObjectHttp.FailsWritePrecondition(new ObjectWriteConditions(expected, default, null), source.Sha256, source.UpdatedAt))
        {
            return ObjectUploader.PreconditionFailed(request.SourceKey);
        }

        var conditions = new ObjectWriteConditions(request.TargetIfMatch, request.IfNoneMatch, null);
        return await catalog.GetBucketAndObjectAsync(project.Id, bucket, request.Key, cancellationToken) switch
        {
            CatalogUploadTarget found when ObjectHttp.FailsWritePrecondition(conditions, found.ExistingObject?.Sha256, found.ExistingObject?.UpdatedAt ?? default) =>
                ObjectUploader.PreconditionFailed(request.Key),
            CatalogUploadTarget found => await CopyAsync(new UploadTarget(project, found.Bucket, request.Key, conditions), found.ExistingObject?.SizeBytes ?? 0L, source, cancellationToken),
            FileCatalogNotFound missing => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "bucket_not_found", missing.Message),
            FileCatalogStorageError failure => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", failure.Message),
        };
    }

    private async ValueTask<IResult> CopyAsync(UploadTarget target, long priorBytes, FileObjectRecord source, CancellationToken cancellationToken)
    {
        var opened = await files.OpenReadStreamAsync(source, null, cancellationToken);
        var missingLocally = opened switch
        {
            FileBlobNotFound => true,
            FileDownloadStream => false,
            FileBlobRangeNotSatisfiable => false,
            FileBlobInvalidKey => false,
            FileBlobIoFailure => false,
        };
        if (!missingLocally) { return await StoreOpenedAsync(opened, target, priorBytes, source, cancellationToken); }
        return await blobSync.FetchForReadAsync(source, cancellationToken) switch
        {
            BlobFetched => await StoreOpenedAsync(await files.OpenReadStreamAsync(source, null, cancellationToken), target, priorBytes, source, cancellationToken),
            BlobFetchPending pending => Pending(source.Key, pending.RetryAfterSeconds),
            BlobFetchFailed failed => StorageError(failed.Reason),
        };
    }

    private async ValueTask<IResult> StoreOpenedAsync(
        FileStreamReadOutcome opened, UploadTarget target, long priorBytes, FileObjectRecord source, CancellationToken cancellationToken) =>
        opened switch
        {
            FileDownloadStream download => await StoreAsync(target, priorBytes, source, download, cancellationToken),
            FileBlobNotFound => StorageError($"The bytes of object '{source.Key}' are missing."),
            FileBlobRangeNotSatisfiable => StorageError($"The bytes of object '{source.Key}' are missing."),
            FileBlobInvalidKey invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_key", invalid.Message),
            FileBlobIoFailure failure => StorageError(failure.Message),
        };

    private async ValueTask<IResult> StoreAsync(UploadTarget target, long priorBytes, FileObjectRecord source, FileDownloadStream download, CancellationToken cancellationToken)
    {
        await using (download)
        {
            return await uploader.StoreAsync(
                HttpContext, target, new UploadSource(download.Content, source.ContentType, source.SizeBytes, Math.Max(source.SizeBytes, security.MaxObjectBytes)), priorBytes, cancellationToken);
        }
    }

    private IResult Pending(string key, int retryAfterSeconds)
    {
        HttpContext.Response.Headers.RetryAfter = retryAfterSeconds.ToString(CultureInfo.InvariantCulture);
        return RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "object_storage_unavailable", $"The bytes of object '{key}' are being copied from another region; retry shortly.");
    }

    private static IResult InvalidKey(InvalidObjectKey invalid) => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_key", invalid.Message);

    private static IResult StorageError(string message) => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", message);
}
