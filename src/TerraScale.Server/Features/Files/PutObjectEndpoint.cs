using Microsoft.AspNetCore.Http.Features;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Files;

public sealed class PutObjectEndpoint(
    RequestAuth auth,
    FileCatalogStore catalog,
    ObjectUploader uploader,
    SecurityConfig security) : EndpointWithoutRequest<IResult>
{
    public const long BodyLimitHeadroomBytes = 1024L * 1024L;

    public override void Configure()
    {
        Put("/projects/{projectId}/buckets/{bucket}/objects/{*key}");
        Alias("/buckets/{bucket}/objects/{*key}");
        Alias("/tenants/{tenantId}/buckets/{bucket}/objects/{*key}");
        Alias("/projects/{projectId}/tenants/{tenantId}/buckets/{bucket}/objects/{*key}");
        AuthenticateInHandler();
        Tags("Files");
        Metadata(FileRouteMetadata.Instance);
        Summary("Upload object");
        Description("Uploads or replaces an object; the raw request body is stored with its Content-Type. Requires the write scope for API keys. API keys may omit /projects/{projectId}; the project is inferred from the key.");
        Produces<ObjectInfo>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status402PaymentRequired);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status412PreconditionFailed);
        Produces<ApiError>(StatusCodes.Status413PayloadTooLarge);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        RaiseBodyLimit(HttpContext, security.MaxObjectBytes);
        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var bucketName = DatabaseAccess.RouteValue(HttpContext, "bucket");
        var validated = ObjectLookup.ValidateKey(HttpContext, DatabaseAccess.RouteValue(HttpContext, "key"));
        return validated switch
        {
            InvalidObjectKey invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_key", invalid.Message),
            ValidObjectKey key => await AuthorizeAsync(projectId, bucketName, key.Value, cancellationToken),
        };
    }

    public static void RaiseBodyLimit(HttpContext context, long maxObjectBytes)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } feature)
        {
            feature.MaxRequestBodySize = maxObjectBytes > long.MaxValue - BodyLimitHeadroomBytes
                ? long.MaxValue
                : maxObjectBytes + BodyLimitHeadroomBytes;
        }
    }

    private async ValueTask<IResult> AuthorizeAsync(string projectId, string bucketName, string key, CancellationToken cancellationToken)
    {
        var access = await auth.AuthorizeFilesAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedProjectAccess granted => await ResolveBucketAsync(granted.Project, FileScope.Bucket(HttpContext, bucketName), key, cancellationToken),
        };
    }

    private async ValueTask<IResult> ResolveBucketAsync(ProjectInfo project, string bucketName, string key, CancellationToken cancellationToken)
    {
        var link = FileLinks.Applied(HttpContext);
        var maxBytes = Math.Min(link?.MaxBytes ?? long.MaxValue, security.MaxObjectBytes);
        if (HttpContext.Request.ContentLength is { } declared && declared > maxBytes)
        {
            return ObjectUploader.TooLarge(maxBytes);
        }

        if (link?.ContentType is { } required && !string.Equals(ObjectContentTypes.Normalize(HttpContext.Request.ContentType), required, StringComparison.OrdinalIgnoreCase))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "link_content_type", $"This link accepts only Content-Type {required}.");
        }

        var conditions = ObjectHttp.WriteConditions(HttpContext.Request);
        if (link is { CreateOnly: true }) { conditions = conditions with { IfNoneMatch = "*" }; }

        var lookup = await catalog.GetBucketAndObjectAsync(project.Id, bucketName, key, cancellationToken);
        return lookup switch
        {
            CatalogUploadTarget found => await CheckPriorAndQuotaAsync(
                new UploadTarget(project, found.Bucket, key, conditions),
                found.ExistingObject,
                maxBytes,
                cancellationToken),
            FileCatalogNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "bucket_not_found", nf.Message),
            FileCatalogStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private ValueTask<IResult> CheckPriorAndQuotaAsync(UploadTarget target, ObjectInfo? existing, long maxBytes, CancellationToken cancellationToken)
    {
        if (ObjectHttp.FailsWritePrecondition(target.Conditions, existing?.Sha256, existing?.UpdatedAt ?? default))
        {
            return ValueTask.FromResult(ObjectUploader.PreconditionFailed(target.Key));
        }

        var request = HttpContext.Request;
        return uploader.StoreAsync(HttpContext, target, new UploadSource(request.Body, request.ContentType, request.ContentLength, maxBytes), existing?.SizeBytes ?? 0L, cancellationToken);
    }
}
