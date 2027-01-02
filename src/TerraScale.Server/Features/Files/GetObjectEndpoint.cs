using System.Globalization;
using System.Text;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;
using TerraScale.Storage;

namespace TerraScale.Server.Features.Files;

public sealed class GetObjectEndpoint(
    RequestAuth auth,
    FileCatalogStore catalog,
    FileObjectService files,
    ReplicatedBlobSync blobSync) : EndpointWithoutRequest<IResult>
{
    private const int MaxFileNameLength = 120;

    public override void Configure()
    {
        Get("/projects/{projectId}/buckets/{bucket}/objects/{*key}");
        Alias("/buckets/{bucket}/objects/{*key}");
        Alias("/tenants/{tenantId}/buckets/{bucket}/objects/{*key}");
        Alias("/projects/{projectId}/tenants/{tenantId}/buckets/{bucket}/objects/{*key}");
        AuthenticateInHandler();
        Tags("Files");
        Metadata(FileRouteMetadata.Instance);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Summary("Download object");
        Description("Streams an object's bytes with ETag, Last-Modified and Range support. Requires the read scope for API keys. API keys may omit /projects/{projectId}; the project is inferred from the key.");
        Produces(StatusCodes.Status200OK);
        Produces(StatusCodes.Status206PartialContent);
        Produces(StatusCodes.Status304NotModified);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces(StatusCodes.Status412PreconditionFailed);
        Produces(StatusCodes.Status416RangeNotSatisfiable);
        Produces<ApiError>(StatusCodes.Status500InternalServerError);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var bucketName = DatabaseAccess.RouteValue(HttpContext, "bucket");
        return ObjectKeys.ValidateRequest(HttpContext) switch
        {
            InvalidObjectKey invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_key", invalid.Message),
            ValidObjectKey key => await AuthorizeAndReadAsync(projectId, bucketName, key.Value, cancellationToken),
        };
    }

    private async ValueTask<IResult> AuthorizeAndReadAsync(string projectId, string bucketName, string key, CancellationToken cancellationToken)
    {
        var access = await auth.AuthorizeFilesAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedProjectAccess granted => await ObjectLookup.ResolveObjectAsync(
                HttpContext,
                catalog,
                granted.Project.Id,
                FileScope.Bucket(HttpContext, bucketName),
                key,
                obj => ReadAsync(obj, cancellationToken),
                cancellationToken),
        };
    }

    private async ValueTask<IResult> ReadAsync(FileObjectRecord obj, CancellationToken cancellationToken)
    {
        var info = obj.ToObjectInfo();
        var contentType = ObjectContentTypes.Normalize(obj.ContentType);
        switch (ObjectHttp.EvaluatePreconditions(HttpContext.Request, info))
        {
            case PreconditionEvaluation.NotModified:
                ObjectHttp.SetValidators(HttpContext.Response, info);
                return Results.StatusCode(StatusCodes.Status304NotModified);
            case PreconditionEvaluation.PreconditionFailed:
                ObjectHttp.SetValidators(HttpContext.Response, info);
                return Results.StatusCode(StatusCodes.Status412PreconditionFailed);
            case PreconditionEvaluation.Proceed:
                break;
        }

        ByteRange? parsedRange = null;
        if (ObjectHttp.MatchesIfRange(HttpContext.Request, info)
            && !TryParseRange(HttpContext.Request, obj.SizeBytes, out parsedRange))
        {
            return RangeNotSatisfiable(obj.SizeBytes);
        }

        var opened = await files.OpenReadStreamAsync(obj, parsedRange, cancellationToken);
        var missingLocally = opened switch
        {
            FileBlobNotFound => true,
            FileDownloadStream => false,
            FileBlobRangeNotSatisfiable => false,
            FileBlobInvalidKey => false,
            FileBlobIoFailure => false,
        };
        if (!missingLocally)
        {
            return Respond(opened, obj, info, contentType, parsedRange is not null);
        }

        var fetched = await blobSync.FetchForReadAsync(obj, cancellationToken);
        return fetched switch
        {
            BlobFetched => Respond(await files.OpenReadStreamAsync(obj, parsedRange, cancellationToken), obj, info, contentType, parsedRange is not null),
            BlobFetchPending pending => FetchPending(obj.Key, pending.RetryAfterSeconds),
            BlobFetchFailed failed => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", failed.Reason),
        };
    }

    private IResult Respond(FileStreamReadOutcome readable, FileObjectRecord obj, ObjectInfo info, string contentType, bool ranged) =>
        readable switch
        {
            FileDownloadStream download => Download(download, info, contentType, ranged),
            FileBlobNotFound => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", $"The bytes of object '{obj.Key}' are missing."),
            FileBlobRangeNotSatisfiable r => RangeNotSatisfiable(r.TotalLength),
            FileBlobInvalidKey invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_key", invalid.Message),
            FileBlobIoFailure io => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", io.Message),
        };

    private IResult FetchPending(string key, int retryAfterSeconds)
    {
        HttpContext.Response.Headers.RetryAfter = retryAfterSeconds.ToString(CultureInfo.InvariantCulture);
        return RequestAuth.ErrorResult(StatusCodes.Status503ServiceUnavailable, "object_storage_unavailable", $"The bytes of object '{key}' are being copied from another region; retry shortly.");
    }

    private IResult Download(FileDownloadStream download, ObjectInfo info, string contentType, bool enableRangeProcessing)
    {
        if (download.LocalFilePath is not null)
        {
            return new StreamingObjectResult(download, info, contentType);
        }

        if (download.IsSeekableLocal)
        {
            try
            {
                ObjectHttp.SetSecurityHeaders(HttpContext.Response, info, contentType, HttpContext.Request);
                if (!enableRangeProcessing)
                {
                    HttpContext.Response.Headers.AcceptRanges = "bytes";
                }

                return Results.File(
                    download.Content,
                    contentType,
                    fileDownloadName: null,
                    lastModified: info.UpdatedAt,
                    entityTag: ObjectHttp.EntityTag(info),
                    enableRangeProcessing: enableRangeProcessing);
            }
            catch
            {
                download.Content.Dispose();
                throw;
            }
        }

        return new StreamingObjectResult(download, info, contentType);
    }

    private IResult RangeNotSatisfiable(long totalLength)
    {
        HttpContext.Response.Headers.ContentRange = string.Create(CultureInfo.InvariantCulture, $"bytes */{totalLength}");
        return Results.StatusCode(StatusCodes.Status416RangeNotSatisfiable);
    }

    private static bool TryParseRange(HttpRequest request, long totalLength, out ByteRange? range)
    {
        range = null;
        var values = request.Headers.Range;
        if (values.Count == 0 || values.Count > 1)
        {
            return true;
        }

        var span = values[0].AsSpan().Trim();
        if (span.IsEmpty || !span.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var spec = span[6..].Trim();
        if (spec.IsEmpty || spec.Contains(','))
        {
            return true;
        }

        var dash = spec.IndexOf('-');
        if (dash < 0)
        {
            return true;
        }

        var startSpan = spec[..dash].Trim();
        var endSpan = spec[(dash + 1)..].Trim();
        if (startSpan.IsEmpty && endSpan.IsEmpty)
        {
            return true;
        }

        if (startSpan.IsEmpty)
        {
            if (!long.TryParse(endSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var suffix))
            {
                return true;
            }

            if (suffix <= 0 || totalLength <= 0)
            {
                return false;
            }

            var start = suffix >= totalLength ? 0L : totalLength - suffix;
            range = new ByteRange(start, totalLength - 1);
            return true;
        }

        if (!long.TryParse(startSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedStart))
        {
            return true;
        }

        if (endSpan.IsEmpty)
        {
            if (totalLength <= 0 || parsedStart >= totalLength)
            {
                return false;
            }

            range = new ByteRange(parsedStart, totalLength - 1);
            return true;
        }

        if (!long.TryParse(endSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedEnd))
        {
            return true;
        }

        if (parsedStart > parsedEnd || totalLength <= 0 || parsedStart >= totalLength)
        {
            return false;
        }

        var effectiveEnd = Math.Min(parsedEnd, totalLength - 1);
        range = new ByteRange(parsedStart, effectiveEnd);
        return true;
    }

    public static string SafeFileName(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var lastSlash = key.LastIndexOf('/');
        var nameSpan = lastSlash >= 0 ? key.AsSpan(lastSlash + 1) : key.AsSpan();
        if (nameSpan.Length > 0
            && nameSpan.Length <= MaxFileNameLength
            && nameSpan[0] != '.'
            && nameSpan[^1] != '.')
        {
            var allSafe = true;
            for (var i = 0; i < nameSpan.Length; i++)
            {
                var ch = nameSpan[i];
                if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('.' or '-' or '_'))
                {
                    allSafe = false;
                    break;
                }
            }

            if (allSafe)
            {
                return lastSlash >= 0 ? nameSpan.ToString() : key;
            }
        }

        var builder = new StringBuilder(Math.Min(nameSpan.Length, MaxFileNameLength));
        for (var i = 0; i < nameSpan.Length && builder.Length < MaxFileNameLength; i++)
        {
            var ch = nameSpan[i];
            builder.Append(char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '_' ? ch : '_');
        }

        var sanitized = builder.ToString().Trim('.');
        return sanitized.Length > 0 ? sanitized : "download";
    }
}
