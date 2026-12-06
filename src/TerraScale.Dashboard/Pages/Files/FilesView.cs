using TerraScale.Dashboard.Pages.Projects;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Files;

public sealed record BucketDetail(string Name, string Prefix, IReadOnlyList<ObjectInfo> Objects, DashboardError? Error)
{
    public long TotalBytes => Objects.Sum(static o => o.SizeBytes);
}

public sealed record FilesModel(
    string ProjectId,
    IReadOnlyList<BucketInfo> Buckets,
    BucketDetail? Detail,
    DashboardError? Error,
    DateTimeOffset RenderedAt,
    DashboardLiveEvent? LastEvent)
{
    public string ActionUrl(string action) => DashboardTabs.ActionUrl(FilesView.Key, action, ProjectId);

    public string SelectUrl(string bucket) => FilesView.SelectUrl(ProjectId, bucket);

    public string FragmentUrl(string bucket) => FilesView.FragmentUrl(ProjectId, bucket);

    public string Busy(string action, params ReadOnlySpan<string?> keys) =>
        DashboardBusy.Signal([FilesView.Key, ProjectId, action, .. keys]);

    public string DownloadUrl(string bucket, string key) =>
        $"/projects/{Uri.EscapeDataString(ProjectId)}/buckets/{Uri.EscapeDataString(bucket)}/objects/{WorkspaceExpressions.PathSegments(key)}";
}

public static class FilesView
{
    public const string Key = "files";
    public const string BucketField = "bucket";
    public const string PrefixField = "prefix";
    public const string UploadFormId = "files-upload";
    public const int MaxPrefixLength = 512;

    public static string PrefixOf(Projects.WorkspaceView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        var prefix = view[PrefixField];
        return prefix.Length > MaxPrefixLength || prefix.Any(char.IsControl) ? string.Empty : prefix;
    }

    public static string SelectUrl(string projectId, string bucket) =>
        WorkspaceExpressions.WithQuery(DashboardTabs.PageUrl(Key, projectId), (BucketField, bucket));

    public static string FragmentUrl(string projectId, string bucket) =>
        WorkspaceExpressions.WithQuery(DashboardTabs.FragmentUrl(Key, projectId), (BucketField, bucket));

    public static async ValueTask RenderAsync(
        DatastarWriter writer,
        DashboardTabScope scope,
        string requestedBucket,
        string prefix,
        DateTimeOffset now,
        DashboardLiveEvent? trigger,
        DashboardError? actionError,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var model = await LoadAsync(scope, requestedBucket, prefix, now, trigger, actionError, cancellationToken);
        await DashboardResponses.PatchTabAsync<FilesTab>(
            writer,
            DashboardResponses.Parameters((nameof(FilesTab.Model), model)),
            cancellationToken);
    }

    public static WorkspaceRender For(DashboardTabScope scope, string bucket, string prefix, TimeProvider timeProvider) =>
        (writer, error, cancellationToken) => RenderAsync(writer, scope, bucket, prefix, timeProvider.GetUtcNow(), null, error, cancellationToken);

    private static async ValueTask<FilesModel> LoadAsync(
        DashboardTabScope scope,
        string requested,
        string prefix,
        DateTimeOffset now,
        DashboardLiveEvent? trigger,
        DashboardError? actionError,
        CancellationToken cancellationToken)
    {
        var projectId = scope.RequireProjectId;
        if (projectId.Length == 0)
        {
            return new FilesModel(projectId, [], null, actionError, now, trigger);
        }

        var files = scope.Client.Files(projectId);
        var listed = await files.ListBucketsAsync(cancellationToken);
        return listed switch
        {
            IReadOnlyList<BucketInfo> buckets => new FilesModel(
                projectId,
                buckets,
                await DetailAsync(files, Select(buckets, requested), prefix, cancellationToken),
                actionError,
                now,
                trigger),
            ApiFailure failure => new FilesModel(projectId, [], null, actionError ?? DashboardErrorMapper.Map(failure), now, trigger),
        };
    }

    private static string? Select(IReadOnlyList<BucketInfo> buckets, string requested) =>
        buckets.FirstOrDefault(b => string.Equals(b.Name, requested, StringComparison.Ordinal))?.Name
            ?? (buckets.Count > 0 ? buckets[0].Name : null);

    private static async Task<BucketDetail?> DetailAsync(FilesClient files, string? bucket, string prefix, CancellationToken cancellationToken)
    {
        if (bucket is null)
        {
            return null;
        }

        var listed = await files.ListObjectsAsync(bucket, prefix.Length > 0 ? prefix : null, cancellationToken);
        return listed switch
        {
            IReadOnlyList<ObjectInfo> objects => new BucketDetail(bucket, prefix, [.. objects.OrderByDescending(static o => o.UpdatedAt)], null),
            ApiFailure failure => new BucketDetail(bucket, prefix, [], DashboardErrorMapper.Map(failure)),
        };
    }
}
