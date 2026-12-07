using System.Net.Http.Headers;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Files.Models;

public static class FilesRoutes
{
    public const string Key = "files";
    public const string BucketField = "bucket";
    public const string PrefixField = "prefix";
    public const string CursorField = "cursor";
    public const int ObjectPageSize = 200;
    public const int MaxCursorLength = 1024;
    public const string UploadFormId = "files-upload";
    public const int MaxPrefixLength = 512;
    public const int MaxKeyLength = 512;
    public const string DefaultContentType = "application/octet-stream";

    public static string PrefixOf(WorkspaceView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        var prefix = view[PrefixField];
        return prefix.Length > MaxPrefixLength || prefix.Any(char.IsControl) ? string.Empty : prefix;
    }

    public static string CursorOf(WorkspaceView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        var cursor = view[CursorField];
        return cursor.Length > MaxCursorLength || cursor.Any(char.IsControl) ? string.Empty : cursor;
    }

    public static string PageUrl(string projectId, string bucket, string prefix, string? cursor) =>
        WorkspaceExpressions.WithQuery(DashboardTabs.PageUrl(Key, projectId), (BucketField, bucket), (PrefixField, prefix), (CursorField, cursor));

    public static string PageFragmentUrl(string projectId, string bucket, string prefix, string? cursor) =>
        WorkspaceExpressions.WithQuery(DashboardTabs.FragmentUrl(Key, projectId), (BucketField, bucket), (PrefixField, prefix), (CursorField, cursor));

    public static bool Relevant(DashboardLiveEvent live)
    {
        ArgumentNullException.ThrowIfNull(live);
        return live.Kind is DashboardLiveKinds.FileUploaded or DashboardLiveKinds.FileDeleted or DashboardLiveKinds.ProjectDeleted
            || (live.Kind is DashboardLiveKinds.SystemChange && live.Collection is "buckets");
    }

    public static string SelectUrl(string projectId, string bucket) =>
        WorkspaceExpressions.WithQuery(DashboardTabs.PageUrl(Key, projectId), (BucketField, bucket));

    public static string FragmentUrl(string projectId, string bucket) =>
        WorkspaceExpressions.WithQuery(DashboardTabs.FragmentUrl(Key, projectId), (BucketField, bucket));

    public static string DownloadUrl(string projectId, string bucket, string key) =>
        $"/projects/{Uri.EscapeDataString(projectId)}/buckets/{Uri.EscapeDataString(bucket)}/objects/{WorkspaceExpressions.PathSegments(key)}";

    public static string? KeyOf(string requested, string fileName)
    {
        var candidate = requested.Trim().Length > 0 ? requested.Trim() : fileName.Trim();
        if (requested.Trim().Length == 0)
        {
            var slash = candidate.LastIndexOfAny(['/', '\\']);
            candidate = slash >= 0 ? candidate[(slash + 1)..].Trim() : candidate;
        }

        return IsSafeKey(candidate) ? candidate : null;
    }

    public static string ContentTypeOf(string? declared) =>
        declared is { Length: > 0 } && MediaTypeHeaderValue.TryParse(declared, out var parsed) && parsed.MediaType is { Length: > 0 } media
            ? media
            : DefaultContentType;

    private static bool IsSafeKey(string key) =>
        key.Length is > 0 and <= MaxKeyLength
        && !key.Any(char.IsControl)
        && !key.Contains('\\', StringComparison.Ordinal)
        && !key.StartsWith('/')
        && !key.EndsWith('/')
        && !key.Contains("//", StringComparison.Ordinal)
        && key.Split('/').All(static segment => segment is not ("." or ".."));
}
