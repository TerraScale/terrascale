using Microsoft.AspNetCore.Http.Features;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Files;

internal static class ObjectLookup
{
    internal static ObjectKeyOutcome ValidateKey(HttpContext context, string key) =>
        ObjectKeys.HasDotSegments(context.Features.Get<IHttpRequestFeature>()?.RawTarget)
            ? new InvalidObjectKey("Object key must not contain empty, '.' or '..' path segments.")
            : ObjectKeys.Validate(key);

    internal static ValueTask<IResult> ResolveAsync(
        HttpContext context,
        FileCatalogStore catalog,
        string projectId,
        string bucketName,
        string key,
        Func<FileBucketRecord, FileObjectRecord, ValueTask<IResult>> found,
        CancellationToken cancellationToken) =>
        ResolveObjectAsync(
            context,
            catalog,
            projectId,
            bucketName,
            key,
            obj => found(new FileBucketRecord(obj.BucketId, obj.ProjectId, obj.BucketName, 0, 0, obj.CreatedAt), obj),
            cancellationToken);

    internal static async ValueTask<IResult> ResolveObjectAsync(
        HttpContext context,
        FileCatalogStore catalog,
        string projectId,
        string bucketName,
        string key,
        Func<FileObjectRecord, ValueTask<IResult>> found,
        CancellationToken cancellationToken)
    {
        if (ValidateKey(context, key) is InvalidObjectKey invalid)
        {
            var bucket = await catalog.GetBucketByNameAsync(projectId, bucketName, cancellationToken);
            return bucket switch
            {
                FileBucketRecord => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_key", invalid.Message),
                FileCatalogNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "bucket_not_found", nf.Message),
                FileCatalogStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
            };
        }

        var meta = await catalog.GetObjectByNameAsync(projectId, bucketName, key, cancellationToken);
        return meta switch
        {
            FileObjectRecord obj => await found(obj),
            FileCatalogNotFound => await ResolveMissingObjectAsync(catalog, projectId, bucketName, key, cancellationToken),
            FileCatalogStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private static async ValueTask<IResult> ResolveMissingObjectAsync(
        FileCatalogStore catalog,
        string projectId,
        string bucketName,
        string key,
        CancellationToken cancellationToken)
    {
        var bucket = await catalog.GetBucketByNameAsync(projectId, bucketName, cancellationToken);
        return bucket switch
        {
            FileBucketRecord => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "object_not_found", $"Object '{key}' not found."),
            FileCatalogNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "bucket_not_found", nf.Message),
            FileCatalogStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }
}
