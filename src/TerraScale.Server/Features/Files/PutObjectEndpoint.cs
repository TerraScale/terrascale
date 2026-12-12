using System.Globalization;
using Microsoft.AspNetCore.Http.Features;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Files;

public sealed class PutObjectEndpoint(
    RequestAuth auth,
    FileCatalogStore catalog,
    FileObjectService files,
    BillingStore billingStore,
    SecurityConfig security,
    PlatformEventBus events,
    TimeProvider timeProvider) : EndpointWithoutRequest<IResult>
{
    public const long BodyLimitHeadroomBytes = 1024L * 1024L;

    private readonly record struct QuotaWindow(string Resource, string PlanSlug, long Limit, long Used);

    private readonly record struct UploadTarget(ProjectInfo Project, FileBucketRecord Bucket, string Key, bool CreateOnly);

    public override void Configure()
    {
        Put("/projects/{projectId}/buckets/{bucket}/objects/{*key}");
        Alias("/buckets/{bucket}/objects/{*key}");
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

        var lookup = await catalog.GetBucketAndObjectAsync(project.Id, bucketName, key, cancellationToken);
        return lookup switch
        {
            CatalogUploadTarget found => await CheckPriorAndQuotaAsync(
                new UploadTarget(project, found.Bucket, key, ObjectHttp.IsCreateOnly(HttpContext.Request)),
                found.ExistingObject,
                cancellationToken),
            FileCatalogNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "bucket_not_found", nf.Message),
            FileCatalogStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private ValueTask<IResult> CheckPriorAndQuotaAsync(UploadTarget target, ObjectInfo? existing, CancellationToken cancellationToken)
    {
        if (ObjectHttp.FailsWritePrecondition(HttpContext.Request, existing))
        {
            return ValueTask.FromResult(RequestAuth.ErrorResult(
                StatusCodes.Status412PreconditionFailed,
                "precondition_failed",
                $"Precondition failed for object '{target.Key}'."));
        }

        return existing is not null
            ? target.CreateOnly
                ? ValueTask.FromResult(PreconditionFailed(target.Key))
                : ReserveAsync(target, existing.SizeBytes, cancellationToken)
            : ReserveAsync(target, 0L, cancellationToken);
    }

    private async ValueTask<IResult> ReserveAsync(UploadTarget target, long priorBytes, CancellationToken cancellationToken)
    {
        if (PlatformIdentity.IsPlatformProject(target.Project.Id))
        {
            return await UploadUnmeteredAsync(target, cancellationToken);
        }

        var declared = HttpContext.Request.ContentLength;
        var reserved = await billingStore.ReserveUploadStorageAsync(
            target.Project.OwnerId,
            declared,
            security.MaxObjectBytes,
            QuotaReservingStream.SliceBytes,
            priorBytes,
            cancellationToken);
        return reserved switch
        {
            UploadStorageReservation granted => await UploadAsync(
                target,
                granted.Reservation,
                declared is null,
                new QuotaWindow(granted.Resource, granted.PlanSlug, granted.Limit, granted.Used),
                cancellationToken),
            PlanLimitExceeded exceeded => PlanQuotaHttp.Exceeded(exceeded),
            BillingStorageError s => PlanQuotaHttp.StorageFailure(s),
        };
    }

    private async ValueTask<IResult> UploadUnmeteredAsync(UploadTarget target, CancellationToken cancellationToken)
    {
        await using var abortStream = new ClientAbortDetectingStream(HttpContext.Request.Body, leaveOpen: true);
        try
        {
            var contentType = ObjectContentTypes.Normalize(HttpContext.Request.ContentType);
            var uploaded = await files.UploadStreamAsync(
                target.Project.Id,
                target.Bucket,
                target.Key,
                abortStream,
                contentType,
                HttpContext.Request.ContentLength,
                security.MaxObjectBytes,
                target.CreateOnly,
                replacementBytes: 0L,
                cancellationToken);
            return uploaded switch
            {
                FileObjectRecord rec => Uploaded(target, rec.ToObjectInfo()),
                FileBlobTooLarge => TooLarge(security.MaxObjectBytes),
                FileCatalogConflict conflict => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "conflict", conflict.Message),
                FileBlobPreconditionFailed failed => PreconditionFailed(failed.Key),
                FileBlobInvalidKey invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_key", invalid.Message),
                FileBlobNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "bucket_not_found", nf.Key),
                FileBlobIoFailure io => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", io.Message),
            };
        }
        catch (ClientUploadAbortedException ex)
        {
            return RequestAuth.ErrorResult(
                ex.StatusCode,
                ex.StatusCode == StatusCodes.Status408RequestTimeout ? "request_timeout" : "client_disconnected",
                ex.Message);
        }
    }

    private async ValueTask<IResult> UploadAsync(
        UploadTarget target,
        StorageReservation reservation,
        bool isChunked,
        QuotaWindow window,
        CancellationToken cancellationToken)
    {
        await using var abortStream = new ClientAbortDetectingStream(HttpContext.Request.Body, leaveOpen: true);
        QuotaReservingStream? quotaStream = null;
        Stream body = abortStream;
        if (isChunked)
        {
            quotaStream = new QuotaReservingStream(
                abortStream,
                billingStore,
                target.Project.OwnerId,
                security.MaxObjectBytes,
                reservation,
                leaveOpen: true);
            body = quotaStream;
        }

        try
        {
            var cap = isChunked ? security.MaxObjectBytes : Math.Min(security.MaxObjectBytes, reservation.Bytes);
            var contentType = ObjectContentTypes.Normalize(HttpContext.Request.ContentType);
            var uploaded = await files.UploadStreamAsync(
                target.Project.Id,
                target.Bucket,
                target.Key,
                body,
                contentType,
                HttpContext.Request.ContentLength,
                cap,
                target.CreateOnly,
                reservation.ReplacementBytes,
                cancellationToken);
            return uploaded switch
            {
                FileObjectRecord rec => Uploaded(target, rec.ToObjectInfo()),
                FileBlobTooLarge when !isChunked && cap < security.MaxObjectBytes =>
                    PlanQuotaHttp.Exceeded(new PlanLimitExceeded(window.Resource, window.PlanSlug, window.Limit, window.Limit)),
                FileBlobTooLarge => TooLarge(security.MaxObjectBytes),
                FileCatalogConflict conflict => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "conflict", conflict.Message),
                FileBlobPreconditionFailed failed => PreconditionFailed(failed.Key),
                FileBlobInvalidKey invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_key", invalid.Message),
                FileBlobNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "bucket_not_found", nf.Key),
                FileBlobIoFailure io => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", io.Message),
            };
        }
        catch (StorageLimitExceededException ex)
        {
            return PlanQuotaHttp.Exceeded(ex.Exceeded);
        }
        catch (StorageReservationErrorException ex)
        {
            return PlanQuotaHttp.StorageFailure(ex.Error);
        }
        catch (ClientUploadAbortedException ex)
        {
            return RequestAuth.ErrorResult(
                ex.StatusCode,
                ex.StatusCode == StatusCodes.Status408RequestTimeout ? "request_timeout" : "client_disconnected",
                ex.Message);
        }
        finally
        {
            if (quotaStream is not null)
            {
                await quotaStream.DisposeAsync();
            }
            else
            {
                reservation.Dispose();
            }
        }
    }

    private IResult Uploaded(UploadTarget target, ObjectInfo info)
    {
        ObjectHttp.SetValidators(HttpContext.Response, info);
        events.Publish(new FileUploadedEvent(target.Project.Id, target.Bucket.Name, info.Key, info.SizeBytes, timeProvider.GetUtcNow()));
        return Results.Json(info, ServerJson.Options);
    }

    private static IResult PreconditionFailed(string key) =>
        RequestAuth.ErrorResult(
            StatusCodes.Status412PreconditionFailed,
            "precondition_failed",
            $"Object '{key}' already exists and If-None-Match: * was requested.");

    private static IResult TooLarge(long maxBytes) =>
        RequestAuth.ErrorResult(
            StatusCodes.Status413PayloadTooLarge,
            "object_too_large",
            string.Create(CultureInfo.InvariantCulture, $"Objects may be at most {maxBytes} bytes."));
}
