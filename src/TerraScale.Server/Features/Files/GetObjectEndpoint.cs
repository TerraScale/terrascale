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
        Alias("/buckets/{bucket}/objects/{*key}");
        AuthenticateInHandler();
        Tags("Files");
        Summary("Download object");
        Description("Streams an object's bytes with ETag, Last-Modified and Range support. Requires the read scope for API keys. API keys may omit /projects/{projectId}; the project is inferred from the key.");
        Produces(StatusCodes.Status200OK);
        Produces(StatusCodes.Status206PartialContent);
        Produces(StatusCodes.Status304NotModified);
        Produces<ApiError>(StatusCodes.Status404NotFound);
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
            AuthorizedProjectAccess granted => await ObjectLookup.ResolveAsync(
                systemStore,
                granted.Project.Id,
                bucketName,
                key,
                (bucket, meta) => ReadAsync(granted.Project.Id, bucket, meta, cancellationToken),
                cancellationToken),
        };
    }

    private async ValueTask<IResult> ReadAsync(string projectId, BucketInfo bucket, ObjectInfo meta, CancellationToken cancellationToken)
    {
        var contentType = ObjectContentTypes.Normalize(meta.ContentType);
        if (ObjectHttp.IsNotModified(HttpContext.Request, meta))
        {
            ObjectHttp.SetValidators(HttpContext.Response, meta);
            return Results.StatusCode(StatusCodes.Status304NotModified);
        }

        var opened = await blobs.OpenReadAsync(projectId, bucket.Name, meta.Key, cancellationToken);
        return opened switch
        {
            Stream stream => Download(stream, contentType, meta),
            BlobNotFound => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "object_not_found", $"Object '{meta.Key}' not found."),
            BlobInvalidKey invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_key", invalid.Message),
            BlobIoFailure io => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", io.Message),
        };
    }

    private IResult Download(Stream stream, string contentType, ObjectInfo meta)
    {
        try
        {
            ObjectHttp.SetSecurityHeaders(HttpContext.Response, meta, contentType, HttpContext.Request);
            return Results.File(
                stream,
                contentType,
                fileDownloadName: null,
                lastModified: meta.UpdatedAt,
                entityTag: ObjectHttp.EntityTag(meta),
                enableRangeProcessing: true);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    public static string SafeFileName(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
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
