using System.Globalization;
using System.Text;
using System.Text.Json;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Web.WebShared;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Web.Dashboard.Files;

internal readonly record struct FilesToast(string Kind, string Message);

internal sealed record FilesScreen(string Html, string SignalsJson, bool ResetForm, FilesToast? Toast);

internal readonly record struct FilesLoginRedirect(string Reason);

internal readonly union FilesResponse(FilesScreen, FilesLoginRedirect);

internal readonly record struct FilesScopeFailure(string Message);

internal readonly union FilesScopeOutcome(ProjectInfo, UnauthorizedCaller, FilesScopeFailure);

internal sealed record FilesSignals(string ActiveProjectId, string NewBucketName);

internal readonly union FilesSignalsOutcome(FilesSignals, InvalidSignalPayload);

internal static class FilesWorkspace
{
    public const string LoginPath = "/login";

    public static IResult ToResult(FilesResponse response) =>
        DatastarSse.Stream((sse, cancellationToken) => response switch
        {
            FilesScreen screen => SendAsync(sse, screen, cancellationToken),
            FilesLoginRedirect => DatastarSse.RedirectAsync(sse, LoginPath, cancellationToken),
        });

    public static async ValueTask<FilesSignalsOutcome> ReadSignalsAsync(HttpContext context, CancellationToken cancellationToken)
    {
        var outcome = await WebSignals.ReadDocumentAsync(context, cancellationToken);
        return outcome switch
        {
            JsonDocument document => ExtractSignals(document),
            InvalidSignalPayload invalid => invalid,
        };
    }

    public static async ValueTask<FilesScopeOutcome> ResolveScopeAsync(
        RequestAuth auth,
        SystemStore systemStore,
        HttpContext context,
        AuthenticatedUser user,
        string signalProjectId,
        bool allowFallback,
        CancellationToken cancellationToken)
    {
        var queryProjectId = WebSession.QueryValue(context, "projectId").Trim();
        var requested = queryProjectId.Length > 0 ? queryProjectId : signalProjectId;
        if (requested.Length > 0)
        {
            return await AuthorizeAsync(auth, context, requested, cancellationToken);
        }

        if (!allowFallback)
        {
            return new FilesScopeFailure("Select a project before managing files.");
        }

        var projects = await systemStore.ListProjectsAsync(user.UserId, cancellationToken);
        return projects switch
        {
            IReadOnlyList<ProjectInfo> list when list.Count > 0 => await AuthorizeAsync(auth, context, list[0].Id, cancellationToken),
            IReadOnlyList<ProjectInfo> => new FilesScopeFailure("Create a project to start storing files."),
            SystemStorageError error => new FilesScopeFailure(error.Message),
        };
    }

    public static async ValueTask<FilesScreen> LoadScreenAsync(
        SystemStore systemStore,
        ProjectInfo project,
        string bucketName,
        string prefix,
        FilesToast? toast,
        bool resetForm,
        CancellationToken cancellationToken)
    {
        var buckets = await systemStore.ListBucketsAsync(project.Id, cancellationToken);
        return buckets switch
        {
            IReadOnlyList<BucketInfo> list => await LoadBucketAsync(systemStore, project, list, bucketName, prefix, toast, resetForm, cancellationToken),
            SystemStorageError error => new FilesScreen(
                FilesTemplates.RenderWorkspace(project, FilesTemplates.RenderAlert($"Buckets are unavailable: {error.Message}")),
                ProjectSignals(project.Id, prefix),
                resetForm,
                toast ?? new FilesToast("error", error.Message)),
        };
    }

    public static FilesScreen FailureScreen(FilesScopeFailure failure, FilesToast? toast) =>
        new(FilesTemplates.RenderUnscoped(failure.Message), "{\"activeTab\":\"files\"}", false, toast);

    public static string QueryPrefix(HttpContext context) => WebSession.QueryValue(context, "prefix");

    private static async ValueTask<FilesScopeOutcome> AuthorizeAsync(
        RequestAuth auth,
        HttpContext context,
        string projectId,
        CancellationToken cancellationToken)
    {
        var access = await auth.AuthorizeProjectAsync(context, projectId, cancellationToken);
        return access switch
        {
            AuthorizedProjectAccess granted => granted.Project,
            AccessDenied { StatusCode: StatusCodes.Status401Unauthorized } denied => new UnauthorizedCaller(denied.Error.Message),
            AccessDenied denied => new FilesScopeFailure(denied.Error.Message),
        };
    }

