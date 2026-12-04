using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;
using TerraScale.Server.Infrastructure.ObjectStorage;

namespace TerraScale.Server.Features.Files;

public sealed record ObjectUploadTarget(ProjectInfo Project, BucketInfo Bucket, string Key, bool CreateOnly);

public readonly record struct ObjectUploadRejected(IResult Result);

public readonly union ObjectUploadOutcome(ObjectInfo, ObjectUploadRejected);

internal sealed class ObjectUploadWriter(SystemStore systemStore, TieredBlobStore blobs, FileBlobStore local, ILogger logger)
{
    internal static IResult PreconditionFailed(string key) =>
        RequestAuth.ErrorResult(
            StatusCodes.Status412PreconditionFailed,
            "precondition_failed",
            $"Object '{key}' already exists and If-None-Match: * was requested.");

    internal async ValueTask<ObjectUploadOutcome> CommitAsync(
        ObjectUploadTarget target,
        StagedBlob staged,
        string contentType,
        CancellationToken cancellationToken)
    {
        try
        {
            using var gate = await local.AcquireObjectGateAsync(target.Project.Id, target.Bucket.Name, target.Key, cancellationToken);
            var current = await systemStore.GetObjectMetadataAsync(target.Bucket.Id, target.Key, cancellationToken);
            return current switch
            {
                ObjectInfo when target.CreateOnly => Reject(PreconditionFailed(target.Key)),
                ObjectInfo => await PreserveAndReplaceAsync(target, staged, contentType, cancellationToken),
                SystemNotFound => await ReplaceAsync(target, staged, contentType, new BlobAbsent(target.Key)),
                SystemStorageError s => Reject(StorageError(s.Message)),
            };
        }
        finally
        {
            FileBlobStore.DiscardTemp(staged.Path);
        }
    }

    private async ValueTask<ObjectUploadOutcome> PreserveAndReplaceAsync(
        ObjectUploadTarget target,
        StagedBlob staged,
        string contentType,
        CancellationToken cancellationToken)
    {
        var projectId = target.Project.Id;
        var bucket = target.Bucket.Name;
        if (blobs.IsEnabled && !local.Exists(projectId, bucket, target.Key))
        {
            var hydrated = await blobs.HydrateAsync(projectId, bucket, target.Key, cancellationToken);
            var failure = hydrated switch
            {
                BlobHydrated => null,
                BlobNotFound => null,
                BlobInvalidKey invalid => invalid.Message,
                BlobIoFailure io => io.Message,
            };
            if (failure is { } reason)
            {
                return Reject(StorageError(reason));
            }
        }

        var backup = await local.BackupAsync(projectId, bucket, target.Key, cancellationToken);
        return backup switch
        {
            BlobBackup saved => await ReplaceAsync(target, staged, contentType, saved),
            BlobAbsent absent => await ReplaceAsync(target, staged, contentType, absent),
            BlobInvalidKey invalid => Reject(RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_key", invalid.Message)),
            BlobIoFailure io => Reject(StorageError(io.Message)),
        };
    }

    private async ValueTask<ObjectUploadOutcome> ReplaceAsync(
        ObjectUploadTarget target,
        StagedBlob staged,
        string contentType,
        BackupBlobOutcome backup)
    {
        try
        {
            var placed = await PlaceAsync(target, staged);
            return placed switch
            {
                BlobPromoted => await RecordAsync(target, staged, contentType, backup),
                BlobInvalidKey invalid => Reject(RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_key", invalid.Message)),
                BlobIoFailure io => WriteFailed(target, io.Message),
            };
        }
        finally
        {
            DiscardBackup(backup);
        }
    }

    private async ValueTask<PromoteBlobOutcome> PlaceAsync(ObjectUploadTarget target, StagedBlob staged)
    {
        if (!blobs.IsEnabled)
        {
            return local.Promote(target.Project.Id, target.Bucket.Name, target.Key, staged);
        }

        await using var content = FileBlobStore.OpenTemp(staged.Path);
        var written = await blobs.WriteAsync(target.Project.Id, target.Bucket.Name, target.Key, content, CancellationToken.None);
        return written switch
        {
            BlobWritten ok => new BlobPromoted(ok.Key, ok.SizeBytes),
            BlobInvalidKey invalid => invalid,
            BlobIoFailure io => io,
        };
    }

    private async ValueTask<ObjectUploadOutcome> RecordAsync(
        ObjectUploadTarget target,
        StagedBlob staged,
        string contentType,
        BackupBlobOutcome backup)
    {
        var recorded = await systemStore.UpsertObjectMetadataAsync(
            target.Bucket.Id,
            target.Key,
            contentType,
            staged.SizeBytes,
            staged.Sha256,
            CancellationToken.None);
        return recorded switch
        {
            ObjectInfo info => info,
            SystemStorageError s => await RollBackAsync(target, backup, s.Message),
        };
    }

    private async ValueTask<ObjectUploadOutcome> RollBackAsync(ObjectUploadTarget target, BackupBlobOutcome backup, string reason)
    {
        FileLog.MetadataCommitFailed(logger, target.Bucket.Name, target.Key, reason);
        var restoreFailure = backup switch
        {
            BlobBackup saved => await RestoreAsync(target, saved),
            BlobAbsent => await RemoveOrphanAsync(target),
            BlobInvalidKey invalid => invalid.Message,
            BlobIoFailure io => io.Message,
        };
        if (restoreFailure is { } failure)
        {
            FileLog.RestoreFailed(logger, target.Bucket.Name, target.Key, failure);
        }

        return Reject(StorageError("Recording object metadata failed; the previous object was kept."));
    }

    private async ValueTask<string?> RestoreAsync(ObjectUploadTarget target, BlobBackup saved)
    {
        if (!blobs.IsEnabled)
        {
            return local.Restore(target.Project.Id, target.Bucket.Name, target.Key, saved) switch
            {
                BlobPromoted => null,
                BlobInvalidKey invalid => invalid.Message,
                BlobIoFailure io => io.Message,
            };
        }

        await using var content = FileBlobStore.OpenTemp(saved.Path);
        var written = await blobs.WriteAsync(target.Project.Id, target.Bucket.Name, target.Key, content, CancellationToken.None);
        return written switch
        {
            BlobWritten => null,
            BlobInvalidKey invalid => invalid.Message,
            BlobIoFailure io => io.Message,
        };
    }

    private async ValueTask<string?> RemoveOrphanAsync(ObjectUploadTarget target)
    {
        var removed = await blobs.DeleteObjectAsync(target.Project.Id, target.Bucket.Name, target.Key, CancellationToken.None);
        return removed switch
        {
            S3Deleted => null,
            S3Error error => $"{error.Code} {error.Detail}",
        };
    }

    private ObjectUploadOutcome WriteFailed(ObjectUploadTarget target, string reason)
    {
        FileLog.BlobWriteFailed(logger, target.Bucket.Name, target.Key, reason);
        return Reject(StorageError("Storing the object failed; the previous object was kept."));
    }

    private static void DiscardBackup(BackupBlobOutcome backup)
    {
        if (backup is BlobBackup saved)
        {
            FileBlobStore.DiscardTemp(saved.Path);
        }
    }

    private static ObjectUploadRejected Reject(IResult result) => new(result);

    private static IResult StorageError(string message) =>
        RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", message);
}
