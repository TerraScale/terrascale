using TerraScale.Storage;

namespace TerraScale.Server.Features.Backups;

public sealed partial class BackupService
{
    private async ValueTask<BackupStorageFailure?> DetachDependentChildrenAsync(BackupInfo deleted, CancellationToken cancellationToken)
    {
        var all = new List<BackupInfo>();
        string? listFailure = null;
        await foreach (var item in EnumerateBackupsAsync(deleted.ProjectId, deleted.DatabaseName, reason => listFailure ??= reason, cancellationToken))
        {
            all.Add(item);
        }

        if (listFailure is not null)
        {
            return new BackupStorageFailure($"Listing dependent backups failed: {listFailure}");
        }

        var children = new List<BackupInfo>();
        var byId = new Dictionary<string, BackupInfo>(all.Count, StringComparer.Ordinal);
        for (var i = 0; i < all.Count; i++)
        {
            var item = all[i];
            if (item.Status == BackupStatus.Completed)
            {
                byId[item.Id] = item;
                if (string.Equals(item.ParentBackupId, deleted.Id, StringComparison.Ordinal))
                {
                    children.Add(item);
                }
            }
        }

        if (children.Count == 0)
        {
            return null;
        }

        await _snapshotSlot.WaitAsync(cancellationToken);
        try
        {
            BackupInfo? grandParent = IsIncremental(deleted) && !string.IsNullOrEmpty(deleted.ParentBackupId)
                && byId.TryGetValue(deleted.ParentBackupId, out var gp)
                ? gp
                : null;

            for (var i = 0; i < children.Count; i++)
            {
                var child = children[i];
                BackupStorageFailure? stepFailure = null;
                if (grandParent is not null)
                {
                    var merged = await TryReparentChildByMergeAsync(deleted, child, grandParent, byId, cancellationToken);
                    switch (merged)
                    {
                        case ReparentMerged:
                            continue;
                        case ReparentNeedsPromotion:
                            break;
                        case BackupStorageFailure failure:
                            stepFailure = failure;
                            break;
                    }
                }

                if (stepFailure is not null)
                {
                    return stepFailure;
                }

                var promoted = await PromoteChildToFullAsync(child, byId, cancellationToken);
                if (promoted is not null)
                {
                    return promoted;
                }
            }

            return null;
        }
        finally
        {
            _snapshotSlot.Release();
        }
    }

    private readonly record struct ReparentMerged;

    private readonly record struct ReparentNeedsPromotion;

    private readonly union ReparentOutcome(ReparentMerged, ReparentNeedsPromotion, BackupStorageFailure);

    private async ValueTask<ReparentOutcome> TryReparentChildByMergeAsync(
        BackupInfo deletedParent,
        BackupInfo child,
        BackupInfo grandParent,
        Dictionary<string, BackupInfo> byId,
        CancellationToken cancellationToken)
    {
        var revision = Ulid.NewUlid(_timeProvider.GetUtcNow()).ToString();
        var mergedKey = BackupObjectStorage.DeltaObjectKey(child.ProjectId, child.DatabaseName, child.Id, revision);
        var merged = await IncrementalSnapshotCodec.MergeDeltasAndUploadAsync(
            _storage.Client,
            deletedParent.ObjectKey,
            deletedParent.CompressedBytes,
            deletedParent.CompressedSha256,
            child.ObjectKey,
            child.CompressedBytes,
            child.CompressedSha256,
            mergedKey,
            _config.MaxIncrementalDeltaRatio,
            _config.MaxBytes,
            _config.MaxBytes,
            _config.WorkDirectory,
            _timeProvider,
            cancellationToken);
        return merged switch
        {
            MergedDeltaInfo done => await FinishMergedChildAsync(child, grandParent, done, byId, cancellationToken),
            MergeFallbackRequired => new ReparentNeedsPromotion(),
            Storage.SnapshotNotFound nf => new BackupStorageFailure($"Cannot delete backup '{deletedParent.Id}' while dependent backup '{child.Id}' exists: missing object '{nf.Key}'."),
            SnapshotCorrupt corrupt => new BackupStorageFailure($"Cannot delete backup '{deletedParent.Id}' while dependent backup '{child.Id}' exists: {corrupt.Reason}"),
            StorageError error => new BackupStorageFailure($"Merging incremental backup '{child.Id}' failed: {error.Code} {error.Detail}"),
        };
    }