    private static async ValueTask<FilesScreen> LoadBucketAsync(
        SystemStore systemStore,
        ProjectInfo project,
        IReadOnlyList<BucketInfo> buckets,
        string bucketName,
        string prefix,
        FilesToast? toast,
        bool resetForm,
        CancellationToken cancellationToken)
    {
        var signals = ProjectSignals(project.Id, prefix);
        if (SelectBucket(buckets, bucketName) is not { } selected)
        {
            var emptyHtml = FilesTemplates.RenderWorkspace(
                project,
                FilesTemplates.RenderLayout(project, buckets, null, FilesTemplates.RenderNoBucket()));
            return new FilesScreen(emptyHtml, signals, resetForm, toast);
        }

        var objects = await systemStore.ListObjectsAsync(selected.Id, prefix.Length > 0 ? prefix : null, cancellationToken);
        var objectsHtml = objects switch
        {
            IReadOnlyList<ObjectInfo> items => FilesTemplates.RenderBucketPanel(project, selected, prefix, items),
            SystemStorageError error => FilesTemplates.RenderAlert($"Objects are unavailable: {error.Message}"),
        };
        var html = FilesTemplates.RenderWorkspace(project, FilesTemplates.RenderLayout(project, buckets, selected, objectsHtml));
        return new FilesScreen(html, signals, resetForm, toast);
    }

    private static BucketInfo? SelectBucket(IReadOnlyList<BucketInfo> buckets, string bucketName)
    {
        foreach (var bucket in buckets)
        {
            if (string.Equals(bucket.Name, bucketName, StringComparison.Ordinal))
            {
                return bucket;
            }
        }

        return buckets.Count > 0 ? buckets[0] : null;
    }

    private static string ProjectSignals(string projectId, string prefix) =>
        $"{{\"activeTab\":\"files\",\"activeProjectId\":{WebHtml.JsString(projectId)},\"filePrefix\":{WebHtml.JsString(prefix)}}}";

    private static FilesSignals ExtractSignals(JsonDocument document)
    {
        using (document)
        {
            var root = document.RootElement;
            return new FilesSignals(
                WebSignals.GetString(root, "activeProjectId"),
                WebSignals.GetString(root, "newBucketName"));
        }
    }

    private static async Task SendAsync(SseClient sse, FilesScreen screen, CancellationToken cancellationToken)
    {
        await DatastarSse.PatchSignalsAsync(sse, "{\"newBucketName\":\"\"}", onlyIfMissing: !screen.ResetForm, cancellationToken: cancellationToken);
        await DatastarSse.PatchSignalsAsync(sse, screen.SignalsJson, cancellationToken: cancellationToken);
        await DatastarSse.PatchElementsAsync(sse, screen.Html, cancellationToken: cancellationToken);
        if (screen.Toast is { } toast)
        {
            await DatastarSse.PatchToastAsync(sse, toast.Kind, toast.Message, cancellationToken);
        }
    }
}

internal static class FilesTemplates
{
    private const int ShortHashLength = 12;
    private const string BucketNamePattern = "[a-z][a-z0-9_]{0,62}";

    public static string RenderWorkspace(ProjectInfo project, string bodyHtml) =>
        $"""
        <main id="workspace-main" class="workspace">
        <header class="workspace-header">
        <div class="stack-sm">
        <h1 class="workspace-title">Files</h1>
        <span class="muted">Object storage for project <span class="mono">{WebHtml.Enc(project.Name)}</span></span>
        </div>
        </header>
        <div class="workspace-body">
        {bodyHtml}
        </div>
        </main>
        """;

    public static string RenderUnscoped(string message) =>
        $"""
        <main id="workspace-main" class="workspace">
        <header class="workspace-header">
        <h1 class="workspace-title">Files</h1>
        </header>
        <div class="workspace-body">
        <div class="empty-state">
        <h3>No project selected</h3>
        <p class="muted">{WebHtml.Enc(message)}</p>
        </div>
        </div>
        </main>
        """;

    public static string RenderAlert(string message) =>
        $"<div class=\"alert alert-error\" role=\"alert\">{WebHtml.Enc(message)}</div>";

    public static string RenderNoBucket() =>
        """
        <div class="empty-state">
        <h3>No buckets yet</h3>
        <p class="muted">Create a bucket in the sidebar to start uploading files.</p>
        </div>
        """;

