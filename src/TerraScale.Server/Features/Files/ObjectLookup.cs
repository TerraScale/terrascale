using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Files;

internal static class ObjectLookup
{
    internal static async ValueTask<IResult> ResolveAsync(
        SystemStore systemStore,
        string projectId,
        string bucketName,
        string key,
        Func<BucketInfo, ObjectInfo, ValueTask<IResult>> found,
        CancellationToken cancellationToken)
    {
        var bucket = await systemStore.GetBucketByNameAsync(projectId, bucketName, cancellationToken);
        return bucket switch
        {
            BucketInfo info => await ResolveObjectAsync(systemStore, info, key, found, cancellationToken),
            SystemNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "bucket_not_found", nf.Message),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private static async ValueTask<IResult> ResolveObjectAsync(
        SystemStore systemStore,
        BucketInfo bucket,
        string key,
        Func<BucketInfo, ObjectInfo, ValueTask<IResult>> found,
        CancellationToken cancellationToken)
    {
        if (key.Length == 0)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_key", "Object key is required.");
        }

        var meta = await systemStore.GetObjectMetadataAsync(bucket.Id, key, cancellationToken);
        return meta switch
        {
            ObjectInfo info => await found(bucket, info),
            SystemNotFound => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "object_not_found", $"Object '{key}' not found."),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }
}
