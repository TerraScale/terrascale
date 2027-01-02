using System.Globalization;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Files;

public readonly record struct UploadTarget(ProjectInfo Project, FileBucketRecord Bucket, string Key, ObjectWriteConditions Conditions);

public readonly record struct UploadSource(Stream Body, string? ContentType, long? Length, long MaxBytes);

public sealed class ObjectUploader(FileObjectService files, BillingStore billingStore, PlatformEventBus events, TimeProvider timeProvider)
{
    private readonly record struct QuotaWindow(string Resource, string PlanSlug, long Limit, long Used);

    public async ValueTask<IResult> StoreAsync(HttpContext context, UploadTarget target, UploadSource source, long priorBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (PlatformIdentity.IsPlatformProject(target.Project.Id))
        {
            return await UploadUnmeteredAsync(context, target, source, cancellationToken);
        }

        var declared = source.Length;
        var reserved = await billingStore.ReserveUploadStorageAsync(
            target.Project.OwnerId,
            target.Project.Id,
            declared,
            source.MaxBytes,
            QuotaReservingStream.SliceBytes,
            priorBytes,
            cancellationToken);
        return reserved switch
        {
            UploadStorageReservation granted => await UploadAsync(
                context,
                target,
                source,
                granted.Reservation,
                declared is null,
                new QuotaWindow(granted.Resource, granted.PlanSlug, granted.Limit, granted.Used),
                cancellationToken),
            PlanLimitExceeded exceeded => PlanQuotaHttp.Exceeded(billingStore.MarkAssignedPlan(target.Project.OwnerId, target.Project.Id, exceeded)),
            BillingStorageError s => PlanQuotaHttp.StorageFailure(s),
        };
    }

    private async ValueTask<IResult> UploadUnmeteredAsync(HttpContext context, UploadTarget target, UploadSource source, CancellationToken cancellationToken)
    {
        await using var abortStream = new ClientAbortDetectingStream(source.Body, leaveOpen: true);
        try
        {
            var contentType = ObjectContentTypes.Normalize(source.ContentType);
            var uploaded = await files.UploadStreamAsync(
                target.Project.Id,
                target.Bucket,
                target.Key,
                abortStream,
                contentType,
                source.Length,
                source.MaxBytes,
                target.Conditions,
                replacementBytes: 0L,
                cancellationToken);
            return uploaded switch
            {
                FileObjectRecord rec => Uploaded(context, target, rec.ToObjectInfo()),
                FileBlobTooLarge => TooLarge(source.MaxBytes),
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
        HttpContext context,
        UploadTarget target,
        UploadSource source,
        StorageReservation reservation,
        bool isChunked,
        QuotaWindow window,
        CancellationToken cancellationToken)
    {
        await using var abortStream = new ClientAbortDetectingStream(source.Body, leaveOpen: true);
        QuotaReservingStream? quotaStream = null;
        Stream body = abortStream;
        if (isChunked)
        {
            quotaStream = new QuotaReservingStream(
                abortStream,
                billingStore,
                target.Project.OwnerId,
                target.Project.Id,
                source.MaxBytes,
                reservation,
                leaveOpen: true);
            body = quotaStream;
        }

        try
        {
            var cap = isChunked ? source.MaxBytes : Math.Min(source.MaxBytes, reservation.Bytes);
            var contentType = ObjectContentTypes.Normalize(source.ContentType);
            var uploaded = await files.UploadStreamAsync(
                target.Project.Id,
                target.Bucket,
                target.Key,
                body,
                contentType,
                source.Length,
                cap,
                target.Conditions,
                reservation.ReplacementBytes,
                cancellationToken);
            return uploaded switch
            {
                FileObjectRecord rec => Uploaded(context, target, rec.ToObjectInfo()),
                FileBlobTooLarge when !isChunked && cap < source.MaxBytes =>
                    PlanQuotaHttp.Exceeded(billingStore.MarkAssignedPlan(target.Project.OwnerId, target.Project.Id, new PlanLimitExceeded(window.Resource, window.PlanSlug, window.Limit, window.Limit))),
                FileBlobTooLarge => TooLarge(source.MaxBytes),
                FileCatalogConflict conflict => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "conflict", conflict.Message),
                FileBlobPreconditionFailed failed => PreconditionFailed(failed.Key),
                FileBlobInvalidKey invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_key", invalid.Message),
                FileBlobNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "bucket_not_found", nf.Key),
                FileBlobIoFailure io => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", io.Message),
            };
        }
        catch (StorageLimitExceededException ex)
        {
            return PlanQuotaHttp.Exceeded(billingStore.MarkAssignedPlan(target.Project.OwnerId, target.Project.Id, ex.Exceeded));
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

    private IResult Uploaded(HttpContext context, UploadTarget target, ObjectInfo info)
    {
        ObjectHttp.SetValidators(context.Response, info);
        events.Publish(new FileUploadedEvent(target.Project.Id, FileCatalogStore.LogicalBucketName(target.Bucket.Name), info.Key, info.SizeBytes, timeProvider.GetUtcNow(), FileScope.TenantId(context)));
        return Results.Json(info, ServerJson.Options);
    }

    public static IResult PreconditionFailed(string key) =>
        RequestAuth.ErrorResult(
            StatusCodes.Status412PreconditionFailed,
            "precondition_failed",
            $"Precondition failed for object '{key}'.");

    public static IResult TooLarge(long maxBytes) =>
        RequestAuth.ErrorResult(
            StatusCodes.Status413PayloadTooLarge,
            "object_too_large",
            string.Create(CultureInfo.InvariantCulture, $"Objects may be at most {maxBytes} bytes."));
}