    public static string RenderLayout(ProjectInfo project, IReadOnlyList<BucketInfo> buckets, BucketInfo? selected, string mainHtml)
    {
        var projectQuery = $"projectId={WebHtml.Url(project.Id)}";
        var list = new StringBuilder();
        foreach (var bucket in buckets)
        {
            var isActive = selected is { } current && string.Equals(current.Id, bucket.Id, StringComparison.Ordinal);
            var className = isActive ? "list-item active" : "list-item";
            var action = Js($"/app/_/files?{projectQuery}&bucket={WebHtml.Url(bucket.Name)}");
            list.Append(CultureInfo.InvariantCulture, $"<button type=\"button\" class=\"{className}\" data-on:click=\"{WebHtml.Enc($"@get({action})")}\">")
                .Append(CultureInfo.InvariantCulture, $"<span class=\"mono truncate\">{WebHtml.Enc(bucket.Name)}</span>")
                .Append(CultureInfo.InvariantCulture, $"<span class=\"muted\">{WebHtml.Enc(WebHtml.FormatDate(bucket.CreatedAt))}</span>")
                .Append("</button>\n");
        }

        if (buckets.Count == 0)
        {
            list.Append("<p class=\"muted\">No buckets in this project.</p>\n");
        }

        var createAction = WebHtml.Enc($"@post({Js($"/app/_/files/buckets?{projectQuery}")})");
        var bucketCount = buckets.Count.ToString(CultureInfo.InvariantCulture);
        return $"""
            <div class="split-layout">
            <aside class="split-sidebar">
            <div class="row-between">
            <span class="field-label">Buckets</span>
            <span class="badge badge-muted">{bucketCount}</span>
            </div>
            {list}<div class="divider"></div>
            <form class="stack-sm" data-on:submit__prevent="{createAction}">
            <label class="field">
            <span class="field-label">New bucket</span>
            <input class="input" type="text" data-bind:new-bucket-name placeholder="assets" pattern="{BucketNamePattern}" autocomplete="off" required />
            <span class="field-hint">Lowercase letters, digits and underscores.</span>
            </label>
            <button type="submit" class="btn btn-primary btn-sm btn-block">Create bucket</button>
            </form>
            </aside>
            <section class="split-main">
            {mainHtml}
            </section>
            </div>
            """;
    }

    public static string RenderBucketPanel(ProjectInfo project, BucketInfo bucket, string prefix, IReadOnlyList<ObjectInfo> objects)
    {
        var projectQuery = $"projectId={WebHtml.Url(project.Id)}";
        var prefixQuery = prefix.Length > 0 ? $"&prefix={WebHtml.Url(prefix)}" : string.Empty;
        var bucketPath = $"/app/_/files/buckets/{WebHtml.Url(bucket.Name)}";
        var deleteBucket = WebHtml.Enc(
            $"confirm({WebHtml.JsString($"Delete bucket '{bucket.Name}' and every object inside it?")}) && @delete({Js($"{bucketPath}?{projectQuery}")})");
        var upload = WebHtml.Enc($"@post({Js($"{bucketPath}/upload?{projectQuery}{prefixQuery}")}, {{contentType: 'form'}})");
        var filterBase = $"/app/_/files?{projectQuery}&bucket={WebHtml.Url(bucket.Name)}";
        var filter = WebHtml.Enc($"@get({Js($"{filterBase}&prefix=")} + encodeURIComponent($filePrefix))");
        var clearFilter = prefix.Length > 0
            ? $"<button type=\"button\" class=\"btn btn-ghost btn-sm\" data-on:click=\"{WebHtml.Enc($"@get({Js(filterBase)})")}\">Clear</button>"
            : string.Empty;
        long totalBytes = 0;
        foreach (var item in objects)
        {
            totalBytes += item.SizeBytes;
        }

        var objectCount = objects.Count.ToString(CultureInfo.InvariantCulture);
        var scopeLabel = prefix.Length > 0 ? $" matching <span class=\"mono\">{WebHtml.Enc(prefix)}</span>" : string.Empty;
        return $"""
            <div class="card">
            <div class="card-header">
            <div>
            <h2 class="card-title mono">{WebHtml.Enc(bucket.Name)}</h2>
            <p class="card-sub">Created {WebHtml.Enc(WebHtml.FormatDate(bucket.CreatedAt))}</p>
            </div>
            <button type="button" class="btn btn-danger btn-sm" data-on:click="{deleteBucket}">Delete bucket</button>
            </div>
            <form class="inline-form" enctype="multipart/form-data" data-on:submit__prevent="{upload}">
            <label class="field">
            <span class="field-label">File</span>
            <input class="input" type="file" name="file" required />
            </label>
            <label class="field">
            <span class="field-label">Object key</span>
            <input type="text" name="key" placeholder="path/filename.ext (optional)" class="input" autocomplete="off" />
            </label>
            <button type="submit" class="btn btn-primary">Upload</button>
            </form>
            </div>
            <div class="card">
            <div class="card-header">
            <div>
            <h2 class="card-title">Objects</h2>
            <p class="card-sub">{objectCount} objects{scopeLabel} &middot; {WebHtml.Enc(WebHtml.FormatBytes(totalBytes))}</p>
            </div>
            <form class="inline-form" data-on:submit__prevent="{filter}">
            <label class="field">
            <span class="sr-only">Key prefix</span>
            <input class="input" type="text" data-bind:file-prefix placeholder="Filter by prefix, e.g. images/" autocomplete="off" />
            </label>
            <button type="submit" class="btn btn-secondary btn-sm">Filter</button>
            {clearFilter}
            </form>
            </div>
            {RenderObjectsTable(project, bucket, prefixQuery, objects)}
            </div>
            """;
    }

