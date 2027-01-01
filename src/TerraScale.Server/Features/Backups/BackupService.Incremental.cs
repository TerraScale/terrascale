using TerraScale.Engine.Replication;
using TerraScale.Storage;

namespace TerraScale.Server.Features.Backups;

public sealed partial class BackupService
{
    private const int MaxSupportedChainDepth = 64;

    private static bool IsIncremental(BackupInfo info) =>
        string.Equals(info.Format, BackupFormat.Incremental, StringComparison.Ordinal);

    private readonly union ResolveChainOutcome(List<BackupInfo>, BackupCorrupt, BackupStorageFailure);

    private readonly union MaterializeOutcome(DecompressedSnapshotInfo, BackupCorrupt, BackupTooLarge, BackupStorageFailure);

    private async ValueTask<BackupCreateOutcome> UploadSnapshotWithIncrementalAsync(
        BackupTarget target,
        SnapshotExported snapshot,
        CancellationToken cancellationToken)
    {
        var current = await _store.GetAuthoritativeEpochAsync(target.DatabaseKey, cancellationToken);
        BackupCreateOutcome? blocked = current switch
        {
            long epoch when snapshot.RestoreEpoch < epoch =>
                new BackupConflict("This node has not adopted the latest restore yet. Retry the backup after replication catches up."),
            long => null,
            BackupStorageFailure failure => failure,
        };
        if (blocked is { } rejected)
        {
            return rejected;
        }

        SnapshotBlockIndex? prebuiltIndex = null;
        if (_config.IncrementalEnabled && snapshot.SizeBytes >= _config.IncrementalMinBytes)
        {
            var parent = await FindLatestCompletedBackupAsync(target.ProjectId, target.DatabaseName, cancellationToken);
            if (parent is not null && IsEligibleParent(parent))
            {
                var chain = await FindAvailableChainAsync(parent, cancellationToken);
                if (chain is not null && chain.Count <= _config.MaxIncrementalChainDepth)
                {
                    var parentIndexKey = BackupObjectStorage.IndexObjectKey(target.ProjectId, target.DatabaseName, parent.Id);
                    var indexOutcome = await IncrementalSnapshotCodec.DownloadIndexAsync(_storage.Client, parentIndexKey, cancellationToken);
                    if (indexOutcome is SnapshotBlockIndex parentIndex
                        && parentIndex.RawBytes == parent.RawBytes
                        && string.Equals(parentIndex.RawSha256, parent.RawSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        var baseBackup = chain[0];
                        var built = await IncrementalSnapshotCodec.BuildIndexFromFileAsync(snapshot.FilePath, parentIndex.BlockSize, cancellationToken);
                        var index = built switch
                        {
                            SnapshotBlockIndex ready => ready,
                            SnapshotCodecError => null,
                        };
                        if (index is null)
                        {
                            return await UploadFullAndRecordAsync(target, snapshot, null, cancellationToken);
                        }

                        var depth = chain.Count;
                        if (index.BlockSize != parentIndex.BlockSize)
                        {
                            return await UploadFullAndRecordAsync(target, snapshot, index, cancellationToken);
                        }

                        if (depth > 1 && IsEligibleParent(baseBackup))
                        {
                            var changed = IncrementalSnapshotCodec.ChangedBytes(index, parentIndex);
                            if (changed > snapshot.SizeBytes * Math.Min(0.25, _config.MaxIncrementalDeltaRatio))
                            {
                                var key = BackupObjectStorage.IndexObjectKey(target.ProjectId, target.DatabaseName, baseBackup.Id);
                                var root = await IncrementalSnapshotCodec.DownloadIndexAsync(_storage.Client, key, cancellationToken);
                                if (root is SnapshotBlockIndex candidate && candidate.BlockSize == index.BlockSize
                                    && candidate.RawBytes == baseBackup.RawBytes
                                    && string.Equals(candidate.RawSha256, baseBackup.RawSha256, StringComparison.OrdinalIgnoreCase)
                                    && IncrementalSnapshotCodec.ChangedBytes(index, candidate) < changed)
                                {
                                    parent = baseBackup;
                                    parentIndex = candidate;
                                    depth = 1;
                                }
                            }
                        }

                        var deltaCap = (long)(baseBackup.CompressedBytes * 0.85);
                        var deltaKey = BackupObjectStorage.DeltaObjectKey(target.ProjectId, target.DatabaseName, target.BackupId);
                        var deltaOutcome = await IncrementalSnapshotCodec.BuildAndUploadDeltaAsync(
                            _storage.Client,
                            deltaKey,
                            snapshot.FilePath,
                            parentIndex,
                            index,
                            _config.MaxIncrementalDeltaRatio,
                            _config.MaxBytes,
                            deltaCap,
                            _config.WorkDirectory,
                            _timeProvider,
                            cancellationToken);
                        switch (deltaOutcome)
                        {
                            case UploadedDeltaInfo delta:
                                return await FinalizeIncrementalUploadAsync(target, snapshot, parent, baseBackup.Id, depth, delta, cancellationToken);
                            case DeltaFallbackRequired fallback:
                                if (fallback.Index.BlockSize == SnapshotBlockIndex.ChooseBlockSize(snapshot.SizeBytes))
                                {
                                    prebuiltIndex = fallback.Index;
                                }

                                LogIncrementalFallback(_logger, target.DatabaseKey, fallback.Reason);
                                break;
                            case SnapshotCodecError codecError:
                                return new BackupStorageFailure($"Building the incremental snapshot failed: {codecError.Reason}");
                            case StorageError { Code: StorageError.TooLargeCode }:
                                return new BackupTooLarge($"Compressed backup exceeds TS_BACKUPS_MAX_BYTES ({_config.MaxBytes}).");
                            case StorageError { Code: StorageError.UploadBudgetExhaustedCode }:
                                return UploadRefused();
                            case StorageError storageError:
                                return await RecordUploadFailureAsync(
                                    target,
                                    snapshot,
                                    deltaKey,
                                    $"Uploading {deltaKey} failed: {storageError.Code} {storageError.Detail}");
                        }
                    }
                }
            }
        }

        return await UploadFullAndRecordAsync(target, snapshot, prebuiltIndex, cancellationToken);
    }

    private async ValueTask<BackupCreateOutcome> FinalizeIncrementalUploadAsync(
        BackupTarget target,
        SnapshotExported snapshot,
        BackupInfo parent,
        string baseBackupId,
        int chainDepth,
        UploadedDeltaInfo delta,
        CancellationToken cancellationToken)
    {
        if (delta.CompressedBytes > _config.MaxBytes)
        {
            return await DiscardTooLargeAsync(delta.Key, delta.CompressedBytes);
        }

        var parentCheck = await _store.GetAsync(target.ProjectId, target.DatabaseName, parent.Id, cancellationToken);
        if (parentCheck is not BackupInfo { Status: BackupStatus.Completed })
        {
            await DeleteObjectQuietlyAsync(delta.Key);
            return await UploadFullAndRecordAsync(target, snapshot, null, cancellationToken);
        }

        var indexKey = BackupObjectStorage.IndexObjectKey(target.ProjectId, target.DatabaseName, target.BackupId);
        await TryUploadIndexAsync(indexKey, delta.Index, cancellationToken);

        var record = new BackupRecord(
            target.BackupId,
            target.ProjectId,
            target.DatabaseName,
            target.DatabaseKey,
            BackupStatus.Completed,
            _storage.Backend,
            delta.Key,
            delta.RawBytes,
            delta.CompressedBytes,
            delta.RawSha256,
            delta.CompressedSha256,
            snapshot.LastSeq,
            snapshot.MaxHlc,
            _engine.NodeId,
            target.Label)
        {
            Format = BackupFormat.Incremental,
            BaseBackupId = baseBackupId,
            ParentBackupId = parent.Id,
            ChainDepth = chainDepth,
        };
        return await PersistBackupRecordAsync(target, record, indexKey);
    }

    private async ValueTask<BackupCreateOutcome> UploadFullAndRecordAsync(
        BackupTarget target,
        SnapshotExported snapshot,
        SnapshotBlockIndex? prebuiltIndex,
        CancellationToken cancellationToken)
    {
        var objectKey = BackupObjectStorage.ObjectKey(target.ProjectId, target.DatabaseName, target.BackupId);
        var uploaded = await SnapshotStreamCodec.CompressAndUploadAsync(
            _storage.Client,
            objectKey,
            snapshot.FilePath,
            new ObjectPutOptions(ContentType: BackupDownload.ContentType, MaxBytes: _config.MaxBytes, SkipSidecar: true),
            cancellationToken);
        return uploaded switch
        {
            UploadedSnapshotInfo info when info.CompressedBytes > _config.MaxBytes =>
                await DiscardTooLargeAsync(objectKey, info.CompressedBytes),
            UploadedSnapshotInfo info => await FinalizeFullUploadAsync(target, snapshot, objectKey, info, prebuiltIndex, cancellationToken),
            SnapshotCodecError error => new BackupStorageFailure($"Compressing the snapshot failed: {error.Reason}"),
            StorageError { Code: StorageError.TooLargeCode } =>
                new BackupTooLarge($"Compressed backup exceeds TS_BACKUPS_MAX_BYTES ({_config.MaxBytes})."),
            StorageError { Code: StorageError.UploadBudgetExhaustedCode } => UploadRefused(),
            StorageError error => await RecordUploadFailureAsync(
                target,
                snapshot,
                objectKey,
                $"Uploading {objectKey} failed: {error.Code} {error.Detail}"),
        };
    }

    private async ValueTask<BackupCreateOutcome> FinalizeFullUploadAsync(
        BackupTarget target,
        SnapshotExported snapshot,
        string objectKey,
        UploadedSnapshotInfo info,
        SnapshotBlockIndex? prebuiltIndex,
        CancellationToken cancellationToken)
    {
        string? indexKey = null;
        if (_config.IncrementalEnabled && info.RawBytes >= _config.IncrementalMinBytes)
        {
            var blockIndex = prebuiltIndex;
            if (blockIndex is null)
            {
                var built = await IncrementalSnapshotCodec.BuildIndexFromFileAsync(snapshot.FilePath, null, cancellationToken);
                if (built is SnapshotBlockIndex idx)
                {
                    blockIndex = idx;
                }
            }

            if (blockIndex is not null && string.Equals(blockIndex.RawSha256, info.RawSha256, StringComparison.OrdinalIgnoreCase))
            {
                indexKey = BackupObjectStorage.IndexObjectKey(target.ProjectId, target.DatabaseName, target.BackupId);
                await TryUploadIndexAsync(indexKey, blockIndex, cancellationToken);
            }
        }

        var record = new BackupRecord(
            target.BackupId,
            target.ProjectId,
            target.DatabaseName,
            target.DatabaseKey,
            BackupStatus.Completed,
            _storage.Backend,
            objectKey,
            info.RawBytes,
            info.CompressedBytes,
            info.RawSha256,
            info.CompressedSha256,
            snapshot.LastSeq,
            snapshot.MaxHlc,
            _engine.NodeId,
            target.Label)
        {
            Format = BackupFormat.Full,
            ChainDepth = 0,
        };
        return await PersistBackupRecordAsync(target, record, indexKey);
    }

    private async ValueTask TryUploadIndexAsync(string indexKey, SnapshotBlockIndex index, CancellationToken cancellationToken)
    {
        var uploaded = await IncrementalSnapshotCodec.UploadIndexAsync(_storage.Client, indexKey, index, cancellationToken);
        var error = uploaded switch
        {
            ObjectPutResult => null,
            SnapshotCodecError codec => codec.Reason,
            StorageError storage => $"{storage.Code} {storage.Detail}",
        };
        if (error is not null)
        {
            LogIndexUploadFailed(_logger, indexKey, error);
        }
    }

    private bool IsEligibleParent(BackupInfo parent) =>
        parent.Status == BackupStatus.Completed
        && string.Equals(parent.StorageBackend, _storage.Backend, StringComparison.Ordinal)
        && parent.ChainDepth < _config.MaxIncrementalChainDepth
        && parent.RawBytes >= SnapshotStreamCodec.MagicLength
        && parent.RawSha256 is { Length: 64 };

    private async ValueTask<BackupInfo?> FindLatestCompletedBackupAsync(string projectId, string databaseName, CancellationToken cancellationToken)
    {
        await foreach (var item in EnumerateBackupsAsync(projectId, databaseName, static _ => { }, cancellationToken))
        {
            if (item.Status == BackupStatus.Completed)
            {
                return item;
            }
        }

        return null;
    }

    private async ValueTask<List<BackupInfo>?> FindAvailableChainAsync(BackupInfo latest, CancellationToken cancellationToken)
    {
        var resolved = await ResolveChainAsync(latest, cancellationToken);
        if (resolved is not List<BackupInfo> chain || chain.Count == 0)
        {
            return null;
        }

        for (var i = 0; i < chain.Count; i++)
        {
            var step = chain[i];
            if (step.RawBytes < SnapshotStreamCodec.MagicLength || step.RawBytes > _config.MaxBytes
                || step.CompressedBytes <= 0 || step.CompressedBytes > _config.MaxBytes
                || step.RawSha256 is not { Length: 64 } || step.CompressedSha256 is not { Length: 64 })
            {
                return null;
            }

            var ok = await _storage.Client.HeadAsync(step.ObjectKey, cancellationToken) switch
            {
                ObjectHead head => head.SizeBytes == step.CompressedBytes,
                ObjectNotFound => false,
                StorageError => false,
            };
            if (!ok)
            {
                return null;
            }
        }

        return chain;
    }

    private async ValueTask<ResolveChainOutcome> ResolveChainAsync(
        BackupInfo leaf,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, BackupInfo>? knownById = null)
    {
        var reversed = new List<BackupInfo>();
        var visited = new HashSet<string>(StringComparer.Ordinal);
        var current = leaf;
        while (true)
        {
            if (!visited.Add(current.Id))
            {
                return new BackupCorrupt($"Backup '{leaf.Id}' contains a cycle in its incremental chain.");
            }

            if (reversed.Count >= MaxSupportedChainDepth)
            {
                return new BackupCorrupt($"Backup '{leaf.Id}' exceeds the maximum supported chain depth.");
            }

            if (current.Status != BackupStatus.Completed)
            {
                return new BackupCorrupt($"Ancestor backup '{current.Id}' is not completed.");
            }

            reversed.Add(current);
            if (!IsIncremental(current))
            {
                break;
            }

            if (string.IsNullOrEmpty(current.ParentBackupId))
            {
                return new BackupCorrupt($"Incremental backup '{current.Id}' is missing its parent reference.");
            }

            BackupInfo? parent;
            if (knownById is not null)
            {
                if (!knownById.TryGetValue(current.ParentBackupId, out parent))
                {
                    return new BackupCorrupt($"Parent backup '{current.ParentBackupId}' of '{current.Id}' is missing.");
                }
            }
            else
            {
                var lookup = await _store.GetAsync(leaf.ProjectId, leaf.DatabaseName, current.ParentBackupId, cancellationToken);
                ResolveChainOutcome? lookupFailure = lookup switch
                {
                    BackupInfo => null,
                    BackupNotFound => new BackupCorrupt($"Parent backup '{current.ParentBackupId}' of '{current.Id}' is missing."),
                    BackupStorageFailure failure => failure,
                };
                if (lookupFailure is { } failedLookup)
                {
                    return failedLookup;
                }

                parent = lookup switch
                {
                    BackupInfo found => found,
                    BackupNotFound => null,
                    BackupStorageFailure => null,
                };
            }

            if (parent is null)
            {
                return new BackupCorrupt($"Parent backup '{current.ParentBackupId}' of '{current.Id}' is missing.");
            }

            current = parent;
        }

        reversed.Reverse();
        return reversed;
    }

    private async ValueTask<MaterializeOutcome> MaterializeBackupToPathAsync(
        BackupInfo target,
        string rawPath,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, BackupInfo>? knownById = null)
    {
        if (!IsIncremental(target))
        {
            return await DownloadFullBackupToPathAsync(target, rawPath, cancellationToken);
        }

        var resolved = await ResolveChainAsync(target, cancellationToken, knownById);
        MaterializeOutcome? resolveFailure = resolved switch
        {
            List<BackupInfo> => null,
            BackupCorrupt corrupt => corrupt,
            BackupStorageFailure failure => failure,
        };
        if (resolveFailure is { } failedResolve)
        {
            return failedResolve;
        }

        var chain = resolved switch
        {
            List<BackupInfo> found => found,
            BackupCorrupt => [],
            BackupStorageFailure => [],
        };

        long peakRawBytes = 0;
        for (var i = 0; i < chain.Count; i++)
        {
            var step = chain[i];
            if (step.RawBytes > _config.MaxBytes)
            {
                return new BackupTooLarge($"Backup '{step.Id}' expands to {step.RawBytes} bytes; TS_BACKUPS_MAX_BYTES is {_config.MaxBytes}.");
            }

            if (step.CompressedBytes <= 0 || step.CompressedBytes > _config.MaxBytes)
            {
                return step.CompressedBytes > _config.MaxBytes
                    ? new BackupTooLarge($"Backup '{step.Id}' is {step.CompressedBytes} compressed bytes; TS_BACKUPS_MAX_BYTES is {_config.MaxBytes}.")
                    : new BackupCorrupt($"Backup '{step.Id}' has invalid recorded compressed size.");
            }

            if (step.CompressedSha256 is not { Length: > 0 } || step.RawSha256 is not { Length: 64 })
            {
                return new BackupCorrupt($"Backup '{step.Id}' has no recorded checksum.");
            }

            if (step.RawBytes > peakRawBytes)
            {
                peakRawBytes = step.RawBytes;
            }
        }

        var targetDir = Path.GetDirectoryName(rawPath) ?? _config.WorkDirectory;
        if (!HasSnapshotSpace(targetDir, peakRawBytes))
        {
            return new BackupStorageFailure("Insufficient free disk space to reconstruct incremental backup.");
        }

        var baseStep = chain[0];
        var baseDownloaded = await DownloadFullBackupToPathAsync(baseStep, rawPath, cancellationToken);
        if (baseDownloaded is not DecompressedSnapshotInfo)
        {
            return baseDownloaded;
        }

        var prevSha = baseStep.RawSha256!;
        var prevBytes = baseStep.RawBytes;
        for (var i = 1; i < chain.Count; i++)
        {
            var deltaStep = chain[i];
            var applied = await IncrementalSnapshotCodec.DownloadAndApplyDeltaAsync(
                _storage.Client,
                deltaStep.ObjectKey,
                rawPath,
                prevSha,
                prevBytes,
                deltaStep.RawSha256,
                deltaStep.RawBytes,
                deltaStep.CompressedSha256,
                deltaStep.CompressedBytes,
                _config.MaxBytes,
                cancellationToken);
            switch (applied)
            {
                case AppliedDeltaInfo done:
                    prevSha = done.TargetRawSha256;
                    prevBytes = done.TargetRawBytes;
                    break;
                case Storage.SnapshotNotFound:
                    return new BackupCorrupt($"Incremental backup object '{deltaStep.ObjectKey}' is missing from storage.");
                case SnapshotCorrupt corrupt:
                    return new BackupCorrupt(corrupt.Reason);
                case StorageError { Code: StorageError.TooLargeCode }:
                    return new BackupCorrupt("Incremental backup object is larger than its recorded size.");
                case StorageError error:
                    return new BackupStorageFailure($"Downloading incremental backup failed: {error.Code} {error.Detail}");
            }
        }

        var verified = await IncrementalSnapshotCodec.VerifySqliteFileAsync(rawPath, target.RawBytes, target.RawSha256!, cancellationToken);
        return verified switch
        {
            VerifiedSnapshotFile ok => new DecompressedSnapshotInfo(rawPath, ok.RawBytes, target.CompressedBytes, ok.RawSha256, target.CompressedSha256!),
            SnapshotCorrupt corrupt => new BackupCorrupt(corrupt.Reason),
            StorageError error => new BackupStorageFailure($"Verifying reconstructed backup failed: {error.Code} {error.Detail}"),
        };
    }

    private async ValueTask<MaterializeOutcome> DownloadFullBackupToPathAsync(
        BackupInfo info,
        string rawPath,
        CancellationToken cancellationToken)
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

        var rawLimit = info.RawBytes > 0 ? info.RawBytes : _config.MaxBytes;
        var targetDir = Path.GetDirectoryName(rawPath) ?? _config.WorkDirectory;
        if (!HasSnapshotSpace(targetDir, rawLimit))
        {
            return new BackupStorageFailure("Insufficient free disk space for a safe database restore.");
        }

        var downloaded = await _codec.DownloadAndDecompressAsync(
            _storage.Client,
            info.ObjectKey,
            rawPath,
            info.RawSha256,
            info.CompressedSha256,
            rawLimit,
            info.CompressedBytes,
            durable: false,
            pace: null,
            cancellationToken);
        return downloaded switch
        {
            DecompressedSnapshotInfo raw when raw.CompressedBytes != info.CompressedBytes =>
                new BackupCorrupt($"Backup object is {raw.CompressedBytes} bytes; expected {info.CompressedBytes}."),
            DecompressedSnapshotInfo raw when info.RawBytes > 0 && raw.RawBytes != info.RawBytes =>
                new BackupCorrupt($"Backup expands to {raw.RawBytes} bytes; expected {info.RawBytes}."),
            DecompressedSnapshotInfo raw => raw,
            Storage.SnapshotNotFound => new BackupCorrupt($"Backup object '{info.ObjectKey}' is missing from storage."),
            SnapshotCorrupt corrupt => new BackupCorrupt(corrupt.Reason),
            StorageError { Code: StorageError.TooLargeCode } =>
                new BackupCorrupt("Backup object is larger than its recorded size."),
            StorageError error => new BackupStorageFailure($"Downloading the backup failed: {error.Code} {error.Detail}"),
        };
    }

