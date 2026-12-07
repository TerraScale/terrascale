using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Files;

internal static class ObjectLookup
{
    internal static async ValueTask<IResult> ResolveAsync(
        FileCatalogStore catalog,
        string projectId,
        string bucketName,
        string key,
        Func<FileBucketRecord, FileObjectRecord, ValueTask<IResult>> found,
        CancellationToken cancellationToken)
    {
        var bucket = await catalog.GetBucketByNameAsync(projectId, bucketName, cancellationToken);
        return bucket switch
        {
            FileBucketRecord rec => await ResolveObjectAsync(catalog, rec, key, found, cancellationToken),
            FileCatalogNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "bucket_not_found", nf.Message),
            FileCatalogStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private static async ValueTask<IResult> ResolveObjectAsync(
        FileCatalogStore catalog,
        FileBucketRecord bucket,
        string key,
        Func<FileBucketRecord, FileObjectRecord, ValueTask<IResult>> found,
        CancellationToken cancellationToken)
    {
        if (key.Length == 0)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_key", "Object key is required.");
        }

        var meta = await catalog.GetObjectAsync(bucket.Id, key, cancellationToken);
        return meta switch
        {
            FileObjectRecord obj => await found(bucket, obj),
            FileCatalogNotFound => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "object_not_found", $"Object '{key}' not found."),
            FileCatalogStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }
}
