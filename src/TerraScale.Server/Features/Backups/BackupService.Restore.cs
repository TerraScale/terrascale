using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;
using TerraScale.Storage;

namespace TerraScale.Server.Features.Backups;

public sealed partial class BackupService
{
    private const string SystemDatabaseRestoreMessage = "The internal system database cannot be restored in place while the platform is running.";

    public async ValueTask<BackupRestoreOutcome> RestoreBackupAsync(
        string projectId,
        string databaseName,
        string backupId,
        CancellationToken cancellationToken)
    {
        if (PlatformIdentity.IsProtectedDatabase(projectId, databaseName))
        {
            return new BackupConflict(SystemDatabaseRestoreMessage);
        }

        var databaseKey = SystemStore.ResolveEngineKey(projectId, databaseName);
        await using var databaseGate = await _databaseGates.AcquireAsync(databaseKey, cancellationToken);
        var lookup = await _store.GetAsync(projectId, databaseName, backupId, cancellationToken);
        return lookup switch
        {
            BackupInfo info when PlatformStorage.IsPlatformEngineKey(info.DatabaseKey) => new BackupConflict(SystemDatabaseRestoreMessage),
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

        if (info.CompressedBytes > _config.MaxBytes)
        {
            return new BackupTooLarge($"Backup is {info.CompressedBytes} compressed bytes; TS_BACKUPS_MAX_BYTES is {_config.MaxBytes}.");
        }

        if (info.CompressedBytes <= 0)
        {
            return new BackupCorrupt($"Backup '{info.Id}' has invalid recorded compressed size.");
        }

        if (info.CompressedSha256 is not { Length: > 0 })
        {
            return new BackupCorrupt($"Backup '{info.Id}' has no recorded checksum.");
        }

        var targetDir = Path.GetDirectoryName(_engine.ResolveDatabasePath(info.DatabaseKey)) ?? _config.WorkDirectory;
        Directory.CreateDirectory(targetDir);
        var expectedDatabaseId = PlatformIdentity.IsPlatformProject(info.ProjectId)
            ? null
            : await FindDatabaseIdAsync(info.ProjectId, info.DatabaseName, cancellationToken);
        if (!PlatformIdentity.IsPlatformProject(info.ProjectId) && expectedDatabaseId is null)
        {
            return new BackupConflict($"Database '{info.DatabaseName}' no longer exists.");
        }

        if (!await _snapshotSlot.WaitAsync(0, cancellationToken))
        {
            return new BackupConflict("A backup or restore is already running on this node.");
        }

        var rawPath = Path.Combine(targetDir, $"{info.Id}.{Ulid.NewUlid(_timeProvider.GetUtcNow())}.restore.sqlite");
        try
        {
            var materialized = await MaterializeBackupToPathAsync(info, rawPath, cancellationToken);
            return materialized switch
            {
                DecompressedSnapshotInfo raw => await ApplyInModeAsync(info, raw, expectedDatabaseId, cancellationToken),
                BackupCorrupt corrupt => corrupt,
                BackupTooLarge tooLarge => tooLarge,
                BackupStorageFailure failure => failure,
            };
        }
        finally
        {
            _snapshotSlot.Release();
            StorageStreams.DeleteQuietly(rawPath);
        }
    }

    private async ValueTask<BackupRestoreOutcome> ApplyInModeAsync(BackupInfo info, DecompressedSnapshotInfo raw, string? expectedDatabaseId, CancellationToken cancellationToken)
    {
        if (_strong is null || _system is null
            || await _system.GetDatabaseByNameAsync(info.ProjectId, info.DatabaseName, cancellationToken) is not DatabaseInfo { IsStrong: true } database)
        {
            return await ApplyAsync(info, raw, expectedDatabaseId, cancellationToken);
        }

        BackupRestoreOutcome? restored = null;
        var changed = await _strong.ReplaceContentAsync(database, async token =>
        {
            restored = await ApplyAsync(info, raw, expectedDatabaseId, token);
            return restored is RestoreBackupResponse;
        });
        return changed switch
        {
            Consistency.StrongChanged when restored is { } done => done,
            Consistency.StrongChanged => new BackupStorageFailure("The restore gave no result."),
            Consistency.StrongNotChanged when restored is { } failed and not RestoreBackupResponse => failed,
            Consistency.StrongNotChanged refused => new BackupConflict(refused.Reason),
        };
    }

    private async ValueTask<BackupRestoreOutcome> ApplyAsync(BackupInfo info, DecompressedSnapshotInfo raw, string? expectedDatabaseId, CancellationToken cancellationToken)
    {
        if (_system is not null)
        {
            await using var lifecycleGate = await _system.AcquireDatabaseLifecycleGateAsync(info.ProjectId, info.DatabaseName, cancellationToken);
            return await ApplyLockedAsync(info, raw, expectedDatabaseId, cancellationToken);
        }

        return await ApplyLockedAsync(info, raw, expectedDatabaseId, cancellationToken);
    }

    private async ValueTask<BackupRestoreOutcome> ApplyLockedAsync(BackupInfo info, DecompressedSnapshotInfo raw, string? expectedDatabaseId, CancellationToken cancellationToken)
    {
        if (expectedDatabaseId is not null)
        {
            var currentDatabaseId = await FindDatabaseIdAsync(info.ProjectId, info.DatabaseName, cancellationToken);
            if (!string.Equals(currentDatabaseId, expectedDatabaseId, StringComparison.Ordinal))
            {
                return new BackupConflict("Database was deleted or recreated while the backup was downloading.");
            }
        }

        var applier = Volatile.Read(ref _restoreApplier);
        var local = await ReadLocalRestoreEpochAsync(info.DatabaseKey, cancellationToken);
        RestoreEpochApplyOutcome committed = local switch
        {
            long localEpoch => await _store.ApplyWithNextEpochAsync(
                info.DatabaseKey,
                info.Id,
                _engine.NodeId,
                (nextEpoch, ct) => applier(info.DatabaseKey, raw.Path, nextEpoch, ct),
                applied => Math.Max(_engine.Clock.Current(), applied.MaxHlc),
                localEpoch,
                _timeProvider,
                cancellationToken),
            StorageFailure failure => new BackupStorageFailure(failure.Detail),
        };
        return committed switch
        {
            RestoreEpochCommitted done => await CompleteRestoreAsync(info, raw, done, CancellationToken.None),
            BackupConflict conflict => conflict,
            BackupCorrupt corrupt => corrupt,
            BackupStorageFailure failure => failure,
        };
    }

    private async ValueTask<PeerCursorOutcome> ReadLocalRestoreEpochAsync(string databaseKey, CancellationToken cancellationToken)
    {
        if (_tiering is null || _engine.DatabaseExists(databaseKey))
        {
            return await _engine.GetRestoreEpochAsync(databaseKey, cancellationToken);
        }

        return await _tiering.GetLocalColdAsync(databaseKey, cancellationToken) switch
        {
            TierColdLocal cold => cold.RestoreEpoch,
            TierNotColdLocal => 0L,
            TierStorageFailure failure => new StorageFailure(failure.Message),
        };
    }

    private async ValueTask<BackupRestoreOutcome> CompleteRestoreAsync(
        BackupInfo info,
        DecompressedSnapshotInfo raw,
        RestoreEpochCommitted committed,
        CancellationToken cancellationToken)
    {
        if (_tiering is not null)
        {
            var marked = await _tiering.MarkHotAsync(info.DatabaseKey, cancellationToken);
            var markFailure = marked switch
            {
                TierStateSaved => null,
                TierStorageFailure failure => failure.Message,
            };
            if (markFailure is { } reason)
            {
                LogTierResetFailed(_logger, info.DatabaseKey, reason);
            }
        }

        var restoredAt = committed.Epoch.RestoredAt ?? _timeProvider.GetUtcNow();
        _bus.Publish(new BackupRestoredEvent(info.ProjectId, info.DatabaseName, info.Id, committed.Epoch.Epoch, restoredAt));
        return Restored(info, raw, committed.Applied, committed.Epoch, restoredAt);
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

    private async ValueTask<BackupApplyOutcome> DefaultApplyAsync(string databaseKey, string rawSnapshotPath, long restoreEpoch, CancellationToken cancellationToken)
    {
        var outcome = await _engine.RestoreFromBackupAsync(databaseKey, rawSnapshotPath, restoreEpoch, RestoreAdmission.Operator, cancellationToken);
        return outcome switch
        {
            DatabaseRestored restored => new BackupRestoreApplied(restored.DatabaseKey, restored.RestoreEpoch, restored.LastSeq, restored.MaxHlc),
            RestoreBusy busy => new BackupConflict($"Database '{busy.DatabaseKey}' has {busy.ActiveReaders} active reader(s); retry restore."),
            RestoreSuperseded superseded => new BackupConflict($"Database '{superseded.DatabaseKey}' was restored to epoch {superseded.CurrentEpoch} by another region while this restore ran; retry restore."),
            RestoreOutdated => new BackupConflict("The database was deleted while this restore ran; retry restore."),
            StorageFailure failure => failure.Kind switch
            {
                StorageContended => new BackupConflict("The database is busy. Retry the restore shortly."),
                StorageNodeRetiring => new BackupConflict("This node is retiring and no longer accepts restores. Retry the restore on another node."),
                StorageStrongUnavailable or StorageStrongUndecided => new BackupConflict("The strongly consistent database cannot be restored now."),
                StorageFault or StorageTimedOut or StorageWriteTimedOut or StorageTransactionTimedOut => new BackupStorageFailure($"Importing the backup failed: {failure.Detail}"),
            },
        };
    }

    private void OnPlatformEvent(PlatformEvent platformEvent)
    {
        if (platformEvent is Infrastructure.DatabaseDeletedEvent deletedEvent && Identifiers.IsValidName(deletedEvent.DatabaseName))
        {
            _store.ClearCachedEpoch(SystemStore.ProjectDbKey(deletedEvent.ProjectId, deletedEvent.DatabaseName));
        }

        Func<CancellationToken, Task>? work = platformEvent switch
        {
            Infrastructure.DatabaseDeletedEvent deleted => token => PurgeDatabaseBackupsAsync(deleted.ProjectId, deleted.DatabaseName, deleted.OccurredAt, token),
            ProjectDeletedEvent project => token => PurgeProjectBackupsAsync(project.ProjectId, token),
            FileUploadedEvent => null,
            FileDeletedEvent => null,
            BackupCompletedEvent => null,
            BackupFailedEvent => null,
            BackupRestoredEvent => null,
            BackupDeletedEvent => null,
            BillingUpdatedEvent => null,
            UsageThresholdEvent => null,
        };
        if (work is not null)
        {
            _cleanup.Run(work);
        }
    }

    private async Task PurgeDatabaseBackupsAsync(string projectId, string databaseName, DateTimeOffset deletedAt, CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidName(databaseName) || PlatformIdentity.IsProtectedDatabase(projectId, databaseName))
        {
            return;
        }

        var databaseKey = SystemStore.ProjectDbKey(projectId, databaseName);
        await using var databaseGate = await _databaseGates.AcquireAsync(databaseKey, cancellationToken);
        await _snapshotSlot.WaitAsync(cancellationToken);
        try
        {
            var prefix = BackupObjectStorage.DatabasePrefix(projectId, databaseName);
            void LogFailure(string message) => LogPurgeFailed(_logger, prefix, message);
            var hasNewer = false;

            await foreach (var backup in EnumerateBackupsAsync(projectId, databaseName, LogFailure, cancellationToken))
            {
                if (backup.CreatedAt > deletedAt)
                {
                    hasNewer = true;
                    continue;
                }

                if (!string.IsNullOrEmpty(backup.ObjectKey))
                {
                    var objRemoved = await _storage.Client.DeleteAsync(backup.ObjectKey, cancellationToken);
                    if (objRemoved is StorageError objError)
                    {
                        LogFailure($"failed to delete object '{backup.ObjectKey}': {objError.Detail}");
                    }
                }

                if (_config.IncrementalEnabled || IsIncremental(backup))
                {
                    var indexKey = BackupObjectStorage.IndexObjectKey(projectId, databaseName, backup.Id);
                    _ = await _storage.Client.DeleteAsync(indexKey, cancellationToken);
                }

                var removed = await _store.DeleteAsync(backup.Id, cancellationToken);
                var error = removed switch
                {
                    BackupRemoved => null,
                    BackupStorageFailure failure => failure.Message,
                };
                if (error is not null)
                {
                    LogFailure(error);
                }
            }

            if (hasNewer || await DatabaseExistsInCatalogAsync(projectId, databaseName, cancellationToken))
            {
                return;
            }

            await PurgePrefixLoggedAsync(prefix, cancellationToken, deletedAt);
            await _store.DeleteRestoreEpochAsync(SystemStore.ProjectDbKey(projectId, databaseName), cancellationToken);
        }
        finally
        {
            _snapshotSlot.Release();
        }
    }

    private async ValueTask<string?> FindDatabaseIdAsync(string projectId, string databaseName, CancellationToken cancellationToken)
    {
        var filter = new FilterNode(
            FilterOperator.And,
            Children:
            [
                new FilterNode(FilterOperator.Eq, "project_id", SystemDocuments.ToElement(projectId)),
                new FilterNode(FilterOperator.Eq, "name", SystemDocuments.ToElement(databaseName)),
            ]);
        var queried = await _engine.QueryAsync(
            SystemStore.SystemDb,
            SystemStore.DatabasesCol,
            new QueryRequest(Where: filter, Limit: 1, IncludeTotal: false),
            cancellationToken);
        return queried switch
        {
            QueryResponse r when r.Items.Count == 1 => r.Items[0].Id,
            _ => null,
        };
    }

    private async ValueTask<bool> DatabaseExistsInCatalogAsync(string projectId, string databaseName, CancellationToken cancellationToken)
    {
        var filter = new FilterNode(
            FilterOperator.And,
            Children:
            [
                new FilterNode(FilterOperator.Eq, "project_id", SystemDocuments.ToElement(projectId)),
                new FilterNode(FilterOperator.Eq, "name", SystemDocuments.ToElement(databaseName)),
            ]);
        var counted = await _engine.CountDocumentsAsync(SystemStore.SystemDb, SystemStore.DatabasesCol, filter, cancellationToken);
        return counted switch
        {
            long total => total > 0,
            CollectionNotFound => false,
            EngineValidationFailure => true,
            StorageFailure => true,
        };
    }

    private async Task PurgeProjectBackupsAsync(string projectId, CancellationToken cancellationToken)
    {
        if (PlatformIdentity.IsPlatformProject(projectId))
        {
            return;
        }

        await PurgePrefixLoggedAsync(BackupObjectStorage.ProjectPrefix(projectId), cancellationToken);
        var removed = await _store.DeleteProjectEpochsAsync(projectId, cancellationToken);
        if (removed is BackupStorageFailure failure)
        {
            LogPurgeFailed(_logger, projectId, failure.Message);
        }
    }

    private async Task PurgePrefixLoggedAsync(string prefix, CancellationToken cancellationToken, DateTimeOffset? maxLastModified = null)
    {
        var deleted = 0;
        string? continuation = null;
        for (var pages = 0; pages < MaxPurgePages; pages++)
        {
            var listed = await _storage.Client.ListPageAsync(
                new ObjectListOptions(Prefix: prefix, MaxKeys: PurgeListBatch, ContinuationToken: continuation),
                cancellationToken);
            var page = listed switch
            {
                ObjectListPage found => found,
                StorageError error => LogListFailure(prefix, error),
            };
            if (page is null)
            {
                return;
            }

            if (page.Objects.Count == 0)
            {
                LogPurged(_logger, prefix, deleted);
                return;
            }

            List<string> keys = new(page.Objects.Count);
            for (var i = 0; i < page.Objects.Count; i++)
            {
                var item = page.Objects[i];
                if (maxLastModified is { } cutoff && (item.LastModified is null || item.LastModified.Value > cutoff))
                {
                    continue;
                }

                keys.Add(item.Key);
            }

            var deletedThisPage = 0;
            if (keys.Count > 0)
            {
                var batch = await _storage.Client.DeleteBatchAsync(keys, cancellationToken);
                deletedThisPage = batch switch
                {
                    BatchDeleteResult result => RecordBatchFailures(prefix, result),
                    StorageError error => LogBatchDeleteFailure(prefix, error),
                };
                deleted += deletedThisPage;
            }

            if (!page.IsTruncated)
            {
                LogPurged(_logger, prefix, deleted);
                return;
            }

            if (keys.Count == page.Objects.Count && deletedThisPage == 0)
            {
                LogPurgeFailed(_logger, prefix, $"no object on a {page.Objects.Count}-object page could be deleted; stopping after {deleted} deletions");
                return;
            }

            if (keys.Count < page.Objects.Count || deletedThisPage < keys.Count)
            {
                if (string.IsNullOrEmpty(page.NextContinuationToken))
                {
                    LogPurged(_logger, prefix, deleted);
                    return;
                }

                continuation = page.NextContinuationToken;
            }
        }

        LogPurgeFailed(_logger, prefix, $"stopped after {MaxPurgePages} pages ({deleted} objects deleted)");
    }

    private ObjectListPage? LogListFailure(string prefix, StorageError error)
    {
        LogPurgeFailed(_logger, prefix, $"{error.Code} {error.Detail}");
        return null;
    }

    private int RecordBatchFailures(string prefix, BatchDeleteResult result)
    {
        if (result.Failures.Count > 0)
        {
            var first = result.Failures[0];
            LogPurgeFailed(_logger, prefix, $"{result.Failures.Count} object(s) failed to delete (first: {first.Key} {first.Code} {first.Message})");
        }

        return result.DeletedCount;
    }

    private int LogBatchDeleteFailure(string prefix, StorageError error)
    {
        LogPurgeFailed(_logger, prefix, $"{error.Code} {error.Detail}");
        return 0;
    }

    [LoggerMessage(EventId = 7510, Level = LogLevel.Information, Message = "Restored backup {BackupId} into {DatabaseKey} (restore epoch {Epoch})")]
    private static partial void LogRestored(ILogger logger, string backupId, string databaseKey, long epoch);

    [LoggerMessage(EventId = 7512, Level = LogLevel.Warning, Message = "Resetting the storage tier of {DatabaseKey} after restore failed: {Reason}")]
    private static partial void LogTierResetFailed(ILogger logger, string databaseKey, string reason);

    [LoggerMessage(EventId = 7513, Level = LogLevel.Information, Message = "Purged backups under {Prefix} ({ObjectsDeleted} objects)")]
    private static partial void LogPurged(ILogger logger, string prefix, int objectsDeleted);

    [LoggerMessage(EventId = 7514, Level = LogLevel.Warning, Message = "Purging backups under {Prefix} failed: {Reason}")]
    private static partial void LogPurgeFailed(ILogger logger, string prefix, string reason);
}
