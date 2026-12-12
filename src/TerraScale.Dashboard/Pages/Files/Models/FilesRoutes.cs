using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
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
    public const string ReplaceSlotId = "files-upload-replace";
    public const string ReplaceField = "replace";
    public const int MaxPrefixLength = 512;
    public const int MaxKeyLength = 512;
    public const string DefaultContentType = "application/octet-stream";

    public static string UploadFormId(string projectId, string bucket) => $"files-upload-{Uri.EscapeDataString(projectId)}-{bucket}";

    public static string PrefixOf(WorkspaceView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        return PrefixOf(view.Raw(PrefixField));
    }

    public static string PrefixOf(string prefix)
    {
        ArgumentNullException.ThrowIfNull(prefix);
        return prefix.Length > MaxPrefixLength || prefix.Any(char.IsControl) ? string.Empty : prefix;
    }

    public static string Shown(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var printable = new string([.. value.Select(static c => char.IsControl(c) ? ' ' : c)]);
        return printable.Length > 60
            ? $"'{printable[..60]}…' ({value.Length.ToString(CultureInfo.InvariantCulture)} characters)"
            : $"'{printable}'";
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
            || (live.Kind is DashboardLiveKinds.SystemChange && live.Collection is "buckets" or "project_members");
    }

    public static string SelectUrl(string projectId, string bucket) =>
        WorkspaceExpressions.WithQuery(DashboardTabs.PageUrl(Key, projectId), (BucketField, bucket));

    public static string FragmentUrl(string projectId, string bucket) =>
        WorkspaceExpressions.WithQuery(DashboardTabs.FragmentUrl(Key, projectId), (BucketField, bucket));

    public static string DownloadUrl(string projectId, string bucket, string key) =>
        $"/projects/{Uri.EscapeDataString(projectId)}/buckets/{Uri.EscapeDataString(bucket)}/objects/{WorkspaceExpressions.PathSegments(key)}";

    public static string? KeyOf(string requested, string fileName, string prefix)
    {
        ArgumentNullException.ThrowIfNull(requested);
        ArgumentNullException.ThrowIfNull(fileName);
        ArgumentNullException.ThrowIfNull(prefix);
        if (requested.Length > 0)
        {
            return IsSafeKey(requested) ? requested : null;
        }

        var slash = fileName.LastIndexOfAny(['/', '\\']);
        var name = fileName[(slash + 1)..];
        var candidate = prefix.Length == 0 || name.Length == 0 ? name : prefix.EndsWith('/') ? prefix + name : $"{prefix}/{name}";
        return IsSafeKey(candidate) ? candidate : null;
    }

    public static string ContentTypeOf(string? declared) =>
        declared is { Length: > 0 } && MediaTypeHeaderValue.TryParse(declared, out var parsed) && parsed.MediaType is { Length: > 0 } media
            ? media
            : DefaultContentType;

    internal static bool IsSafeKey(string key) =>
        key.Length is > 0 and <= MaxKeyLength
        && Encoding.UTF8.GetByteCount(key) <= MaxKeyLength
        && !key.Any(char.IsControl)
        && !key.Contains('\\', StringComparison.Ordinal)
        && key.Split('/').All(static segment => !string.IsNullOrWhiteSpace(segment) && segment is not ("." or ".."));
}
