using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;
using TerraScale.Server.Infrastructure.ObjectStorage;

namespace TerraScale.Server.Features.Backups;

public sealed partial class BackupService
{
    public async ValueTask<BackupRestoreOutcome> RestoreBackupAsync(
        string projectId,
        string databaseName,
        string backupId,
        CancellationToken cancellationToken)
    {
        var lookup = await _store.GetAsync(projectId, databaseName, backupId, cancellationToken);
        return lookup switch
        {
            BackupInfo { Status: BackupStatus.Completed } info => await RestoreFoundAsync(info, cancellationToken),
            BackupInfo info => new BackupConflict($"Backup '{info.Id}' has status '{info.Status}' and cannot be restored."),
            BackupNotFound missing => missing,
            BackupStorageFailure failure => failure,
        };
    }

    private async ValueTask<BackupRestoreOutcome> RestoreFoundAsync(BackupInfo info, CancellationToken cancellationToken)
    {
        if (info.RawBytes > _config.MaxBytes)
        {
            return new BackupTooLarge($"Backup expands to {info.RawBytes} bytes; TS_BACKUPS_MAX_BYTES is {_config.MaxBytes}.");
        }

        var fetched = await FetchVerifiedAsync(info, cancellationToken);
        return fetched switch
        {
            FetchedBackup file => await InflateAndApplyAsync(info, file, cancellationToken),
            BackupCorrupt corrupt => corrupt,
            BackupStorageFailure failure => failure,
        };
    }

    private async ValueTask<BackupRestoreOutcome> InflateAndApplyAsync(BackupInfo info, FetchedBackup file, CancellationToken cancellationToken)
    {
        var rawPath = Path.Combine(_config.WorkDirectory, $"{info.Id}.{Ulid.NewUlid()}.restore.sqlite");
        try
        {
            var limit = info.RawBytes > 0 ? info.RawBytes : _config.MaxBytes;
            var inflated = await _codec.DecompressAndVerifyAsync(file.Path, rawPath, info.RawSha256, limit, cancellationToken);
            return inflated switch
            {
                DecompressedSnapshotInfo raw when info.RawBytes > 0 && raw.RawBytes != info.RawBytes =>
                    new BackupCorrupt($"Backup expands to {raw.RawBytes} bytes; expected {info.RawBytes}."),
                DecompressedSnapshotInfo raw => await ApplyAsync(info, raw, cancellationToken),
                SnapshotCorrupt corrupt => new BackupCorrupt(corrupt.Reason),
            };
        }
        finally
        {
            S3Streams.DeleteQuietly(file.Path);
            S3Streams.DeleteQuietly(rawPath);
        }
    }

    private async ValueTask<BackupRestoreOutcome> ApplyAsync(BackupInfo info, DecompressedSnapshotInfo raw, CancellationToken cancellationToken)
    {
        var applier = Volatile.Read(ref _restoreApplier);
        var applied = await applier(info.DatabaseKey, raw.Path, cancellationToken);
        return applied switch
        {
            BackupRestoreApplied done => await CommitRestoreAsync(info, raw, done, cancellationToken),
            BackupConflict conflict => conflict,
            BackupCorrupt corrupt => corrupt,
            BackupStorageFailure failure => failure,
        };
    }

    private async ValueTask<BackupRestoreOutcome> CommitRestoreAsync(
        BackupInfo info,
        DecompressedSnapshotInfo raw,
        BackupRestoreApplied applied,
        CancellationToken cancellationToken)
    {
        var restoredAt = _timeProvider.GetUtcNow();
        var hlc = Math.Max(_engine.Clock.Current(), applied.MaxHlc);
        var bumped = await _store.BumpRestoreEpochAsync(info.DatabaseKey, info.Id, _engine.NodeId, hlc, restoredAt, cancellationToken);
        if (_tiering is not null && await _tiering.MarkHotAsync(info.DatabaseKey, cancellationToken) is TierStorageFailure tierFailure)
        {
            LogTierResetFailed(_logger, info.DatabaseKey, tierFailure.Message);
        }

        return bumped switch
        {
            RestoreEpochInfo epoch => Restored(info, raw, applied, epoch, restoredAt),
            BackupStorageFailure failure => new BackupStorageFailure($"Database restored but the restore epoch was not recorded: {failure.Message}"),
        };
    }

    private RestoreBackupResponse Restored(
        BackupInfo info,
        DecompressedSnapshotInfo raw,
        BackupRestoreApplied applied,
        RestoreEpochInfo epoch,
        DateTimeOffset restoredAt)
    {
        LogRestored(_logger, info.Id, info.DatabaseKey, epoch.Epoch);
        return new RestoreBackupResponse(
            info.Id,
            info.DatabaseName,
            info.DatabaseKey,
            epoch.Epoch,
            applied.LastSeq,
            applied.MaxHlc,
            raw.RawBytes,
            raw.RawSha256,
            _engine.NodeId,
            restoredAt);
    }

