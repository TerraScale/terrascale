using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Files.Models;

public sealed record BucketDetailModel(string Name, string Prefix, IReadOnlyList<ObjectInfo> Objects, DashboardError? Error)
{
    public long TotalBytes => Objects.Sum(static item => item.SizeBytes);
}

public sealed record FilesTabModel(
    string ProjectId,
    IReadOnlyList<BucketInfo> Buckets,
    BucketDetailModel? Detail,
    DashboardError? Error,
    DateTimeOffset RenderedAt,
    DashboardLiveEvent? LastEvent)
{
    public string ActionUrl(string action) => DashboardTabs.ActionUrl(FilesRoutes.Key, action, ProjectId);

    public string SelectUrl(string bucket) => FilesRoutes.SelectUrl(ProjectId, bucket);

    public string FragmentUrl(string bucket) => FilesRoutes.FragmentUrl(ProjectId, bucket);

    public string Busy(string action, params ReadOnlySpan<string?> keys) =>
        DashboardBusy.Signal([FilesRoutes.Key, ProjectId, action, .. keys]);

    public string DownloadUrl(string bucket, string key) => FilesRoutes.DownloadUrl(ProjectId, bucket, key);

    public bool IsSelected(BucketInfo bucket) => string.Equals(bucket?.Name, Detail?.Name, StringComparison.Ordinal);
}
