using TerraScale.Dashboard.Pages.Files.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Files.ViewModels;

public sealed class FilesViewModel(TimeProvider timeProvider, DashboardOptions options)
{
    public async ValueTask<FilesTabModel> LoadAsync(
        TerraScaleClient sdk,
        string projectId,
        ProjectInfo? initialProject,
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
            return new FilesTabModel(projectId, [], null, actionError, now, trigger, null, options.MaxUploadBytes, options.PublicUri);
        }

        var files = sdk.Files(projectId);
        var listed = PagedListing.BucketsAsync(files, cancellationToken);
        var usageTask = sdk.Billing.GetProjectUsageAsync(projectId, cancellationToken);
        GetProjectOutcome project = initialProject is null
            ? await sdk.Projects.GetProjectAsync(projectId, cancellationToken)
            : initialProject;
        var (role, error) = project switch
        {
            ProjectInfo info => (info.Role, actionError),
            ApiFailure failure => ((string?)null, actionError ?? DashboardErrorMapper.Map(failure)),
        };
        ProjectUsage? usage = await usageTask switch
        {
            ProjectUsage projectUsage => projectUsage,
            ApiFailure => null,
        };
        return await listed switch
        {
            IReadOnlyList<BucketInfo> buckets => new FilesTabModel(
                projectId,
                buckets,
                await DetailAsync(files, DashboardSelection.RequestedOrFirst(buckets, requestedBucket, static bucket => bucket.Name), prefix, cursor, cancellationToken),
                error,
                now,
                trigger,
                role,
                options.MaxUploadBytes,
                options.PublicUri,
                usage),
            ApiFailure failure => new FilesTabModel(projectId, [], null, actionError ?? DashboardErrorMapper.Map(failure), now, trigger, role, options.MaxUploadBytes, options.PublicUri, usage),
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

        if (!string.Equals(FilesRoutes.PrefixOf(input.Prefix), input.Prefix, StringComparison.Ordinal))
        {
            return new FilesValidationFailed($"The prefix {FilesRoutes.Shown(input.Prefix)} is longer than {FilesRoutes.MaxPrefixLength} characters or contains control characters, so nothing was uploaded. Browse a shorter prefix and upload again.");
        }

        if (FilesRoutes.KeyOf(input.RequestedKey, input.File.FileName, input.Prefix) is not { } key)
        {
            return new FilesValidationFailed(input.RequestedKey.Length == 0 && input.Prefix.Length > 0
                ? $"The prefix {FilesRoutes.Shown(input.Prefix)} plus the file name {FilesRoutes.Shown(input.File.FileName)} does not make a valid object key. {KeyRule} Browse a shorter prefix or type a key."
                : $"That is not a valid object key. {KeyRule}");
        }

        var replace = string.Equals(input.Replace, key, StringComparison.Ordinal);
        await using var content = input.File.OpenReadStream();
        var uploaded = await files.UploadAsync(
            input.Bucket,
            key,
            content,
            new UploadOptions { ContentType = FilesRoutes.ContentTypeOf(input.File.ContentType), CreateOnly = !replace },
            cancellationToken);
        return uploaded switch
        {
            ObjectInfo stored => new FilesMutated(
                replace ? "Replaced" : "Uploaded",
                $"{stored.Key} ({DashboardFormat.Bytes(stored.SizeBytes)}, sha256 {StorageText.ShortId(stored.Sha256)}).{OutsidePrefix(stored.Key, input.Prefix)}",
                ResetUpload: true),
            ApiFailure failure when !replace && IsExisting(failure) => new FilesOverwriteNeeded(input.Bucket, key),
            ApiFailure failure => new FilesApiFailed(failure),
        };
    }

    private const string KeyRule = "Object keys must be 1 to 512 UTF-8 bytes with no blank segments, control characters, '\\', '//', '.' or '..'.";

    private static bool IsExisting(ApiFailure failure) =>
        string.Equals(DashboardErrorMapper.Map(failure).Code, ApiErrorCodes.PreconditionFailed, StringComparison.Ordinal);

    private static string OutsidePrefix(string key, string prefix) =>
        prefix.Length > 0 && !key.StartsWith(prefix, StringComparison.Ordinal)
            ? $" It is outside the prefix '{prefix}' you are browsing, so it is not listed here."
            : string.Empty;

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
        string projectId,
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
            DeletedResponse => new FilesRedirected(DashboardTabs.PageUrl(FilesRoutes.Key, projectId)),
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

        if (!FilesRoutes.IsSafeKey(input.Key))
        {
            return new FilesValidationFailed($"Choose a valid object to delete. {KeyRule}");
        }

        var deleted = await files.DeleteObjectAsync(input.Bucket, input.Key, cancellationToken);
        return deleted switch
        {
            DeletedResponse => new FilesMutated("File deleted", $"{input.Key} was removed from {input.Bucket}."),
            ApiFailure failure => new FilesApiFailed(failure),
        };
    }

    public static FilesValidationFailed? BucketError(string bucket) =>
        SchemaForms.IsName(bucket) ? null : new FilesValidationFailed("Bucket names start with a lowercase letter and use a-z, 0-9 or _.");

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