    private async ValueTask<ReparentOutcome> FinishMergedChildAsync(
        BackupInfo child,
        BackupInfo grandParent,
        MergedDeltaInfo done,
        Dictionary<string, BackupInfo> byId,
        CancellationToken cancellationToken)
    {
        _ = cancellationToken;
        var newBaseId = IsIncremental(grandParent) ? grandParent.BaseBackupId ?? grandParent.Id : grandParent.Id;
        var updatedRecord = ToRecord(child) with
        {
            ObjectKey = done.Key,
            CompressedBytes = done.CompressedBytes,
            CompressedSha256 = done.CompressedSha256,
            Format = BackupFormat.Incremental,
            BaseBackupId = newBaseId,
            ParentBackupId = grandParent.Id,
            ChainDepth = grandParent.ChainDepth + 1,
        };
        var saved = await _store.UpdateAsync(updatedRecord, CancellationToken.None);
        return saved switch
        {
            BackupInfo refreshed => await FinalizeMergedRecordAsync(child, done.Key, refreshed, byId),
            BackupStorageFailure failure => await DiscardAndFailReparentAsync(done.Key, failure),
        };
    }

    private async ValueTask<ReparentOutcome> FinalizeMergedRecordAsync(
        BackupInfo oldChild,
        string newKey,
        BackupInfo refreshed,
        Dictionary<string, BackupInfo> byId)
    {
        byId[refreshed.Id] = refreshed;
        if (await RecomputeDescendantsAsync(refreshed.Id, byId, CancellationToken.None) is { } descFailure)
        {
            return descFailure;
        }

        if (!string.Equals(oldChild.ObjectKey, newKey, StringComparison.Ordinal))
        {
            await DeleteObjectQuietlyAsync(oldChild.ObjectKey);
        }

        return new ReparentMerged();
    }

    private async ValueTask<ReparentOutcome> DiscardAndFailReparentAsync(string key, BackupStorageFailure failure)
    {
        await DeleteObjectQuietlyAsync(key);
        return failure;
    }

    private async ValueTask<BackupStorageFailure?> PromoteChildToFullAsync(
        BackupInfo child,
        Dictionary<string, BackupInfo> byId,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(_config.WorkDirectory);
        var rawPath = Path.Combine(_config.WorkDirectory, $"{child.Id}.{Ulid.NewUlid(_timeProvider.GetUtcNow())}.materialize.sqlite");
        try
        {
            var materialized = await MaterializeBackupToPathAsync(child, rawPath, cancellationToken, byId);
            BackupStorageFailure? materializeFailure = materialized switch
            {
                DecompressedSnapshotInfo => null,
                BackupCorrupt corrupt => new BackupStorageFailure($"Cannot promote dependent backup '{child.Id}': {corrupt.Message}"),
                BackupTooLarge tooLarge => new BackupStorageFailure($"Cannot promote dependent backup '{child.Id}': {tooLarge.Message}"),
                BackupStorageFailure failure => failure,
            };
            if (materializeFailure is not null)
            {
                return materializeFailure;
            }

            var fullKey = BackupObjectStorage.ObjectKey(child.ProjectId, child.DatabaseName, child.Id);
            var uploaded = await SnapshotStreamCodec.CompressAndUploadAsync(
                _storage.Client,
                fullKey,
                rawPath,
                new ObjectPutOptions(ContentType: BackupDownload.ContentType, MaxBytes: _config.MaxBytes, SkipSidecar: true),
                cancellationToken);
            return uploaded switch
            {
                UploadedSnapshotInfo ok when ok.CompressedBytes > _config.MaxBytes => await DiscardPromotedTooLargeAsync(child.Id, fullKey),
                UploadedSnapshotInfo ok => await SavePromotedChildAsync(child, fullKey, ok, byId),
                SnapshotCodecError error => new BackupStorageFailure($"Compressing promoted backup '{child.Id}' failed: {error.Reason}"),
                StorageError error => new BackupStorageFailure($"Uploading promoted backup '{child.Id}' failed: {error.Code} {error.Detail}"),
            };
        }
        finally
        {
            StorageStreams.DeleteQuietly(rawPath);
        }
    }

    private async ValueTask<BackupStorageFailure?> DiscardPromotedTooLargeAsync(string childId, string fullKey)
    {
        await DeleteObjectQuietlyAsync(fullKey);
        return new BackupStorageFailure($"Promoted backup '{childId}' exceeds TS_BACKUPS_MAX_BYTES ({_config.MaxBytes}).");
    }

    private async ValueTask<BackupStorageFailure?> SavePromotedChildAsync(
        BackupInfo child,
        string fullKey,
        UploadedSnapshotInfo fullInfo,
        Dictionary<string, BackupInfo> byId)
    {
        var updatedRecord = ToRecord(child) with
        {
            ObjectKey = fullKey,
            RawBytes = fullInfo.RawBytes,
            CompressedBytes = fullInfo.CompressedBytes,
            RawSha256 = fullInfo.RawSha256,
            CompressedSha256 = fullInfo.CompressedSha256,
            Format = BackupFormat.Full,
            BaseBackupId = null,
            ParentBackupId = null,
            ChainDepth = 0,
        };
        var saved = await _store.UpdateAsync(updatedRecord, CancellationToken.None);
        return saved switch
        {
            BackupInfo refreshed => await FinalizePromotedRecordAsync(child, fullKey, refreshed, byId),
            BackupStorageFailure failure => await DiscardPromotedAndFailAsync(fullKey, failure),
        };
    }

