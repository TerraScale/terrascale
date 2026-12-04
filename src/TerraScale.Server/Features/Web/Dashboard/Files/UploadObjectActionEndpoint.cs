using TerraScale.Endpoints;
using TerraScale.Server.Features.Web.WebShared;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Web.Dashboard.Files;

internal readonly record struct UploadForm(IFormCollection Fields);

internal readonly record struct UploadFormRejected(string Message);

internal readonly union UploadFormOutcome(UploadForm, UploadFormRejected);

public sealed class UploadObjectActionEndpoint(RequestAuth auth, SystemStore systemStore, FileBlobStore blobs) : EndpointWithoutRequest<IResult>
{
    private const string DefaultContentType = "application/octet-stream";

    public override void Configure()
    {
        Post("/app/_/files/buckets/{bucket}/upload");
        AuthenticateInHandler();
        Tags("Web");
        ProducesSse();
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var session = await WebSession.ResolveUserAsync(auth, HttpContext, cancellationToken);
        FilesResponse response = session switch
        {
            AuthenticatedUser user => await ScopeAndUploadAsync(user, cancellationToken),
            UnauthorizedCaller unauthorized => new FilesLoginRedirect(unauthorized.Reason),
        };
        return FilesWorkspace.ToResult(response);
    }

    private async ValueTask<FilesResponse> ScopeAndUploadAsync(AuthenticatedUser user, CancellationToken cancellationToken)
    {
        var scope = await FilesWorkspace.ResolveScopeAsync(
            auth,
            systemStore,
            HttpContext,
            user,
            string.Empty,
            allowFallback: false,
            cancellationToken);
        return scope switch
        {
            ProjectInfo project => await ReadFormAndUploadAsync(project, cancellationToken),
            UnauthorizedCaller unauthorized => new FilesLoginRedirect(unauthorized.Reason),
            FilesScopeFailure failure => FilesWorkspace.FailureScreen(failure, new FilesToast("error", failure.Message)),
        };
    }

    private async ValueTask<FilesScreen> ReadFormAndUploadAsync(ProjectInfo project, CancellationToken cancellationToken)
    {
        var bucketName = WebSession.RouteValue(HttpContext, "bucket");
        var form = await ReadFormAsync(HttpContext.Request, cancellationToken);
        return form switch
        {
            UploadForm read => await ResolveBucketAsync(project, bucketName, read.Fields, cancellationToken),
            UploadFormRejected rejected => await ReloadAsync(project, bucketName, new FilesToast("error", rejected.Message), cancellationToken),
        };
    }

    private async ValueTask<FilesScreen> ResolveBucketAsync(
        ProjectInfo project,
        string bucketName,
        IFormCollection fields,
        CancellationToken cancellationToken)
    {
        if (fields.Files.GetFile("file") is not { } file)
        {
            return await ReloadAsync(project, bucketName, new FilesToast("error", "Choose a file to upload."), cancellationToken);
        }

        var lookup = await systemStore.GetBucketByNameAsync(project.Id, bucketName, cancellationToken);
        return lookup switch
        {
            BucketInfo bucket => await WriteAsync(project, bucket, file, ObjectKey(fields, file), cancellationToken),
            SystemNotFound notFound => await ReloadAsync(project, string.Empty, new FilesToast("error", notFound.Message), cancellationToken),
            SystemStorageError error => await ReloadAsync(project, bucketName, new FilesToast("error", error.Message), cancellationToken),
        };
    }

    private async ValueTask<FilesScreen> WriteAsync(
        ProjectInfo project,
        BucketInfo bucket,
        IFormFile file,
        string key,
        CancellationToken cancellationToken)
    {
        await using var content = file.OpenReadStream();
        var written = await blobs.WriteAsync(project.Id, bucket.Name, key, content, cancellationToken);
        return written switch
        {
            BlobWritten blob => await RecordAsync(project, bucket, blob, ContentTypeOf(file), cancellationToken),
            BlobInvalidKey invalid => await ReloadAsync(project, bucket.Name, new FilesToast("error", $"{invalid.Message} ({key})"), cancellationToken),
            BlobIoFailure failure => await ReloadAsync(project, bucket.Name, new FilesToast("error", failure.Message), cancellationToken),
        };
    }

    private async ValueTask<FilesScreen> RecordAsync(
        ProjectInfo project,
        BucketInfo bucket,
        BlobWritten blob,
        string contentType,
        CancellationToken cancellationToken)
    {
        var recorded = await systemStore.UpsertObjectMetadataAsync(bucket.Id, blob.Key, contentType, blob.SizeBytes, blob.Sha256, cancellationToken);
        var toast = recorded switch
        {
            ObjectInfo info => new FilesToast("ok", $"Uploaded '{info.Key}' ({WebHtml.FormatBytes(info.SizeBytes)})."),
            SystemStorageError error => new FilesToast("error", $"Stored '{blob.Key}' but metadata failed: {error.Message}"),
        };
        return await ReloadAsync(project, bucket.Name, toast, cancellationToken);
    }

    private ValueTask<FilesScreen> ReloadAsync(ProjectInfo project, string bucketName, FilesToast toast, CancellationToken cancellationToken) =>
        FilesWorkspace.LoadScreenAsync(
            systemStore,
            project,
            bucketName,
            FilesWorkspace.QueryPrefix(HttpContext),
            toast,
            resetForm: false,
            cancellationToken);

    private static string ObjectKey(IFormCollection fields, IFormFile file)
    {
        var fileName = Path.GetFileName(file.FileName);
        var requested = fields["key"].ToString().Trim();
        if (requested.Length == 0)
        {
            return fileName;
        }

        return requested.EndsWith('/') ? $"{requested}{fileName}" : requested;
    }

    private static string ContentTypeOf(IFormFile file) =>
        file.ContentType is { Length: > 0 } contentType ? contentType : DefaultContentType;

    private static async ValueTask<UploadFormOutcome> ReadFormAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (!request.HasFormContentType)
        {
            return new UploadFormRejected("Expected a multipart/form-data upload.");
        }

        try
        {
            return new UploadForm(await request.ReadFormAsync(cancellationToken));
        }
        catch (InvalidDataException ex)
        {
            return new UploadFormRejected($"Malformed upload: {ex.Message}");
        }
        catch (IOException ex)
        {
            return new UploadFormRejected($"Upload rejected: {ex.Message}");
        }
    }
}
