using System.Text;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Files;

public sealed class GetObjectEndpoint(RequestAuth auth, SystemStore systemStore, TieredBlobStore blobs) : EndpointWithoutRequest<IResult>
{
    private const int MaxFileNameLength = 120;

    public override void Configure()
    {
        Get("/projects/{projectId}/buckets/{bucket}/objects/{*key}");
        AuthenticateInHandler();
        Tags("Files");
        Produces(StatusCodes.Status200OK);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var bucketName = DatabaseAccess.RouteValue(HttpContext, "bucket");
        var key = DatabaseAccess.RouteValue(HttpContext, "key");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedProjectAccess => await ResolveAndReadAsync(projectId, bucketName, key, cancellationToken),
        };
    }

    private async ValueTask<IResult> ResolveAndReadAsync(string projectId, string bucketName, string key, CancellationToken cancellationToken)
    {
        var bucket = await systemStore.GetBucketByNameAsync(projectId, bucketName, cancellationToken);
        return bucket switch
        {
            BucketInfo info => await ReadAsync(projectId, info, key, cancellationToken),
            SystemNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "bucket_not_found", nf.Message),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private async ValueTask<IResult> ReadAsync(string projectId, BucketInfo bucket, string key, CancellationToken cancellationToken)
    {
        var meta = await systemStore.GetObjectMetadataAsync(bucket.Id, key, cancellationToken);
        var contentType = ObjectContentTypes.Normalize(meta?.ContentType);
        var opened = await blobs.OpenReadAsync(projectId, bucket.Name, key, cancellationToken);
        return opened switch
        {
            Stream stream => Download(stream, contentType, key),
            BlobNotFound => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "object_not_found", $"Object '{key}' not found."),
            BlobInvalidKey invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_key", invalid.Message),
            BlobIoFailure io => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", io.Message),
        };
    }

    private IResult Download(Stream stream, string contentType, string key)
    {
        try
        {
            var headers = HttpContext.Response.Headers;
            headers.XContentTypeOptions = "nosniff";
            headers.ContentSecurityPolicy = "sandbox";
            headers.ContentDisposition = $"attachment; filename=\"{SafeFileName(key)}\"";
            return Results.File(stream, contentType);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    public static string SafeFileName(string key)
    {
        var lastSlash = key.LastIndexOf('/');
        var name = lastSlash >= 0 ? key[(lastSlash + 1)..] : key;
        var builder = new StringBuilder(Math.Min(name.Length, MaxFileNameLength));
        foreach (var ch in name)
        {
            if (builder.Length >= MaxFileNameLength)
            {
                break;
            }

            builder.Append(char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '_' ? ch : '_');
        }

        var sanitized = builder.ToString().Trim('.');
        return sanitized.Length > 0 ? sanitized : "download";
    }
}