    private async ValueTask<BackupStorageFailure?> FinalizePromotedRecordAsync(
        BackupInfo oldChild,
        string fullKey,
        BackupInfo refreshed,
        Dictionary<string, BackupInfo> byId)
    {
        byId[refreshed.Id] = refreshed;
        if (await RecomputeDescendantsAsync(refreshed.Id, byId, CancellationToken.None) is { } descFailure)
        {
            return descFailure;
        }

        if (!string.Equals(oldChild.ObjectKey, fullKey, StringComparison.Ordinal))
        {
            await DeleteObjectQuietlyAsync(oldChild.ObjectKey);
        }

        return null;
    }

    private async ValueTask<BackupStorageFailure?> DiscardPromotedAndFailAsync(string fullKey, BackupStorageFailure failure)
    {
        await DeleteObjectQuietlyAsync(fullKey);
        return failure;
    }

    private async ValueTask<BackupStorageFailure?> RecomputeDescendantsAsync(
        string rootId,
        Dictionary<string, BackupInfo> byId,
        CancellationToken cancellationToken)
    {
        var queue = new Queue<string>();
        queue.Enqueue(rootId);
        var visited = new HashSet<string>(StringComparer.Ordinal) { rootId };
        while (queue.Count > 0)
        {
            var parentId = queue.Dequeue();
            if (!byId.TryGetValue(parentId, out var parent))
            {
                continue;
            }

            var expectedBase = IsIncremental(parent) ? parent.BaseBackupId ?? parent.Id : parent.Id;
            var expectedDepth = parent.ChainDepth + 1;
            var directChildren = new List<BackupInfo>();
            foreach (var candidate in byId.Values)
            {
                if (string.Equals(candidate.ParentBackupId, parentId, StringComparison.Ordinal) && visited.Add(candidate.Id))
                {
                    directChildren.Add(candidate);
                }
            }

            for (var i = 0; i < directChildren.Count; i++)
            {
                var desc = directChildren[i];
                if (!string.Equals(desc.BaseBackupId, expectedBase, StringComparison.Ordinal) || desc.ChainDepth != expectedDepth)
                {
                    var updated = await _store.UpdateAsync(
                        ToRecord(desc) with { BaseBackupId = expectedBase, ChainDepth = expectedDepth },
                        cancellationToken);
                    switch (updated)
                    {
                        case BackupInfo refreshed:
                            byId[refreshed.Id] = refreshed;
                            break;
                        case BackupStorageFailure failure:
                            return failure;
                    }
                }

                queue.Enqueue(desc.Id);
            }
        }

        return null;
    }

    private async ValueTask<bool> VerifyChainObjectsExistAsync(BackupInfo latest, CancellationToken cancellationToken)
    {
        var resolved = await ResolveChainAsync(latest, cancellationToken);
        if (resolved is not List<BackupInfo> chain || chain.Count == 0)
        {
            return false;
        }

        for (var i = 0; i < chain.Count; i++)
        {
            var step = chain[i];
            var ok = await _storage.Client.HeadAsync(step.ObjectKey, cancellationToken) switch
            {
                ObjectHead head => head.SizeBytes == step.CompressedBytes,
                ObjectNotFound => false,
                StorageError => false,
            };
            if (!ok)
            {
                return false;
            }
        }

        return true;
    }

    private async ValueTask DeleteObjectQuietlyAsync(string? key)
    {
        if (string.IsNullOrEmpty(key))
        {
            return;
        }

        using var timeout = new CancellationTokenSource(FailureCleanupTimeout, _timeProvider);
        _ = await _storage.Client.DeleteAsync(key, timeout.Token);
    }

    private static BackupRecord ToRecord(BackupInfo info) => new(
        info.Id,
        info.ProjectId,
        info.DatabaseName,
        info.DatabaseKey,
        info.Status,
        info.StorageBackend,
        info.ObjectKey,
        info.RawBytes,
        info.CompressedBytes,
        info.RawSha256,
        info.CompressedSha256,
        info.LastSeq,
        info.MaxHlc,
        info.CreatedByNode,
        info.Label)
    {
        Format = info.Format,
        BaseBackupId = info.BaseBackupId,
        ParentBackupId = info.ParentBackupId,
        ChainDepth = info.ChainDepth,
    };
}