    private async ValueTask<BackupDownloadOutcome> OpenIncrementalDownloadAsync(BackupInfo info, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_config.WorkDirectory);
        var token = Ulid.NewUlid(_timeProvider.GetUtcNow()).ToString();
        var rawPath = Path.Combine(_config.WorkDirectory, $"{info.Id}.{token}.materialize.sqlite");
        var zstPath = Path.Combine(_config.WorkDirectory, $"{info.Id}.{token}.download.sqlite.zst");
        var transferred = false;
        try
        {
            var materialized = await MaterializeBackupToPathAsync(info, rawPath, cancellationToken);
            switch (materialized)
            {
                case DecompressedSnapshotInfo:
                    break;
                case BackupCorrupt corrupt:
                    return corrupt;
                case BackupTooLarge tooLarge:
                    return new BackupConflict(tooLarge.Message);
                case BackupStorageFailure failure:
                    return failure;
            }

            var compressed = await IncrementalSnapshotCodec.CompressFileToTempAsync(rawPath, zstPath, cancellationToken);
            return compressed switch
            {
                CompressedSnapshotFile file => TransferDownloadFile(file, $"{info.DatabaseName}-{info.Id}.snapshot.zst", out transferred),
                SnapshotCodecError error => new BackupStorageFailure($"Compressing backup for download failed: {error.Reason}"),
            };
        }
        finally
        {
            StorageStreams.DeleteQuietly(rawPath);
            if (!transferred)
            {
                StorageStreams.DeleteQuietly(zstPath);
            }
        }
    }

    private static BackupDownload TransferDownloadFile(CompressedSnapshotFile file, string fileName, out bool transferred)
    {
        transferred = true;
        return BackupDownload.ForLocalFile(
            file.Path,
            file.CompressedBytes,
            file.CompressedSha256,
            fileName,
            new TempDownloadCleaner(file.Path),
            preVerified: true);
    }

    private sealed class TempDownloadCleaner(string path) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            StorageStreams.DeleteQuietly(path);
            return ValueTask.CompletedTask;
        }
    }

    [LoggerMessage(EventId = 7530, Level = LogLevel.Information, Message = "Incremental backup of {DatabaseKey} fell back to full: {Reason}")]
    private static partial void LogIncrementalFallback(ILogger logger, string databaseKey, string reason);

    [LoggerMessage(EventId = 7531, Level = LogLevel.Warning, Message = "Uploading block index {IndexKey} failed: {Reason}")]
    private static partial void LogIndexUploadFailed(ILogger logger, string indexKey, string reason);
}
