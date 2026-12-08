using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Files;

internal static class ObjectLookup
{
    internal static ValueTask<IResult> ResolveAsync(
        FileCatalogStore catalog,
        string projectId,
        string bucketName,
        string key,
        Func<FileBucketRecord, FileObjectRecord, ValueTask<IResult>> found,
        CancellationToken cancellationToken) =>
        ResolveObjectAsync(
            catalog,
            projectId,
            bucketName,
            key,
            obj => found(new FileBucketRecord(obj.BucketId, obj.ProjectId, obj.BucketName, 0, 0, obj.CreatedAt), obj),
            cancellationToken);

    internal static async ValueTask<IResult> ResolveObjectAsync(
        FileCatalogStore catalog,
        string projectId,
        string bucketName,
        string key,
        Func<FileObjectRecord, ValueTask<IResult>> found,
        CancellationToken cancellationToken)
    {
        if (key.Length == 0)
        {
            var emptyBucket = await catalog.GetBucketByNameAsync(projectId, bucketName, cancellationToken);
            return emptyBucket switch
            {
                FileBucketRecord => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_key", "Object key is required."),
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
