using System.Globalization;
using Microsoft.AspNetCore.Http.Features;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Files;

public sealed class PutObjectEndpoint(
    RequestAuth auth,
    SystemStore systemStore,
    TieredBlobStore blobs,
    FileBlobStore local,
    BillingStore billingStore,
    SecurityConfig security,
    PlatformEventBus events,
    TimeProvider timeProvider,
    ILogger<PutObjectEndpoint> logger) : EndpointWithoutRequest<IResult>
{
    public const long BodyLimitHeadroomBytes = 1024L * 1024L;

    private readonly record struct QuotaWindow(string Resource, string PlanSlug, long Limit, long Used);

    public override void Configure()
    {
        Put("/projects/{projectId}/buckets/{bucket}/objects/{*key}");
        Alias("/buckets/{bucket}/objects/{*key}");
        AuthenticateInHandler();
        Tags("Files");
        Summary("Upload object");
        Description("Uploads or replaces an object; the raw request body is stored with its Content-Type. Requires the write scope for API keys. API keys may omit /projects/{projectId}; the project is inferred from the key.");
        Produces<ObjectInfo>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status402PaymentRequired);
        Produces<ApiError>(StatusCodes.Status412PreconditionFailed);
        Produces<ApiError>(StatusCodes.Status413PayloadTooLarge);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        RaiseBodyLimit(HttpContext, security.MaxObjectBytes);
        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var bucketName = DatabaseAccess.RouteValue(HttpContext, "bucket");
        var validated = ObjectKeys.HasDotSegments(HttpContext.Features.Get<IHttpRequestFeature>()?.RawTarget)
            ? new InvalidObjectKey("Object key must not contain empty, '.' or '..' path segments.")
            : ObjectKeys.Validate(DatabaseAccess.RouteValue(HttpContext, "key"));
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
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedProjectAccess granted => await ResolveBucketAsync(granted.Project, bucketName, key, cancellationToken),
        };
    }

    private async ValueTask<IResult> ResolveBucketAsync(ProjectInfo project, string bucketName, string key, CancellationToken cancellationToken)
    {
        if (HttpContext.Request.ContentLength is { } declared && declared > security.MaxObjectBytes)
        {
            return TooLarge(security.MaxObjectBytes);
        }

        var bucket = await systemStore.GetBucketByNameAsync(project.Id, bucketName, cancellationToken);
        return bucket switch
        {
            BucketInfo info => await ResolvePriorAsync(new ObjectUploadTarget(project, info, key, ObjectHttp.IsCreateOnly(HttpContext.Request)), cancellationToken),
            SystemNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "bucket_not_found", nf.Message),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private async ValueTask<IResult> ResolvePriorAsync(ObjectUploadTarget target, CancellationToken cancellationToken)
    {
        var prior = await systemStore.GetObjectMetadataAsync(target.Bucket.Id, target.Key, cancellationToken);
        return prior switch
        {
            ObjectInfo when target.CreateOnly => ObjectUploadWriter.PreconditionFailed(target.Key),
            ObjectInfo existing => await CheckQuotaAsync(target, existing.SizeBytes, cancellationToken),
            SystemNotFound => await CheckQuotaAsync(target, 0L, cancellationToken),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private async ValueTask<IResult> CheckQuotaAsync(ObjectUploadTarget target, long priorBytes, CancellationToken cancellationToken)
    {
        var quota = await billingStore.CheckStorageQuotaAsync(target.Project.OwnerId, cancellationToken);
        return quota switch
        {
            QuotaAvailable available => await ReserveAsync(
                target,
                priorBytes,
                new QuotaWindow(available.Resource, available.PlanSlug, available.Limit, available.Used),
                cancellationToken),
            PlanLimitExceeded exceeded => await ReserveAsync(
                target,
                priorBytes,
                new QuotaWindow(exceeded.Resource, exceeded.PlanSlug, exceeded.Limit, exceeded.Used),
                cancellationToken),
            BillingStorageError s => PlanQuotaHttp.StorageFailure(s),
        };
    }

    private async ValueTask<IResult> ReserveAsync(ObjectUploadTarget target, long priorBytes, QuotaWindow window, CancellationToken cancellationToken)
    {
        var remaining = Math.Max(0L, window.Limit - window.Used + priorBytes);
        var declared = HttpContext.Request.ContentLength;
        if (declared is { } length && length > remaining)
        {
            return PlanQuotaHttp.Exceeded(new PlanLimitExceeded(window.Resource, window.PlanSlug, window.Limit, window.Used + length));
        }

        var reserveBytes = declared ?? Math.Min(security.MaxObjectBytes, remaining);
        var reserved = await billingStore.ReserveStorageAsync(target.Project.OwnerId, reserveBytes, priorBytes, cancellationToken);
        return reserved switch
        {
            StorageReservation reservation => await UploadAsync(target, reservation, window, cancellationToken),
            PlanLimitExceeded exceeded => PlanQuotaHttp.Exceeded(exceeded),
            BillingStorageError s => PlanQuotaHttp.StorageFailure(s),
        };
    }

    private async ValueTask<IResult> UploadAsync(
        ObjectUploadTarget target,
        StorageReservation reservation,
        QuotaWindow window,
        CancellationToken cancellationToken)
    {
        using (reservation)
        {
            var cap = Math.Min(security.MaxObjectBytes, reservation.Bytes);
            var contentType = ObjectContentTypes.Normalize(HttpContext.Request.ContentType);
            var staged = await local.StageAsync(
                target.Project.Id,
                target.Bucket.Name,
                target.Key,
                HttpContext.Request.Body,
                cap,
                cancellationToken);
            return staged switch
            {
                StagedBlob blob => await CommitAsync(target, blob, contentType, cancellationToken),
                BlobTooLarge when cap < security.MaxObjectBytes =>
                    PlanQuotaHttp.Exceeded(new PlanLimitExceeded(window.Resource, window.PlanSlug, window.Limit, window.Limit)),
                BlobTooLarge => TooLarge(security.MaxObjectBytes),
                BlobInvalidKey invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_key", invalid.Message),
                BlobIoFailure io => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", io.Message),
            };
        }
    }

    private async ValueTask<IResult> CommitAsync(ObjectUploadTarget target, StagedBlob blob, string contentType, CancellationToken cancellationToken)
    {
        var writer = new ObjectUploadWriter(systemStore, blobs, local, logger);
        var committed = await writer.CommitAsync(target, blob, contentType, cancellationToken);
        return committed switch
        {
            ObjectInfo info => Uploaded(target, info),
            ObjectUploadRejected rejected => rejected.Result,
        };
    }

    private IResult Uploaded(ObjectUploadTarget target, ObjectInfo info)
    {
        ObjectHttp.SetValidators(HttpContext.Response, info);
        events.Publish(new FileUploadedEvent(target.Project.Id, target.Bucket.Name, info.Key, info.SizeBytes, timeProvider.GetUtcNow()));
        return Results.Json(info, ServerJson.Options);
    }

    private static IResult TooLarge(long maxBytes) =>
        RequestAuth.ErrorResult(
            StatusCodes.Status413PayloadTooLarge,
            "object_too_large",
            string.Create(CultureInfo.InvariantCulture, $"Objects may be at most {maxBytes} bytes."));
}
