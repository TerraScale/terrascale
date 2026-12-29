using Microsoft.Extensions.Primitives;
using TerraScale.Hosting;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Files;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Files;

public sealed record AppStoredUpload(
    string Key,
    long SizeBytes,
    string Sha256,
    string ContentType,
    FileObjectRecord Record);

public readonly union AppUploadOutcome(AppStoredUpload, HostFailure);

public sealed class AppUploadTarget(
    SystemStore system,
    BillingStore billing,
    FileCatalogStore catalog,
    FileObjectService files,
    PeerDiscovery discovery,
    PlatformEventBus events,
    TimeProvider timeProvider)
{
    public ValueTask<AppUploadOutcome> StoreAsync(
        AppInvocation invocation,
        string bucketBinding,
        string key,
        Stream content,
        string? contentType,
        long maxBytes,
        CancellationToken cancellationToken) =>
        StoreAsync(
            invocation,
            bucketBinding,
            key,
            content,
            contentType,
            maxBytes,
            declaredLength: null,
            conditions: default,
            cancellationToken);

    public async ValueTask<AppUploadOutcome> StoreAsync(
        AppInvocation invocation,
        string bucketBinding,
        string key,
        Stream content,
        string? contentType,
        long maxBytes,
        long? declaredLength,
        ObjectWriteConditions conditions,
        CancellationToken cancellationToken)
    {
        if (invocation is null || content is null || maxBytes <= 0)
        {
            return HostFailure.Invalid("Invalid upload request.");
        }

        if (declaredLength is { } declared && (declared < 0 || declared > maxBytes))
        {
            return declared < 0
                ? HostFailure.Invalid("Upload length must be non-negative.")
                : HostFailure.Limit("Object exceeds the allowed size.");
        }

        if (FilesModule.ResolveBucket(invocation, bucketBinding, write: true) is not { } resolved)
        {
            return FilesModule.BucketError(invocation, bucketBinding, write: true);
        }

        if (ObjectKeys.Validate(key) is InvalidObjectKey)
        {
            return HostFailure.Invalid("Invalid object key.");
        }

        try
        {
            if (!await AppBlobs.IsCatalogReadyAsync(catalog, discovery, cancellationToken).ConfigureAwait(false))
            {
                return HostFailure.Unavailable("File storage is unavailable.");
            }

            if (catalog.LocalWritesSealed)
            {
                return HostFailure.Unavailable("File storage is temporarily read-only.");
            }

            var targetOutcome = await catalog.GetBucketAndObjectAsync(resolved.ProjectId, resolved.BucketName, key, cancellationToken).ConfigureAwait(false);
            var target = targetOutcome switch
            {
                CatalogUploadTarget found => found,
                FileCatalogNotFound => default,
                FileCatalogStorageError => default,
            };
            if (targetOutcome is not CatalogUploadTarget)
            {
                return targetOutcome switch
                {
                    FileCatalogNotFound => HostFailure.Missing("Bucket not found."),
                    FileCatalogStorageError => HostFailure.Unavailable("File storage is unavailable."),
                    CatalogUploadTarget => HostFailure.Internal(),
                };
            }

            if (ObjectHttp.FailsWritePrecondition(conditions, target.ExistingObject?.Sha256, target.ExistingObject?.UpdatedAt ?? default))
            {
                return HostFailure.Precondition("Object precondition failed.");
            }

            var projectOutcome = await system.GetProjectAsync(resolved.ProjectId, cancellationToken).ConfigureAwait(false);
            var project = projectOutcome switch
            {
                ProjectInfo info => info,
                SystemNotFound => null,
                SystemStorageError => null,
            };
            if (project is null)
            {
                return projectOutcome switch
                {
                    SystemNotFound => HostFailure.Missing("Project not found."),
                    SystemStorageError => HostFailure.Unavailable("File storage is unavailable."),
                    ProjectInfo => HostFailure.Internal(),
                };
            }

            var reserved = await billing.ReserveUploadStorageAsync(
                project.OwnerId,
                resolved.ProjectId,
                declaredLength,
                maxBytes,
                QuotaReservingStream.SliceBytes,
                target.ExistingObject?.SizeBytes ?? 0L,
                cancellationToken).ConfigureAwait(false);
            return reserved switch
            {
                UploadStorageReservation granted => await UploadReservedAsync(
                    resolved.ProjectId,
                    project.OwnerId,
                    target.Bucket,
                    key,
                    content,
                    ObjectContentTypes.Normalize(contentType),
                    maxBytes,
                    declaredLength,
                    conditions,
                    granted.Reservation,
                    cancellationToken).ConfigureAwait(false),
                PlanLimitExceeded => HostFailure.Quota("Project storage quota exceeded."),
                BillingStorageError => HostFailure.Unavailable("File storage is unavailable."),
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return HostFailure.Timeout();
        }
    }

    private async ValueTask<AppUploadOutcome> UploadReservedAsync(
        string projectId,
        string ownerId,
        FileBucketRecord bucket,
        string key,
        Stream content,
        string contentType,
        long maxBytes,
        long? declaredLength,
        ObjectWriteConditions conditions,
        StorageReservation reservation,
        CancellationToken cancellationToken)
    {
        var isChunked = declaredLength is null;
        QuotaReservingStream? quotaStream = null;
        var body = content;
        if (isChunked)
        {
            quotaStream = new QuotaReservingStream(
                content,
                billing,
                ownerId,
                projectId,
                maxBytes,
                reservation,
                leaveOpen: true);
            body = quotaStream;
        }

        try
        {
            var cap = isChunked ? maxBytes : Math.Min(maxBytes, reservation.Bytes);
            var uploaded = await files.UploadStreamAsync(
                projectId,
                bucket,
                key,
                body,
                contentType,
                declaredLength,
                cap,
                conditions,
                reservation.ReplacementBytes,
                cancellationToken).ConfigureAwait(false);
            return uploaded switch
            {
                FileObjectRecord rec => Uploaded(projectId, bucket.Name, rec),
                FileBlobTooLarge when !isChunked && cap < maxBytes => HostFailure.Quota("Project storage quota exceeded."),
                FileBlobTooLarge => HostFailure.Limit("Object exceeds the allowed size."),
                FileCatalogConflict => HostFailure.Conflict("Object changed during upload."),
                FileBlobPreconditionFailed => HostFailure.Precondition("Object precondition failed."),
                FileBlobInvalidKey => HostFailure.Invalid("Invalid object key."),
                FileBlobNotFound => HostFailure.Missing("Bucket not found."),
                FileBlobIoFailure => HostFailure.Unavailable("File storage is unavailable."),
            };
        }
        catch (StorageLimitExceededException)
        {
            return HostFailure.Quota("Project storage quota exceeded.");
        }
        catch (StorageReservationErrorException)
        {
            return HostFailure.Unavailable("File storage is unavailable.");
        }
        catch (ClientUploadAbortedException)
        {
            return HostFailure.Invalid("Upload was interrupted.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return HostFailure.Timeout();
        }
        finally
        {
            if (quotaStream is not null)
            {
                await quotaStream.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                reservation.Dispose();
            }
        }
    }

    private AppStoredUpload Uploaded(string projectId, string bucketName, FileObjectRecord record)
    {
        events.Publish(new FileUploadedEvent(projectId, bucketName, record.Key, record.SizeBytes, timeProvider.GetUtcNow()));
        return new AppStoredUpload(record.Key, record.SizeBytes, record.Sha256, record.ContentType, record);
    }
}