    private async ValueTask<BackupApplyOutcome> DefaultApplyAsync(string databaseKey, string rawSnapshotPath, CancellationToken cancellationToken)
    {
        var safetyPath = Path.Combine(_config.WorkDirectory, $"{databaseKey}.{Ulid.NewUlid()}.pre-restore.sqlite");
        try
        {
            var safety = await _engine.ExportSnapshotAsync(databaseKey, safetyPath, cancellationToken);
            var hasSafetyCopy = safety switch
            {
                SnapshotExported => (bool?)true,
                SnapshotNotFound => false,
                StorageFailure => null,
            };
            if (hasSafetyCopy is not { } keepSafety)
            {
                return new BackupStorageFailure("Could not snapshot the current database before restoring.");
            }

            await _engine.DeleteDatabaseAsync(databaseKey, cancellationToken);
            var imported = await _engine.ImportSnapshotAsync(databaseKey, rawSnapshotPath, null, cancellationToken);
            return imported switch
            {
                SnapshotImported done => new BackupRestoreApplied(done.DatabaseKey, done.LastSeq, done.MaxHlc),
                SnapshotImportRejected => await RollBackAsync(
                    databaseKey, keepSafety ? safetyPath : null, new BackupConflict("The database was written to during restore; retry."), cancellationToken),
                StorageFailure failure => await RollBackAsync(
                    databaseKey, keepSafety ? safetyPath : null, new BackupStorageFailure($"Importing the backup failed: {failure.Detail}"), cancellationToken),
            };
        }
        finally
        {
            S3Streams.DeleteQuietly(safetyPath);
        }
    }

    private async ValueTask<BackupApplyOutcome> RollBackAsync(
        string databaseKey,
        string? safetyPath,
        BackupApplyOutcome reason,
        CancellationToken cancellationToken)
    {
        await _engine.DeleteDatabaseAsync(databaseKey, cancellationToken);
        if (safetyPath is not null)
        {
            var reverted = await _engine.ImportSnapshotAsync(databaseKey, safetyPath, null, cancellationToken);
            if (reverted is not SnapshotImported)
            {
                LogRollbackFailed(_logger, databaseKey);
            }
        }

        return reason;
    }

    private void OnPlatformEvent(PlatformEvent platformEvent)
    {
        Func<CancellationToken, Task>? work = platformEvent switch
        {
            Infrastructure.DatabaseDeletedEvent deleted => token => PurgeDatabaseBackupsAsync(deleted.ProjectId, deleted.DatabaseId, token),
            ProjectDeletedEvent project => token => PurgePrefixLoggedAsync(BackupObjectStorage.ProjectPrefix(project.ProjectId), token),
            FileUploadedEvent => null,
            FileDeletedEvent => null,
            BackupCompletedEvent => null,
            BillingUpdatedEvent => null,
        };
        if (work is not null)
        {
            _cleanup.Run(work);
        }
    }

    private async Task PurgeDatabaseBackupsAsync(string projectId, string databaseIdOrName, CancellationToken cancellationToken)
    {
        var databaseKey = TieredStorageService.ResolveDeletedDatabaseKey(projectId, databaseIdOrName);
        var databaseName = databaseKey[SystemStore.ProjectDbKey(projectId, string.Empty).Length..];
        if (!Identifiers.IsValidName(databaseName))
        {
            return;
        }

        await PurgePrefixLoggedAsync(BackupObjectStorage.DatabasePrefix(projectId, databaseName), cancellationToken);
        if (await _store.ListAsync(projectId, databaseName, cancellationToken) is BackupListResponse listed)
        {
            foreach (var backup in listed.Items)
            {
                await _store.DeleteAsync(backup.Id, cancellationToken);
            }
        }

        await _store.DeleteRestoreEpochAsync(databaseKey, cancellationToken);
    }

    private async Task PurgePrefixLoggedAsync(string prefix, CancellationToken cancellationToken)
    {
        var deleted = 0;
        while (true)
        {
            var listed = await _storage.Client.ListObjectsAsync(prefix, PurgeListBatch, cancellationToken);
            var page = listed switch
            {
                S3ObjectList list => list,
                S3Error error => LogListFailure(prefix, error),
            };
            foreach (var summary in page.Objects)
            {
                if (await _storage.Client.DeleteObjectAsync(summary.Key, cancellationToken) is S3Deleted)
                {
                    deleted++;
                }
            }

            if (!page.IsTruncated || page.Objects.Count == 0)
            {
                LogPurged(_logger, prefix, deleted);
                return;
            }
        }
    }

    private S3ObjectList LogListFailure(string prefix, S3Error error)
    {
        LogPurgeFailed(_logger, prefix, $"{error.Code} {error.Detail}");
        return new S3ObjectList([], false);
    }

    [LoggerMessage(EventId = 7510, Level = LogLevel.Information, Message = "Restored backup {BackupId} into {DatabaseKey} (restore epoch {Epoch})")]
    private static partial void LogRestored(ILogger logger, string backupId, string databaseKey, long epoch);

    [LoggerMessage(EventId = 7511, Level = LogLevel.Error, Message = "Rolling back a failed restore of {DatabaseKey} could not re-import the safety snapshot")]
    private static partial void LogRollbackFailed(ILogger logger, string databaseKey);

    [LoggerMessage(EventId = 7512, Level = LogLevel.Warning, Message = "Resetting the storage tier of {DatabaseKey} after restore failed: {Reason}")]
    private static partial void LogTierResetFailed(ILogger logger, string databaseKey, string reason);

    [LoggerMessage(EventId = 7513, Level = LogLevel.Information, Message = "Purged backups under {Prefix} ({ObjectsDeleted} objects)")]
    private static partial void LogPurged(ILogger logger, string prefix, int objectsDeleted);

    [LoggerMessage(EventId = 7514, Level = LogLevel.Warning, Message = "Purging backups under {Prefix} failed: {Reason}")]
    private static partial void LogPurgeFailed(ILogger logger, string prefix, string reason);
}
