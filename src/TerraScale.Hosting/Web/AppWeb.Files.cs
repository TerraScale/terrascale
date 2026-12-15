using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using TerraScale.Endpoints.Razor;
using TerraScale.Ui.Components.Apps;

namespace TerraScale.Hosting;

public sealed partial class AppWeb
{
    private const int UploadLimit = AppFiles.MaxBytes + 8192;

    private async Task FilesAsync(HttpContext context, AppKey key, string token, CancellationToken ct)
    {
        var request = context.Request;
        var post = HttpMethods.IsPost(request.Method);
        if (post ? !AppRequestReader.AllowsPost(request, false) : !HttpMethods.IsGet(request.Method))
        {
            await ErrorAsync(context, new HostingError(403, "file_access_denied", "Open the folder in this application."));
            return;
        }

        var query = request.Query;
        var page = query["page"].ToString();
        var shared = query.ContainsKey("uploads");
        var folder = query[shared ? "uploads" : "folder"].ToString();
        var version = query["version"].ToString();
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var separator = page.IndexOf('?');
        if (!AppValidation.IsPageUrl(page) || !AppValidation.IsField(folder) || !AppOrigins.IsValidVersion(version)
            || separator >= 0 && !AppRequestReader.ReadQuery(page[separator..], fields))
        {
            await ErrorAsync(context, HostingError.Invalid("Use the folder link on the application page."));
            return;
        }

        var path = PathString.FromUriComponent(separator < 0 ? page : page[..separator]);
        if (path.StartsWithSegments("/_pay") || path.StartsWithSegments("/_files") || path.StartsWithSegments("/_auth") || path.StartsWithSegments("/_actions")
            || path.StartsWithSegments("/api") || path.StartsWithSegments("/_events"))
        {
            await ErrorAsync(context, HostingError.Missing());
            return;
        }

        await (await identity.ResolveAsync(key, token, ct) switch
        {
            AppUser { Id.Length: 0 } => ErrorAsync(context, new HostingError(401, "sign_in_required", "Sign in to manage your files.")),
            AppUser user => AuthorizeFolderAsync(context, new AppFileScope(key, user.Id, shared ? AppFiles.UploadPrefix + folder : folder), version, page,
                WithOrigin(request, new AppRequest("GET", path.Value!, "", fields, new Dictionary<string, string>(StringComparer.Ordinal), "", user.Id)), ct),
            HostingError error => ErrorAsync(context, error),
        });
    }

    private async Task AuthorizeFolderAsync(
        HttpContext context, AppFileScope scope, string version, string url, AppRequest request, CancellationToken ct)
    {
        await (await apps.ExecuteAsync(scope.App, request, version, ct) switch
        {
            AppExecution { Reply: { Status: 200, Page: { } page } } when FolderTitle(page.Children, scope.Folder) is { } title =>
                ServeFolderAsync(context, scope, version, url, page, title, ct),
            AppExecution => ErrorAsync(context, HostingError.Missing()),
            HostingError error => ErrorAsync(context, error),
        });
    }

    private static string? FolderTitle(IReadOnlyList<AppNode> nodes, string folder)
    {
        var shared = folder.StartsWith(AppFiles.UploadPrefix, StringComparison.Ordinal);
        foreach (var node in nodes)
        {
            if (node.Kind == (shared ? "uploads" : "files") && node.Value == (shared ? folder[AppFiles.UploadPrefix.Length..] : folder))
            {
                return node.Text;
            }
            if (node.Children is not null && FolderTitle(node.Children, folder) is { } title)
            {
                return title;
            }
        }
        return null;
    }

