using System.Net.Http.Headers;
using TerraScale.Dashboard.Pages.Databases;
using TerraScale.Dashboard.Pages.Projects;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Files;

public sealed class FilesTabEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : WorkspaceTabEndpoint(scopes)
{
    protected override string TabKey => FilesView.Key;

    protected override ValueTask RenderAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken) =>
        FilesView.RenderAsync(writer, scope, view[FilesView.BucketField], FilesView.PrefixOf(view), timeProvider.GetUtcNow(), null, null, cancellationToken);
}

public sealed class FilesStreamEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, TimeProvider timeProvider)
    : WorkspaceStreamEndpoint(scopes, live)
{
    protected override string TabKey => FilesView.Key;

    protected override bool Accepts(DashboardLiveEvent live, WorkspaceView view) =>
        live.Kind is DashboardLiveKinds.FileUploaded or DashboardLiveKinds.FileDeleted or DashboardLiveKinds.ProjectDeleted
            || (live.Kind is DashboardLiveKinds.SystemChange && live.Collection is "buckets");

    protected override ValueTask RenderAsync(
        DatastarWriter writer,
        DashboardTabScope scope,
        WorkspaceView view,
        DashboardLiveEvent? trigger,
        CancellationToken cancellationToken) =>
        FilesView.RenderAsync(writer, scope, view[FilesView.BucketField], FilesView.PrefixOf(view), timeProvider.GetUtcNow(), trigger, null, cancellationToken);
}

public abstract class FilesActionEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : WorkspaceActionEndpoint(scopes)
{
    protected override string TabKey => FilesView.Key;

    protected override ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        DashboardForm form,
        WorkspaceView view,
        CancellationToken cancellationToken)
    {
        if (scope.ProjectId is not { Length: > 0 } projectId)
        {
            return ValueTask.FromResult(NeedProject());
        }

        var bucket = form[FilesView.BucketField] is { Length: > 0 } posted ? posted : form["name"];
        if (!SchemaForms.IsName(bucket))
        {
            return ValueTask.FromResult(WorkspaceResponses.Invalid("Bucket names start with a lowercase letter and use a-z, 0-9 or _."));
        }

        return ChangeAsync(FilesFor(scope, projectId), bucket, form, FilesView.For(scope, bucket, FilesView.PrefixOf(view), timeProvider), cancellationToken);
    }

    protected virtual FilesClient FilesFor(DashboardTabScope scope, string projectId) => scope.Client.Files(projectId);

    protected abstract ValueTask<DatastarResponse> ChangeAsync(
        FilesClient files,
        string bucket,
        DashboardForm form,
        WorkspaceRender render,
        CancellationToken cancellationToken);
}

public sealed class BucketCreateEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : FilesActionEndpoint(scopes, timeProvider)
{
    protected override string ActionPath => "buckets/create";

    protected override async ValueTask<DatastarResponse> ChangeAsync(
        FilesClient files,
        string bucket,
        DashboardForm form,
        WorkspaceRender render,
        CancellationToken cancellationToken)
    {
        var created = await files.CreateBucketAsync(bucket, cancellationToken);
        return created switch
        {
            BucketInfo info => DatastarResults.Redirect(FilesView.SelectUrl(DashboardTabScopes.ProjectIdOf(HttpContext) ?? string.Empty, info.Name)),
            ApiFailure failure => WorkspaceResponses.Failure(failure, render),
        };
    }
}

public sealed class BucketDeleteEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : FilesActionEndpoint(scopes, timeProvider)
{
    protected override string ActionPath => "buckets/delete";

    protected override async ValueTask<DatastarResponse> ChangeAsync(
        FilesClient files,
        string bucket,
        DashboardForm form,
        WorkspaceRender render,
        CancellationToken cancellationToken)
    {
        var deleted = await files.DeleteBucketAsync(bucket, cancellationToken);
        return deleted switch
        {
            DeletedResponse => WorkspaceResponses.Success("Bucket deleted", $"{bucket} was removed.", render),
            ApiFailure failure => WorkspaceResponses.Failure(failure, render),
        };
    }
}

public sealed class ObjectUploadEndpoint(DashboardTabScopes scopes, DashboardSdkFactory sdk, TimeProvider timeProvider)
    : FilesActionEndpoint(scopes, timeProvider)
{
    private const string DefaultContentType = "application/octet-stream";
    private const int MaxKeyLength = 512;

    protected override string ActionPath => "objects/upload";

    protected override FilesClient FilesFor(DashboardTabScope scope, string projectId) => sdk.ForUpload(HttpContext).Files(projectId);

    protected override async ValueTask<DatastarResponse> ChangeAsync(
        FilesClient files,
        string bucket,
        DashboardForm form,
        WorkspaceRender render,
        CancellationToken cancellationToken)
    {
        var upload = HttpContext.Request.HasFormContentType
            ? (await HttpContext.Request.ReadFormAsync(cancellationToken)).Files.GetFile("file")
            : null;
        if (upload is null)
        {
            return WorkspaceResponses.Invalid("Choose a file to upload.");
        }

        var maxBytes = sdk.Options.MaxUploadBytes;
        if (upload.Length > maxBytes)
        {
            return WorkspaceResponses.Invalid($"Files are limited to {DashboardFormat.Bytes(maxBytes)}; {upload.FileName} is {DashboardFormat.Bytes(upload.Length)}.");
        }

        if (KeyOf(form.Raw("key"), upload.FileName) is not { } key)
        {
            return WorkspaceResponses.Invalid("Object keys are 1 to 512 characters of path segments without control characters, '\\', '//', '.' or '..'.");
        }

        await using var content = upload.OpenReadStream();
        var uploaded = await files.UploadAsync(bucket, key, content, ContentTypeOf(upload.ContentType), cancellationToken);
        return uploaded switch
        {
            ObjectInfo stored => WorkspaceResponses.Success("Uploaded", $"{stored.Key} ({DashboardFormat.Bytes(stored.SizeBytes)}, sha256 {StorageText.ShortId(stored.Sha256)}).", render, FilesView.UploadFormId),
            ApiFailure failure => WorkspaceResponses.Failure(failure, render),
        };
    }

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

    private static bool IsSafeKey(string key) =>
        key.Length is > 0 and <= MaxKeyLength
        && !key.Any(char.IsControl)
        && !key.Contains('\\', StringComparison.Ordinal)
        && !key.StartsWith('/')
        && !key.EndsWith('/')
        && !key.Contains("//", StringComparison.Ordinal)
        && key.Split('/').All(static segment => segment is not ("." or ".."));

    private static string ContentTypeOf(string? declared) =>
        declared is { Length: > 0 } && MediaTypeHeaderValue.TryParse(declared, out var parsed) && parsed.MediaType is { Length: > 0 } media
            ? media
            : DefaultContentType;
}

public sealed class ObjectDeleteEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : FilesActionEndpoint(scopes, timeProvider)
{
    protected override string ActionPath => "objects/delete";

    protected override async ValueTask<DatastarResponse> ChangeAsync(
        FilesClient files,
        string bucket,
        DashboardForm form,
        WorkspaceRender render,
        CancellationToken cancellationToken)
    {
        var key = form["key"];
        if (key.Length == 0)
        {
            return WorkspaceResponses.Invalid("Choose an object to delete.");
        }

        var deleted = await files.DeleteObjectAsync(bucket, key, cancellationToken);
        return deleted switch
        {
            DeletedResponse => WorkspaceResponses.Success("Object deleted", $"{key} was removed from {bucket}.", render),
            ApiFailure failure => WorkspaceResponses.Failure(failure, render),
        };
    }
}
