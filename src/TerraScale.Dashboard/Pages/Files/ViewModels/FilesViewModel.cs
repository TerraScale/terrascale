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
        var listedTask = PagedListing.BucketsAsync(files, cancellationToken);
        var usageTask = sdk.Billing.GetProjectUsageAsync(projectId, cancellationToken);
        var projectTask = initialProject is null ? sdk.Projects.GetProjectAsync(projectId, cancellationToken) : null;
        var speculativeDetailTask = requestedBucket.Length > 0
            ? DetailAsync(files, requestedBucket, prefix, cursor, cancellationToken)
            : null;
        await Task.WhenAll(new Task?[] { listedTask, usageTask, projectTask, speculativeDetailTask }.OfType<Task>());
        GetProjectOutcome project = initialProject is not null ? initialProject : await projectTask!;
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
        return await listedTask switch
        {
            IReadOnlyList<BucketInfo> buckets => await WithDetailAsync(
                files,
                projectId,
                buckets,
                requestedBucket,
                speculativeDetailTask,
                prefix,
                cursor,
                error,
                now,
                trigger,
                role,
                usage,
                cancellationToken),
            ApiFailure failure => new FilesTabModel(projectId, [], null, actionError ?? DashboardErrorMapper.Map(failure), now, trigger, role, options.MaxUploadBytes, options.PublicUri, usage),
        };
    }

    private async ValueTask<FilesTabModel> WithDetailAsync(
        FilesClient files,
        string projectId,
        IReadOnlyList<BucketInfo> buckets,
        string requestedBucket,
        Task<BucketDetailModel?>? speculativeDetailTask,
        string prefix,
        string cursor,
        DashboardError? error,
        DateTimeOffset now,
        DashboardLiveEvent? trigger,
        string? role,
        ProjectUsage? usage,
        CancellationToken cancellationToken)
    {
        var chosen = DashboardSelection.RequestedOrFirst(buckets, requestedBucket, static bucket => bucket.Name);
        var detail = speculativeDetailTask is not null && string.Equals(chosen, requestedBucket, StringComparison.Ordinal)
            ? await speculativeDetailTask
            : await DetailAsync(files, chosen, prefix, cursor, cancellationToken);
        return new FilesTabModel(projectId, buckets, detail, error, now, trigger, role, options.MaxUploadBytes, options.PublicUri, usage);
    }

    public async ValueTask<FilesCommandOutcome> UploadObjectAsync(
        FilesClient files,
        UploadObjectInput input,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(input);
        if (input.File is null)
        {
            return new FilesValidationFailed("Choose a file to upload.");
        }

        var maxBytes = options.MaxUploadBytes;
        if (input.File.Length > maxBytes)
        {
            return new FilesValidationFailed($"{input.File.FileName} is {DashboardFormat.Count(input.File.Length)} bytes. The upload limit is {DashboardFormat.Count(maxBytes)} bytes.");
        }

        if (!FilesRoutes.IsValidPrefix(input.Prefix))
        {
            return new FilesValidationFailed($"Nothing was uploaded. {PrefixRule}");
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
        var note = uploaded is ObjectInfo uploadedInfo
            ? await UploadNoteAsync(files, input, uploadedInfo, cancellationToken)
            : string.Empty;
        return uploaded switch
        {
            ObjectInfo stored => new FilesMutated(
                replace ? "Replaced" : "Uploaded",
                $"{stored.Key} ({DashboardFormat.Bytes(stored.SizeBytes)}, sha256 {StorageText.ShortId(stored.Sha256)}).{note}",
                ResetUpload: true),
            ApiFailure failure when !replace && IsExisting(failure) => new FilesOverwriteNeeded(input.Bucket, key),
            ApiFailure failure => new FilesApiFailed(failure),
        };
    }

    private const string PrefixRule = "Use a path prefix of up to 512 UTF-8 bytes with no control characters.";
    private const string KeyRule = "Object keys must be 1 to 512 UTF-8 bytes with no blank segments, control characters, '\\', '//', '.' or '..'.";

    private static bool IsExisting(ApiFailure failure) =>
        string.Equals(DashboardErrorMapper.Map(failure).Code, ApiErrorCodes.PreconditionFailed, StringComparison.Ordinal);

    private static string OutsidePrefix(string key, string prefix) =>
        prefix.Length > 0 && !key.StartsWith(prefix, StringComparison.Ordinal)
            ? $" It is outside the prefix '{prefix}' you are browsing, so it is not listed here."
            : string.Empty;

    private static async Task<string> UploadNoteAsync(FilesClient files, UploadObjectInput input, ObjectInfo stored, CancellationToken cancellationToken)
    {
        var outside = OutsidePrefix(stored.Key, input.Prefix);
        if (outside.Length > 0)
        {
            return outside;
        }

        var cursor = FilesRoutes.SanitizeCursor(input.Cursor);
        var page = new PageOptions(FilesRoutes.ObjectPageSize, cursor.Length > 0 ? cursor : null);
        var listed = await files.ListObjectsAsync(input.Bucket, page, input.Prefix.Length > 0 ? input.Prefix : null, cancellationToken);
        return listed switch
        {
            ItemPage<ObjectInfo> objects => objects.Items.Any(item => string.Equals(item.Key, stored.Key, StringComparison.Ordinal))
                ? string.Empty
                : " It is not on the page currently shown.",
            ApiFailure => string.Empty,
        };
    }

    public static async ValueTask<FilesCommandOutcome> CreateBucketAsync(
        FilesClient files,
        string projectId,
        string bucket,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(files);
        var created = await files.CreateBucketAsync(bucket, cancellationToken);
        return created switch
        {
            BucketInfo info => new FilesRedirected(FilesRoutes.SelectUrl(projectId, info.Name)),
            ApiFailure failure when WorkspaceResponses.IsConflict(failure) => new FilesValidationFailed($"Bucket '{bucket}' already exists. Choose another name."),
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

    private static async Task<BucketDetailModel?> DetailAsync(FilesClient files, string? bucket, string prefix, string cursor, CancellationToken cancellationToken)
    {
        if (bucket is null)
        {
            return null;
        }

        if (!FilesRoutes.IsValidPrefix(prefix))
        {
            var error = new DashboardError("Invalid path prefix", PrefixRule, StatusCodes.Status400BadRequest, DashboardTones.Warn, ApiErrorCodes.ValidationError);
            return new BucketDetailModel(bucket, prefix, string.Empty, [], null, error);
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