    private async Task ServeFolderAsync(HttpContext context, AppFileScope scope, string version,
        string url, AppPage page, string title, CancellationToken ct)
    {
        var request = context.Request;
        var shared = scope.Folder.StartsWith(AppFiles.UploadPrefix, StringComparison.Ordinal);
        var parameter = shared ? "uploads=" + scope.Folder[AppFiles.UploadPrefix.Length..] : "folder=" + scope.Folder;
        var baseUrl = $"/_files?page={Uri.EscapeDataString(url)}&{parameter}&version={version}";
        HostingError? problem = null;
        if (HttpMethods.IsPost(request.Method))
        {
            var result = request.Query.TryGetValue("delete", out var target)
                ? AppFiles.IsId(target.ToString())
                    ? await apps.ChangeFileAsync(scope, version, target.ToString(), null, ct)
                    : (HostingResult)HostingError.Missing()
                : await UploadAsync(request, scope, version, ct);

            problem = result switch
            {
                HostingSuccess => null,
                HostingError failure => failure,
            };
            if (problem is null)
            {
                await ReturnAsync(context, baseUrl);
                return;
            }
        }
        else if (request.Query.TryGetValue("download", out var selected))
        {
            var id = selected.ToString();
            if (!AppFiles.IsId(id))
            {
                await ErrorAsync(context, HostingError.Missing());
                return;
            }
            context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
            await (await files.ReadAsync(scope, id, ct) switch
            {
                AppFileBody file => Results.File(file.Bytes, "application/octet-stream", file.Name).ExecuteAsync(context),
                HostingError error => ErrorAsync(context, error),
            });
            return;
        }

        await (await files.ListAsync(scope, ct) switch
        {
            AppFileList list => RazorResults.Page<AppFileManager>(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [nameof(AppFileManager.Submitted)] = shared,
                [nameof(AppFileManager.Title)] = title,
                [nameof(AppFileManager.Page)] = page,
                [nameof(AppFileManager.PageUrl)] = url,
                [nameof(AppFileManager.BaseUrl)] = Mount(request) + baseUrl,
                [nameof(AppFileManager.Mount)] = Mount(request),
                [nameof(AppFileManager.Items)] = list.Items.Select(item => (item.Id, item.Name, item.Bytes)).ToArray(),
                [nameof(AppFileManager.Error)] = problem?.Code switch
                {
                    null => null,
                    "folder_full" => "Delete a file to free space in this folder.",
                    "app_conflict" => "The folder changed. Refresh and try again.",
                    _ => "Couldn’t update this folder. Check the file and try again.",
                },
            }, problem?.Status ?? StatusCodes.Status200OK).ExecuteAsync(context),
            HostingError error => ErrorAsync(context, error),
        });
    }

    private async ValueTask<HostingResult> UploadAsync(
        HttpRequest request, AppFileScope scope, string version, CancellationToken ct)
    {
        if (request.ContentLength is null or <= 0 or > UploadLimit || !request.HasFormContentType)
        {
            return InvalidUpload();
        }
        if (request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        {
            limit.MaxRequestBodySize = UploadLimit;
        }

        byte[] bytes;
        string name;
        try
        {
            var form = await request.ReadFormAsync(new FormOptions
            {
                MultipartBodyLengthLimit = AppFiles.MaxBytes,
                MultipartHeadersLengthLimit = 4096,
                ValueCountLimit = 1,
                ValueLengthLimit = 0,
            }, ct);
            if (form.Count != 0 || form.Files.Count != 1 || form.Files["file"] is not { Length: > 0 and <= AppFiles.MaxBytes } upload
                || !AppFiles.IsName(upload.FileName))
            {
                return InvalidUpload();
            }
            name = upload.FileName;
            bytes = new byte[upload.Length];
            await using var stream = upload.OpenReadStream();
            await stream.ReadExactlyAsync(bytes, ct);
        }
        catch (Exception error) when (error is InvalidDataException or IOException && !ct.IsCancellationRequested)
        {
            return InvalidUpload();
        }
        return await apps.ChangeFileAsync(scope, version, name, bytes, ct);
    }

    private static HostingError InvalidUpload() => HostingError.Invalid(
        "Choose one nonempty file up to 1 MiB. Use a simple filename of at most 100 characters.");
}
