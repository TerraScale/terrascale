using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Files.Models;

public sealed record BucketDetailModel(
    string Name,
    string Prefix,
    string Cursor,
    IReadOnlyList<ObjectInfo> Objects,
    string? NextCursor,
    DashboardError? Error)
{
    public long PageBytes => Objects.Sum(static item => item.SizeBytes);

    public bool IsFirstPage => Cursor.Length == 0;

    public bool HasMore => NextCursor is { Length: > 0 };

    public bool IsComplete => IsFirstPage && !HasMore;

    public string PageSummary =>
        $"{DashboardFormat.Count(Objects.Count)} {(Objects.Count == 1 ? "file" : "files")}{(IsComplete ? "" : " on this page")} · {DashboardFormat.Bytes(PageBytes)}";
}

public sealed record FilesTabModel(
    string ProjectId,
    IReadOnlyList<BucketInfo> Buckets,
    BucketDetailModel? Detail,
    DashboardError? Error,
    DateTimeOffset RenderedAt,
    DashboardLiveEvent? LastEvent,
    string? Role = null,
    long MaxUploadBytes = 0,
    Uri? PublicUri = null,
    ProjectUsage? Usage = null)
{
    public bool CanWrite => Role is ProjectRoles.Owner or ProjectRoles.Admin or ProjectRoles.Member;

    public string ActionUrl(string action) => DashboardTabs.ActionUrl(FilesRoutes.Key, action, ProjectId);

    public string SelectUrl(string bucket) => FilesRoutes.SelectUrl(ProjectId, bucket);

    public string FragmentUrl(string bucket) => FilesRoutes.FragmentUrl(ProjectId, bucket);

    public string PrefixUrl(string bucket, string prefix) => FilesRoutes.PrefixUrl(ProjectId, bucket, prefix);

    public string PrefixFragmentUrl(string bucket, string prefix) => FilesRoutes.PrefixFragmentUrl(ProjectId, bucket, prefix);

    public string Busy(string action, params ReadOnlySpan<string?> keys) =>
        DashboardBusy.Signal([FilesRoutes.Key, ProjectId, action, .. keys]);

    public string PageUrl(BucketDetailModel detail, string? cursor) => FilesRoutes.PageUrl(ProjectId, detail.Name, detail.Prefix, cursor);

    public string PageFragmentUrl(BucketDetailModel detail, string? cursor) => FilesRoutes.PageFragmentUrl(ProjectId, detail.Name, detail.Prefix, cursor);

    public string DownloadUrl(string bucket, string key) => FilesRoutes.DownloadUrl(ProjectId, bucket, key);

    public string PublicDownloadUrl(string bucket, string key) => FilesRoutes.AbsoluteDownloadUrl(PublicUri, ProjectId, bucket, key);

    public double? StorageQuotaRatio => Usage is { Limits.MaxStorageBytes: > 0 } usage
        ? (double)usage.StorageBytes / usage.Limits.MaxStorageBytes
        : null;

    public bool IsSelected(BucketInfo bucket) => string.Equals(bucket?.Name, Detail?.Name, StringComparison.Ordinal);
}
