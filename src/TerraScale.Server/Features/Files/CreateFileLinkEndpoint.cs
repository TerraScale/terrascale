using System.ComponentModel;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Files;

public sealed record CreateFileLinkRequest(
    [property: Description("GET for a download, which also allows HEAD, or PUT for an upload.")] string Method,
    [property: Description("The one object key the link works for.")] string Key,
    [property: Description("Seconds until the link stops working, 1 to 3600. Default 300.")] int? ExpiresIn = null,
    [property: Description("Upload only: the Content-Type the upload must send.")] string? ContentType = null,
    [property: Description("Upload only: the largest body the link accepts, in bytes.")] long? MaxBytes = null,
    [property: Description("Upload only: refuse the upload with 412 when the object already exists.")] bool CreateOnly = false);

public sealed record FileLinkResponse(
    string Url,
    string Method,
    [property: Description("Headers the request must send.")] IReadOnlyDictionary<string, string> Headers,
    DateTimeOffset ExpiresAt);

public sealed class CreateFileLinkEndpoint(
    RequestAuth auth, FileCatalogStore catalog, FileLinks links, ServerConfig config, SecurityConfig security, TimeProvider timeProvider)
    : Endpoint<CreateFileLinkRequest, IResult>
{
    private const int DefaultSeconds = 300;
    private const int MaxSeconds = 3600;
    private const string HostedUrl = "https://terrascale.tech";
    private const string HostedFilesUrl = "https://files.terrascale.tech";

    public override void Configure()
    {
        Post("/projects/{projectId}/buckets/{bucket}/links");
        Alias("/buckets/{bucket}/links");
        Alias("/tenants/{tenantId}/buckets/{bucket}/links");
        Alias("/projects/{projectId}/tenants/{tenantId}/buckets/{bucket}/links");
        AuthenticateInHandler();
        Tags("Files");
        Metadata(FileRouteMetadata.Instance);
        Summary("Create signed link");
        Description("Creates a short-lived link with which a browser downloads or uploads one object directly, without an API key. The link is limited to one method, key and time, and for uploads to a content type and size. It stops working when the API key that made it is revoked, rotated or changed. Requires an API key with the read scope for GET and the write scope for PUT.");
        Produces<FileLinkResponse>(StatusCodes.Status201Created);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    public override async ValueTask<IResult> HandleAsync(CreateFileLinkRequest request, CancellationToken cancellationToken)
    {
        var access = await auth.AuthorizeFilesAsync(HttpContext, DatabaseAccess.RouteValue(HttpContext, "projectId"), cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedProjectAccess granted => await CreateAsync(granted.Project.Id, request, cancellationToken),
        };
    }

    private async ValueTask<IResult> CreateAsync(string projectId, CreateFileLinkRequest request, CancellationToken cancellationToken)
    {
        if (await auth.ResolveCallerAsync(HttpContext, cancellationToken) is not AuthenticatedApiKey key)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, "api_key_required", "Signed links are made with an API key, so that revoking the key also stops its links.");
        }

        if (Invalid(request) is { } invalid) { return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", invalid); }
        if (ObjectKeys.Validate(request.Key) is InvalidObjectKey badKey) { return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_key", badKey.Message); }

        var now = timeProvider.GetUtcNow();
        var upload = IsUpload(request);
        var bucketName = DatabaseAccess.RouteValue(HttpContext, "bucket");
        var expiresAt = now.ToUnixTimeSeconds() + (request.ExpiresIn ?? DefaultSeconds);
        var claims = new FileLinkClaims(
            projectId, bucketName, request.Key, upload ? HttpMethods.Put : HttpMethods.Get, now.ToUnixTimeMilliseconds(), expiresAt, key.KeyId,
            request.ContentType is null ? null : ObjectContentTypes.Normalize(request.ContentType), request.MaxBytes, request.CreateOnly, FileScope.TenantId(HttpContext));
        if ((key.Scopes & claims.Scope) != claims.Scope)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, "insufficient_scope", $"This API key lacks the '{(upload ? "files:write" : "files:read")}' scope required for this link.");
        }

        return await catalog.GetBucketByNameAsync(projectId, FileScope.Bucket(HttpContext, bucketName), cancellationToken) switch
        {
            FileBucketRecord => Created(claims),
            FileCatalogNotFound missing => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "bucket_not_found", missing.Message),
            FileCatalogStorageError failure => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", failure.Message),
        };
    }

    private IResult Created(FileLinkClaims claims)
    {
        var request = HttpContext.Request;
        var publicUrl = config.PublicUrl.TrimEnd('/');
        var origin = ServerConfig.IsLoopbackUrl(publicUrl) ? $"{request.Scheme}://{request.Host.Value}"
            : string.Equals(publicUrl, HostedUrl, StringComparison.OrdinalIgnoreCase) ? HostedFilesUrl
            : publicUrl;
        var path = string.Join('/', claims.Key.Split('/').Select(Uri.EscapeDataString));
        var tenantPath = claims.TenantId is { } tenantId ? $"/tenants/{Uri.EscapeDataString(tenantId)}" : string.Empty;
        var url = $"{origin}/projects/{Uri.EscapeDataString(claims.ProjectId)}{tenantPath}/buckets/{Uri.EscapeDataString(claims.Bucket)}/objects/{path}?{FileLinks.QueryKey}={links.Sign(claims)}";
        var headers = new Dictionary<string, string>(StringComparer.Ordinal);
        if (claims.ContentType is { } contentType) { headers["Content-Type"] = contentType; }
        HttpContext.Response.Headers.CacheControl = "no-store";
        return Results.Json(new FileLinkResponse(url, claims.Method, headers, DateTimeOffset.FromUnixTimeSeconds(claims.ExpiresAt)), ServerJson.Options, statusCode: StatusCodes.Status201Created);
    }

    private static bool IsUpload(CreateFileLinkRequest request) => string.Equals(request.Method, HttpMethods.Put, StringComparison.OrdinalIgnoreCase);

    private string? Invalid(CreateFileLinkRequest request)
    {
        var upload = IsUpload(request);
        if (!upload && !string.Equals(request.Method, HttpMethods.Get, StringComparison.OrdinalIgnoreCase)) { return "method must be GET or PUT."; }
        if (request.ExpiresIn is < 1 or > MaxSeconds) { return $"expiresIn must be between 1 and {MaxSeconds} seconds."; }
        if (!upload && (request.ContentType is not null || request.MaxBytes is not null || request.CreateOnly)) { return "contentType, maxBytes and createOnly are for uploads only."; }
        if (request.MaxBytes is { } most && (most < 1 || most > security.MaxObjectBytes)) { return $"maxBytes must be between 1 and {security.MaxObjectBytes}."; }
        return request.ContentType is { } type && string.Equals(ObjectContentTypes.Normalize(type), ObjectContentTypes.Default, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(type, ObjectContentTypes.Default, StringComparison.OrdinalIgnoreCase)
                ? "contentType is not a valid media type."
                : null;
    }
}
