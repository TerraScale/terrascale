using System.Globalization;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;
using TerraScale.Server.Infrastructure.ObjectStorage;

namespace TerraScale.Server.Features.Files;

public sealed class PutObjectEndpoint(
    RequestAuth auth,
    SystemStore systemStore,
    TieredBlobStore blobs,
    BillingStore billingStore,
    SecurityConfig security,
    PlatformEventBus events,
    TimeProvider timeProvider) : EndpointWithoutRequest<IResult>
{
    private readonly record struct UploadTarget(ProjectInfo Project, BucketInfo Bucket, string Key);

    public override void Configure()
    {
        Put("/projects/{projectId}/buckets/{bucket}/objects/{*key}");
        AuthenticateInHandler();
        Tags("Files");
        Produces<ObjectInfo>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status402PaymentRequired);
        Produces<ApiError>(StatusCodes.Status413PayloadTooLarge);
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
            AuthorizedProjectAccess granted => await ResolveAndWriteAsync(granted.Project, bucketName, key, cancellationToken),
        };
    }

    private async ValueTask<IResult> ResolveAndWriteAsync(ProjectInfo project, string bucketName, string key, CancellationToken cancellationToken)
    {
        if (HttpContext.Request.ContentLength is { } declared && declared > security.MaxObjectBytes)
        {
            return TooLarge(security.MaxObjectBytes);
        }

        var bucket = await systemStore.GetBucketByNameAsync(project.Id, bucketName, cancellationToken);
        return bucket switch
        {
            BucketInfo info => await CheckStorageAsync(new UploadTarget(project, info, key), cancellationToken),
            SystemNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "bucket_not_found", nf.Message),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private async ValueTask<IResult> CheckStorageAsync(UploadTarget target, CancellationToken cancellationToken)
    {
        var quota = await billingStore.CheckStorageQuotaAsync(target.Project.OwnerId, cancellationToken);
        return quota switch
        {
            QuotaAvailable available => await WriteAsync(target, available, cancellationToken),
            PlanLimitExceeded exceeded => PlanQuotaHttp.Exceeded(exceeded),
            BillingStorageError s => PlanQuotaHttp.StorageFailure(s),
        };
    }

    private async ValueTask<IResult> WriteAsync(UploadTarget target, QuotaAvailable storage, CancellationToken cancellationToken)
    {
        var remaining = Math.Max(0L, storage.Limit - storage.Used);
        if (HttpContext.Request.ContentLength is { } declared && declared > remaining)
        {
            return PlanQuotaHttp.Exceeded(new PlanLimitExceeded(storage.Resource, storage.PlanSlug, storage.Limit, storage.Used + declared));
        }

        var maxBytes = Math.Min(security.MaxObjectBytes, remaining);
        var contentType = ObjectContentTypes.Normalize(HttpContext.Request.ContentType);
        await using var body = new LimitedUploadStream(HttpContext.Request.Body, maxBytes);
        var written = await blobs.WriteAsync(target.Project.Id, target.Bucket.Name, target.Key, body, cancellationToken);
        return written switch
        {
            BlobWritten ok => await RecordMetaAsync(target, ok, contentType, cancellationToken),
            BlobIoFailure when body.Exceeded && maxBytes < security.MaxObjectBytes =>
                PlanQuotaHttp.Exceeded(new PlanLimitExceeded(storage.Resource, storage.PlanSlug, storage.Limit, storage.Limit)),
            BlobIoFailure when body.Exceeded => TooLarge(body.MaxBytes),
            BlobInvalidKey invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_key", invalid.Message),
            BlobIoFailure io => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", io.Message),
        };
    }

    private async ValueTask<IResult> RecordMetaAsync(UploadTarget target, BlobWritten ok, string contentType, CancellationToken cancellationToken)
    {
        var recorded = await systemStore.UpsertObjectMetadataAsync(target.Bucket.Id, ok.Key, contentType, ok.SizeBytes, ok.Sha256, cancellationToken);
        return recorded switch
        {
            ObjectInfo info => Uploaded(target, info),
            SystemStorageError s => await DiscardOrphanAsync(target, s),
        };
    }

    private async ValueTask<IResult> DiscardOrphanAsync(UploadTarget target, SystemStorageError failure)
    {
        var removed = await blobs.DeleteObjectAsync(target.Project.Id, target.Bucket.Name, target.Key, CancellationToken.None);
        var detail = removed switch
        {
            S3Deleted => failure.Message,
            S3Error error => $"{failure.Message} Removing the uploaded blob from object storage failed: {error.Code}.",
        };
        return RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", detail);
    }

    private IResult Uploaded(UploadTarget target, ObjectInfo info)
    {
        events.Publish(new FileUploadedEvent(target.Project.Id, target.Bucket.Name, info.Key, info.SizeBytes, timeProvider.GetUtcNow()));
        return Results.Json(info, ServerJson.Options);
    }

    private static IResult TooLarge(long maxBytes) =>
        RequestAuth.ErrorResult(
            StatusCodes.Status413PayloadTooLarge,
            "object_too_large",
            string.Create(CultureInfo.InvariantCulture, $"Objects may be at most {maxBytes} bytes."));
}