    private static string RenderObjectsTable(ProjectInfo project, BucketInfo bucket, string prefixQuery, IReadOnlyList<ObjectInfo> objects)
    {
        if (objects.Count == 0)
        {
            return """
                <div class="empty-state">
                <h3>No objects</h3>
                <p class="muted">Upload a file to see it listed here.</p>
                </div>
                """;
        }

        var projectQuery = $"projectId={WebHtml.Url(project.Id)}";
        var rows = new StringBuilder();
        foreach (var item in objects)
        {
            var escapedKey = EscapeKey(item.Key);
            var download = $"/projects/{WebHtml.Url(project.Id)}/buckets/{WebHtml.Url(bucket.Name)}/objects/{escapedKey}";
            var deleteUrl = $"/app/_/files/buckets/{WebHtml.Url(bucket.Name)}/objects/{escapedKey}?{projectQuery}{prefixQuery}";
            var deleteAction = WebHtml.Enc($"confirm({WebHtml.JsString($"Delete object '{item.Key}'?")}) && @delete({Js(deleteUrl)})");
            var shortHash = item.Sha256.Length > ShortHashLength ? item.Sha256[..ShortHashLength] : item.Sha256;
            rows.Append("<tr>")
                .Append(CultureInfo.InvariantCulture, $"<td class=\"mono truncate\" title=\"{WebHtml.Enc(item.Key)}\">{WebHtml.Enc(item.Key)}</td>")
                .Append(CultureInfo.InvariantCulture, $"<td class=\"muted\">{WebHtml.Enc(item.ContentType)}</td>")
                .Append(CultureInfo.InvariantCulture, $"<td>{WebHtml.Enc(WebHtml.FormatBytes(item.SizeBytes))}</td>")
                .Append(CultureInfo.InvariantCulture, $"<td class=\"mono\" title=\"{WebHtml.Enc(item.Sha256)}\">{WebHtml.Enc(shortHash)}</td>")
                .Append(CultureInfo.InvariantCulture, $"<td class=\"muted\">{WebHtml.Enc(WebHtml.FormatDate(item.UpdatedAt))}</td>")
                .Append("<td><div class=\"row\">")
                .Append(CultureInfo.InvariantCulture, $"<a class=\"btn btn-ghost btn-sm\" href=\"{WebHtml.Enc(download)}\" target=\"_blank\" rel=\"noopener\">Download</a>")
                .Append(CultureInfo.InvariantCulture, $"<button type=\"button\" class=\"btn btn-danger btn-sm\" data-on:click=\"{deleteAction}\">Delete</button>")
                .Append("</div></td></tr>\n");
        }

        return $"""
            <div class="table-wrap">
            <table class="table">
            <thead>
            <tr><th>Key</th><th>Content-Type</th><th>Size</th><th>SHA-256</th><th>Updated</th><th>Actions</th></tr>
            </thead>
            <tbody>
            {rows}</tbody>
            </table>
            </div>
            """;
    }

    private static string EscapeKey(string key) =>
        string.Join('/', key.Split('/').Select(Uri.EscapeDataString));

    private static string Js(string url) => $"'{url}'";
}
