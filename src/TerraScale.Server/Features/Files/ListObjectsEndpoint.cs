using System.ComponentModel;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Files;

public sealed record ListObjectsRequest(
    [property: Description("Only list object keys that start with this prefix, e.g. invoices/2026/.")] string? Prefix = null,
    [property: Description(CursorPagination.LimitDescription)] int? Limit = null,
    [property: Description(CursorPagination.CursorDescription)] string? Cursor = null,
    [property: Description("Optional hierarchy delimiter, e.g. '/'.")] string? Delimiter = null);

public sealed class ListObjectsEndpoint(RequestAuth auth, FileCatalogStore catalog) : Endpoint<ListObjectsRequest, IResult>
{
    private const int MaxDelimiterLength = 64;

    public override void Configure()
    {
        Get("/projects/{projectId}/buckets/{bucket}/objects");
        Alias("/buckets/{bucket}/objects");
        AuthenticateInHandler();
        Tags("Files");
        Metadata(FileRouteMetadata.Instance);
        Summary("List objects");
        Description("Lists objects in a bucket, optionally under a key prefix, with limit/cursor paging. Requires the read scope for API keys. API keys may omit /projects/{projectId}; the project is inferred from the key.");
        Produces<ObjectListResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
    }

    public override async ValueTask<IResult> HandleAsync(ListObjectsRequest request, CancellationToken cancellationToken)
    {
        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var bucketName = DatabaseAccess.RouteValue(HttpContext, "bucket");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedProjectAccess granted => await ValidateAsync(granted.Project.Id, bucketName, request, cancellationToken),
        };
    }

    private async ValueTask<IResult> ValidateAsync(string projectId, string bucketName, ListObjectsRequest query, CancellationToken cancellationToken)
    {
        var prefix = ObjectKeys.ValidatePrefix(query.Prefix);
        var validPrefix = prefix switch
        {
            ValidObjectKey valid => valid.Value,
            InvalidObjectKey => null,
        };
        if (prefix is InvalidObjectKey invalidPrefix)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", invalidPrefix.Message);
        }

        if (query.Limit is < 1 or > CursorPagination.MaxLimit)
        {
            return RequestAuth.ErrorResult(
                StatusCodes.Status400BadRequest,
                "validation_error",
                $"limit must be an integer between 1 and {CursorPagination.MaxLimit}.");
        }

        if (query.Cursor is { Length: > 0 } && !FileCatalogStore.TryDecodeCursor(query.Cursor, out _, out _))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", "cursor is invalid.");
        }

        if (ValidateDelimiter(query.Delimiter) is { } delimiterError)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", delimiterError);
        }

        var limit = query.Limit ?? CursorPagination.DefaultLimit;
        var delimiter = query.Delimiter is { Length: > 0 } d ? d : null;
        return await ResolveAndListAsync(projectId, bucketName, validPrefix!, delimiter, limit, query.Cursor, cancellationToken);
    }

    private async ValueTask<IResult> ResolveAndListAsync(
        string projectId,
        string bucketName,
        string prefix,
        string? delimiter,
        int limit,
        string? cursor,
        CancellationToken cancellationToken)
    {
        var bucket = await catalog.GetBucketByNameAsync(projectId, bucketName, cancellationToken);
        return bucket switch
        {
            FileBucketRecord rec => await ListAsync(rec.Id, prefix, delimiter, limit, cursor, cancellationToken),
            FileCatalogNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "bucket_not_found", nf.Message),
            FileCatalogStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private async ValueTask<IResult> ListAsync(
        string bucketId,
        string prefix,
        string? delimiter,
        int limit,
        string? cursor,
        CancellationToken cancellationToken)
    {
        var res = await catalog.ListObjectsAsync(
            bucketId,
            prefix.Length > 0 ? prefix : null,
            delimiter,
            limit,
            cursor,
            cancellationToken);
        return res switch
        {
            FileObjectListPage listed => Results.Json(listed.ToObjectListResponse(includePrefixes: delimiter is not null), ServerJson.Options),
            FileCatalogStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private static string? ValidateDelimiter(string? delimiter)
    {
        if (delimiter is not { Length: > 0 })
        {
            return null;
        }

        if (delimiter.Length > MaxDelimiterLength)
        {
            return $"delimiter must be at most {MaxDelimiterLength} characters.";
        }

        foreach (var ch in delimiter)
        {
            if (char.IsControl(ch))
            {
                return "delimiter must not contain control characters.";
            }
        }

        return null;
    }
}
