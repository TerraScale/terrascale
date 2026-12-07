using TerraScale.Dashboard.Pages.Files.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Files.ViewModels;

public sealed class FilesViewModel(TimeProvider timeProvider, DashboardOptions options)
{
    public async ValueTask<FilesTabModel> LoadAsync(
        TerraScaleClient sdk,
        string projectId,
        string requestedBucket,
        string prefix,
        string cursor,
        DashboardLiveEvent? trigger,
        DashboardError? actionError,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        var now = timeProvider.GetUtcNow();
        if (projectId.Length == 0)
        {
            return new FilesTabModel(projectId, [], null, actionError, now, trigger);
        }

        var files = sdk.Files(projectId);
        var listed = await PagedListing.BucketsAsync(files, cancellationToken);
        return listed switch
        {
            IReadOnlyList<BucketInfo> buckets => new FilesTabModel(
                projectId,
                buckets,
                await DetailAsync(files, Select(buckets, requestedBucket), prefix, cursor, cancellationToken),
                actionError,
                now,
                trigger),
            ApiFailure failure => new FilesTabModel(projectId, [], null, actionError ?? DashboardErrorMapper.Map(failure), now, trigger),
        };
    }

    public async ValueTask<FilesCommandOutcome> UploadObjectAsync(
        FilesClient files,
        UploadObjectInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(input);
        if (BucketError(input.Bucket) is { } invalidBucket)
        {
            return invalidBucket;
        }

        if (input.File is null)
        {
            return new FilesValidationFailed("Choose a file to upload.");
        }

        var maxBytes = options.MaxUploadBytes;
        if (input.File.Length > maxBytes)
        {
            return new FilesValidationFailed($"Files are limited to {DashboardFormat.Bytes(maxBytes)}; {input.File.FileName} is {DashboardFormat.Bytes(input.File.Length)}.");
        }

        if (FilesRoutes.KeyOf(input.RequestedKey, input.File.FileName) is not { } key)
        {
            return new FilesValidationFailed("Object keys are 1 to 512 characters of path segments without control characters, '\\', '//', '.' or '..'.");
        }

        await using var content = input.File.OpenReadStream();
        var uploaded = await files.UploadAsync(input.Bucket, key, content, FilesRoutes.ContentTypeOf(input.File.ContentType), cancellationToken);
        return uploaded switch
        {
            ObjectInfo stored => new FilesMutated(
                "Uploaded",
                $"{stored.Key} ({DashboardFormat.Bytes(stored.SizeBytes)}, sha256 {StorageText.ShortId(stored.Sha256)}).",
                FilesRoutes.UploadFormId),
            ApiFailure failure => new FilesApiFailed(failure),
        };
    }

    public static async ValueTask<FilesCommandOutcome> CreateBucketAsync(
        FilesClient files,
        string projectId,
        string bucket,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (BucketError(bucket) is { } invalidBucket)
        {
            return invalidBucket;
        }

        var created = await files.CreateBucketAsync(bucket, cancellationToken);
        return created switch
        {
            BucketInfo info => new FilesRedirected(FilesRoutes.SelectUrl(projectId, info.Name)),
            ApiFailure failure => new FilesApiFailed(failure),
        };
    }

    public static async ValueTask<FilesCommandOutcome> DeleteBucketAsync(
        FilesClient files,
        string bucket,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (BucketError(bucket) is { } invalidBucket)
        {
            return invalidBucket;
        }

        var deleted = await files.DeleteBucketAsync(bucket, cancellationToken);
        return deleted switch
        {
            DeletedResponse => new FilesMutated("Bucket deleted", $"{bucket} was removed.", null),
            ApiFailure failure => new FilesApiFailed(failure),
        };
    }

    public static async ValueTask<FilesCommandOutcome> DeleteObjectAsync(
        FilesClient files,
        DeleteObjectInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(input);
        if (BucketError(input.Bucket) is { } invalidBucket)
        {
            return invalidBucket;
        }

        if (input.Key.Length == 0)
        {
            return new FilesValidationFailed("Choose an object to delete.");
        }

        var deleted = await files.DeleteObjectAsync(input.Bucket, input.Key, cancellationToken);
        return deleted switch
        {
            DeletedResponse => new FilesMutated("Object deleted", $"{input.Key} was removed from {input.Bucket}.", null),
            ApiFailure failure => new FilesApiFailed(failure),
        };
    }

    public static FilesValidationFailed? BucketError(string bucket) =>
        SchemaForms.IsName(bucket) ? null : new FilesValidationFailed("Bucket names start with a lowercase letter and use a-z, 0-9 or _.");

    private static string? Select(IReadOnlyList<BucketInfo> buckets, string requested) =>
        buckets.FirstOrDefault(bucket => string.Equals(bucket.Name, requested, StringComparison.Ordinal))?.Name
            ?? (buckets.Count > 0 ? buckets[0].Name : null);

    private static async Task<BucketDetailModel?> DetailAsync(FilesClient files, string? bucket, string prefix, string cursor, CancellationToken cancellationToken)
    {
        if (bucket is null)
        {
            return null;
        }

        var page = new PageOptions(FilesRoutes.ObjectPageSize, cursor.Length > 0 ? cursor : null);
        var listed = await files.ListObjectsAsync(bucket, page, prefix.Length > 0 ? prefix : null, cancellationToken);
        return listed switch
        {
            ItemPage<ObjectInfo> objects => new BucketDetailModel(bucket, prefix, cursor, objects.Items, objects.NextCursor, null),
            ApiFailure failure => new BucketDetailModel(bucket, prefix, cursor, [], null, DashboardErrorMapper.Map(failure)),
        };
    }
}
