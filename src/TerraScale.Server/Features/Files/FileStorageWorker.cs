using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Features.Replication;
using TerraScale.Storage;

namespace TerraScale.Server.Features.Files;

public sealed partial class FileStorageWorker(
    FileCatalogStore catalog,
    FileObjectService files,
    TieredStorageConfig tiering,
    PeerDiscovery discovery,
    ReplicationCoordinator coordinator,
    TimeProvider timeProvider,
    ILogger<FileStorageWorker> logger) : BackgroundService
{
    private const int DeleteBatchLimit = 1000;
    private const int AbortBatchLimit = 100;
    private const int PurgeBatchLimit = 20;
    private const int BridgeBatchLimit = 100;
    private const int EvictionBatchLimit = 250;

    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CatalogMaintenanceInterval = TimeSpan.FromMinutes(10);

    private long _nextCatalogMaintenance;
    private long _earliestCatalogMaintenance;
    private bool _catalogMaintainedWithReadyIndex;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var initialMaintenanceAt = timeProvider.GetTimestamp() + (long)(CatalogMaintenanceInterval.TotalSeconds * timeProvider.TimestampFrequency);
        _nextCatalogMaintenance = initialMaintenanceAt;
        _earliestCatalogMaintenance = initialMaintenanceAt;
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await RunPassAsync(stoppingToken);
                await files.WaitForJobSignalAsync(PollInterval, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            await ShutdownAsync();
        }
    }

    private async ValueTask RunPassAsync(CancellationToken cancellationToken)
    {
        await RunStepAsync("flush_touches", FlushTouchesAsync, cancellationToken);
        await RunStepAsync("purge_deleted_projects", catalog.DrainProjectPurgesAsync, cancellationToken);
        await RunStepAsync("delete_blob_jobs", DrainDeleteBlobJobsAsync, cancellationToken);
        await RunStepAsync("abort_multipart_jobs", DrainAbortMultipartJobsAsync, cancellationToken);
        await RunStepAsync("purge_prefix_jobs", DrainPurgePrefixJobsAsync, cancellationToken);
        await RunStepAsync("purge_bucket_jobs", DrainPurgeBucketJobsAsync, cancellationToken);
        await RunStepAsync("legacy_bridge_jobs", DrainLegacyBridgeJobsAsync, cancellationToken);
        await RunStepAsync("legacy_reimport", ReimportLegacyAsync, cancellationToken);
        if (files.IsRemoteEnabled)
        {
            await RunStepAsync("evict_local_cache", EvictIdleLocalCacheAsync, cancellationToken);
        }

        await RunStepAsync("maintain_catalog", MaintainCatalogAsync, cancellationToken);
    }

    private async ValueTask MaintainCatalogAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetTimestamp();
        if (now < _earliestCatalogMaintenance)
        {
            return;
        }

        var configured = ConfiguredPeerNodes();
        var tracked = coordinator.GetTrackedPeerNodes();
        var readyTransition = configured is { Length: > 0 } && tracked is not null && !_catalogMaintainedWithReadyIndex;
        if (!readyTransition && now < _nextCatalogMaintenance)
        {
            return;
        }

        _nextCatalogMaintenance = now + (long)(CatalogMaintenanceInterval.TotalSeconds * timeProvider.TimestampFrequency);
        if (tracked is not null)
        {
            _catalogMaintainedWithReadyIndex = true;
        }

        var outcome = await catalog.CheckpointAsync(configured, cancellationToken, trackedPeers: tracked);
        var error = outcome switch
        {
            bool => null,
            FileCatalogStorageError err => err.Message,
        };
        if (error is not null)
        {
            LogWorkerStepWarning(logger, "maintain_catalog", error);
        }
    }

    private async ValueTask DrainPurgeBucketJobsAsync(CancellationToken cancellationToken)
    {
        var listed = await catalog.ListDueJobsAsync(StorageJobKind.PurgeBucket, PurgeBatchLimit, cancellationToken);
        var jobs = listed switch
        {
            IReadOnlyList<StorageJobRecord> items => items,
            FileCatalogStorageError err => LogEmptyJobs("purge_bucket_jobs", err.Message),
        };
        for (var i = 0; i < jobs.Count; i++)
        {
            var job = jobs[i];
            var more = true;
            while (more)
            {
                var purged = await catalog.PurgeBucketBatchAsync(job.TargetKey, cancellationToken);
                if (purged is FileCatalogStorageError failure)
                {
                    _ = await catalog.RescheduleJobAsync(job, failure.Message, cancellationToken);
                    LogWorkerStepWarning(logger, "purge_bucket_jobs", failure.Message);
                    break;
                }

                more = purged is PurgeBatchProgress { More: true };
            }
        }
    }

    private async ValueTask ReimportLegacyAsync(CancellationToken cancellationToken)
    {
        if (files.BlobClient.Uploads is { Exhausted: true } || !catalog.TakeLegacyReimport())
        {
            return;
        }

        if (await catalog.MigrateFromSystemStoreAsync(cancellationToken) is FileCatalogStorageError failure)
        {
            catalog.RequeueLegacyReimport();
            LogWorkerStepWarning(logger, "legacy_reimport", failure.Message);
        }
    }

    private async ValueTask DrainLegacyBridgeJobsAsync(CancellationToken cancellationToken)
    {
        var listed = await catalog.ListDueJobsAsync(StorageJobKind.LegacyBridge, BridgeBatchLimit, cancellationToken);
        var jobs = listed switch
        {
            IReadOnlyList<StorageJobRecord> items => items,
            FileCatalogStorageError err => LogEmptyJobs("legacy_bridge_jobs", err.Message),
        };
        for (var i = 0; i < jobs.Count; i++)
        {
            var job = jobs[i];
            var ran = await catalog.RunLegacyBridgeJobAsync(job, cancellationToken);
            var settled = ran switch
            {
                bool => await catalog.CompleteJobAsync(job.JobId, cancellationToken),
                FileJobRetry retry => await catalog.RescheduleJobAsync(job, retry.Reason, cancellationToken),
            };
            if (ran is FileJobRetry failed)
            {
                LogWorkerStepWarning(logger, "legacy_bridge_jobs", $"{job.TargetKey} (attempt {job.Attempts + 1}): {failed.Reason}");
            }

            if (settled is FileCatalogStorageError settleError)
            {
                LogWorkerStepWarning(logger, "legacy_bridge_jobs", settleError.Message);
            }
        }
    }

    private string[]? ConfiguredPeerNodes()
    {
        if (!discovery.IsConfigured)
        {
            return null;
        }

        var peers = discovery.GetPeers();
        var nodes = new string[peers.Count];
        for (var i = 0; i < peers.Count; i++)
        {
            nodes[i] = peers[i].Node;
        }

        return nodes;
    }

    private async ValueTask RunStepAsync(
        string step,
        Func<CancellationToken, ValueTask> action,
        CancellationToken cancellationToken)
    {
        try
        {
            await action(cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            LogWorkerStepException(logger, step, ex);
        }
    }

    private async ValueTask FlushTouchesAsync(CancellationToken cancellationToken)
    {
        var flushed = await catalog.FlushPendingTouchesAsync(cancellationToken);
        var error = flushed switch
        {
            bool => null,
            FileCatalogStorageError err => err.Message,
        };
        if (error is not null)
        {
            LogWorkerStepWarning(logger, "flush_touches", error);
        }
    }

    private async ValueTask DrainDeleteBlobJobsAsync(CancellationToken cancellationToken)
    {
        var listed = await catalog.ListDueJobsAsync(StorageJobKind.DeleteBlob, DeleteBatchLimit, cancellationToken);
        var due = listed switch
        {
            IReadOnlyList<StorageJobRecord> items => items,
            FileCatalogStorageError err => LogEmptyJobs("list_delete_blob_jobs", err.Message),
        };
        if (due.Count == 0)
        {
            return;
        }

        var claimed = await catalog.ClaimDeleteJobsAsync(due, cancellationToken);
        var jobs = claimed switch
        {
            IReadOnlyList<StorageJobRecord> items => items,
            FileCatalogStorageError err => LogEmptyJobs("claim_delete_blob_jobs", err.Message),
        };
        if (jobs.Count == 0)
        {
            return;
        }

        var distinctKeys = new List<string>(jobs.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < jobs.Count; i++)
        {
            if (seen.Add(jobs[i].TargetKey))
            {
                distinctKeys.Add(jobs[i].TargetKey);
            }
        }

        var outcome = await files.BlobClient.DeleteBatchAsync(distinctKeys, cancellationToken);
        var succeededJobIds = new List<string>(jobs.Count);
        var succeededStorageKeys = new List<string>(jobs.Count);
        switch (outcome)
        {
            case BatchDeleteResult batchResult:
                await ProcessBatchDeleteResultAsync(
                    jobs,
                    batchResult,
                    succeededJobIds,
                    succeededStorageKeys,
                    cancellationToken);
                break;
            case StorageError { Code: StorageError.InvalidKeyCode } invalidErr:
                LogWorkerStepWarning(logger, "delete_blob_batch_invalid_key_fallback", invalidErr.Detail);
                await DeleteIndividuallyAsync(
                    jobs,
                    distinctKeys,
                    succeededJobIds,
                    succeededStorageKeys,
                    cancellationToken);
                break;
            case StorageError err:
                var batchError = $"{err.Code}: {err.Detail}";
                LogWorkerStepWarning(logger, "delete_blob_batch", batchError);
                for (var i = 0; i < jobs.Count; i++)
                {
                    _ = await catalog.RescheduleJobAsync(jobs[i], batchError, cancellationToken);
                }

                return;
        }

        if (succeededJobIds.Count > 0)
        {
            var completed = await catalog.CompleteDeleteJobsAndCleanupBlobsAsync(
                succeededJobIds,
                succeededStorageKeys,
                cancellationToken);
            var completeError = completed switch
            {
                bool => null,
                FileCatalogStorageError err => err.Message,
            };
            if (completeError is not null)
            {
                LogWorkerStepWarning(logger, "complete_delete_blob_jobs", completeError);
            }
        }

        if (due.Count >= DeleteBatchLimit && !cancellationToken.IsCancellationRequested)
        {
            files.SignalJobs();
        }
    }

    private async ValueTask ProcessBatchDeleteResultAsync(
        IReadOnlyList<StorageJobRecord> jobs,
        BatchDeleteResult batchResult,
        List<string> succeededJobIds,
        List<string> succeededStorageKeys,
        CancellationToken cancellationToken)
    {
        var failedByKey = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < batchResult.Failures.Count; i++)
        {
            var failure = batchResult.Failures[i];
            failedByKey[failure.Key] = $"{failure.Code}: {failure.Message}";
        }

        for (var i = 0; i < jobs.Count; i++)
        {
            var job = jobs[i];
            if (failedByKey.TryGetValue(job.TargetKey, out var failureReason))
            {
                _ = await catalog.RescheduleJobAsync(job, failureReason, cancellationToken);
                continue;
            }

            if (files.IsRemoteEnabled && job.Payload is { Length: > 0 } blobId)
            {
                await RemoveDeletedBlobFromCacheAsync(blobId, cancellationToken);
            }

            succeededJobIds.Add(job.JobId);
            succeededStorageKeys.Add(job.TargetKey);
        }
    }

    private async ValueTask DeleteIndividuallyAsync(
        IReadOnlyList<StorageJobRecord> jobs,
        List<string> distinctKeys,
        List<string> succeededJobIds,
        List<string> succeededStorageKeys,
        CancellationToken cancellationToken)
    {
        var transientErrors = new Dictionary<string, string>(StringComparer.Ordinal);
        var invalidKeys = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < distinctKeys.Count; i++)
        {
            var key = distinctKeys[i];
            var single = await files.BlobClient.DeleteAsync(key, cancellationToken);
            switch (single)
            {
                case ObjectDeleted:
                    break;
                case StorageError { Code: StorageError.InvalidKeyCode } keyErr:
                    invalidKeys[key] = keyErr.Detail;
                    break;
                case StorageError err:
                    transientErrors[key] = $"{err.Code}: {err.Detail}";
                    break;
            }
        }

        for (var i = 0; i < jobs.Count; i++)
        {
            var job = jobs[i];
            if (transientErrors.TryGetValue(job.TargetKey, out var failureReason))
            {
                _ = await catalog.RescheduleJobAsync(job, failureReason, cancellationToken);
                continue;
            }

            if (invalidKeys.TryGetValue(job.TargetKey, out var invalidReason))
            {
                LogInvalidDeleteJobDiscarded(logger, job.JobId, job.TargetKey, invalidReason);
            }

            if (files.IsRemoteEnabled && job.Payload is { Length: > 0 } blobId)
            {
                await RemoveDeletedBlobFromCacheAsync(blobId, cancellationToken);
            }

            succeededJobIds.Add(job.JobId);
            succeededStorageKeys.Add(job.TargetKey);
        }
    }

    private async ValueTask RemoveDeletedBlobFromCacheAsync(string blobId, CancellationToken cancellationToken)
    {
        var cachedOutcome = await catalog.TryGetCachedBlobAsync(blobId, cancellationToken);
        var cached = cachedOutcome switch
        {
            LocalCacheRecord rec => rec,
            FileCatalogNotFound => null,
            FileCatalogStorageError => null,
        };
        if (cached is null)
        {
            return;
        }

        files.DeleteLocalCacheFile(cached.LocalPath);
        _ = await catalog.RemoveCachedBlobAsync(blobId, cancellationToken);
        files.AdjustCachedBytesEstimate(-cached.SizeBytes);
    }

    private async ValueTask DrainAbortMultipartJobsAsync(CancellationToken cancellationToken)
    {
        var listed = await catalog.ListDueJobsAsync(StorageJobKind.AbortMultipart, AbortBatchLimit, cancellationToken);
        var jobs = listed switch
        {
            IReadOnlyList<StorageJobRecord> items => items,
            FileCatalogStorageError err => LogEmptyJobs("list_abort_multipart_jobs", err.Message),
        };
        for (var i = 0; i < jobs.Count; i++)
        {
            var job = jobs[i];
            if (string.IsNullOrEmpty(job.Payload))
            {
                _ = await catalog.CompleteJobAsync(job.JobId, cancellationToken);
                continue;
            }

            var aborted = await files.BlobClient.AbortMultipartUploadAsync(job.TargetKey, job.Payload, cancellationToken);
            var failure = aborted switch
            {
                ObjectDeleted => null,
                StorageError err => $"{err.Code}: {err.Detail}",
            };
            if (failure is null)
            {
                _ = await catalog.CompleteJobAsync(job.JobId, cancellationToken);
            }
            else
            {
                LogWorkerStepWarning(logger, "abort_multipart", failure);
                _ = await catalog.RescheduleJobAsync(job, failure, cancellationToken);
            }
        }
    }

    private async ValueTask DrainPurgePrefixJobsAsync(CancellationToken cancellationToken)
    {
        var listed = await catalog.ListDueJobsAsync(StorageJobKind.PurgePrefix, PurgeBatchLimit, cancellationToken);
        var jobs = listed switch
        {
            IReadOnlyList<StorageJobRecord> items => items,
            FileCatalogStorageError err => LogEmptyJobs("list_purge_prefix_jobs", err.Message),
        };
        for (var i = 0; i < jobs.Count; i++)
        {
            var job = jobs[i];
            var failure = await PurgePrefixAsync(job.TargetKey, cancellationToken);
            if (failure is null)
            {
                _ = await catalog.CompleteJobAsync(job.JobId, cancellationToken);
            }
            else
            {
                LogWorkerStepWarning(logger, "purge_prefix", failure);
                _ = await catalog.RescheduleJobAsync(job, failure, cancellationToken);
            }
        }
    }

    private async ValueTask<string?> PurgePrefixAsync(string prefix, CancellationToken cancellationToken)
    {
        string? continuationToken = null;
        while (true)
        {
            var pageOutcome = await files.BlobClient.ListPageAsync(
                new ObjectListOptions(Prefix: prefix, ContinuationToken: continuationToken, MaxKeys: DeleteBatchLimit),
                cancellationToken);
            var pageError = pageOutcome switch
            {
                ObjectListPage => null,
                StorageError err => $"{err.Code}: {err.Detail}",
            };
            if (pageError is not null)
            {
                return pageError;
            }

            var page = pageOutcome switch
            {
                ObjectListPage listed => listed,
                StorageError => new ObjectListPage([], [], false, null),
            };
            if (page.Objects.Count > 0)
            {
                var keys = new string[page.Objects.Count];
                for (var i = 0; i < page.Objects.Count; i++)
                {
                    keys[i] = page.Objects[i].Key;
                }

                var deleted = await files.BlobClient.DeleteBatchAsync(keys, cancellationToken);
                var deleteError = deleted switch
                {
                    BatchDeleteResult res when res.Failures.Count == 0 => null,
                    BatchDeleteResult res => $"{res.Failures[0].Code}: {res.Failures[0].Message}",
                    StorageError err => $"{err.Code}: {err.Detail}",
                };
                if (deleteError is not null)
                {
                    return deleteError;
                }
            }

            if (!page.IsTruncated || string.IsNullOrEmpty(page.NextContinuationToken))
            {
                return null;
            }

            continuationToken = page.NextContinuationToken;
        }
    }

    private async ValueTask EvictIdleLocalCacheAsync(CancellationToken cancellationToken)
    {
        var total = await catalog.GetTotalCachedBytesAsync(cancellationToken);
        files.SetCachedBytesEstimate(total);

        if (total > files.MaxCacheBytes / 2)
        {
            var cutoff = timeProvider.GetUtcNow() - tiering.BlobIdleAfter;
            var listed = await catalog.ListEvictionCandidatesAsync(cutoff, EvictionBatchLimit, cancellationToken);
            var candidates = listed switch
            {
                IReadOnlyList<LocalCacheRecord> items => items,
                FileCatalogStorageError err => LogEmptyCache(err.Message),
            };
            for (var i = 0; i < candidates.Count; i++)
            {
                var entry = candidates[i];
                files.DeleteLocalCacheFile(entry.LocalPath);
                var removed = await catalog.RemoveCachedBlobAsync(entry.BlobId, cancellationToken);
                var ok = removed switch
                {
                    bool => true,
                    FileCatalogStorageError err => LogRemoveCacheFailure(err.Message),
                };
                if (ok)
                {
                    total = Math.Max(0L, total - entry.SizeBytes);
                }
            }

            if (candidates.Count > 0)
            {
                total = await catalog.GetTotalCachedBytesAsync(cancellationToken);
                files.SetCachedBytesEstimate(total);
            }
        }

        while (total > files.MaxCacheBytes && !cancellationToken.IsCancellationRequested)
        {
            var lruListed = await catalog.ListEvictionCandidatesAsync(
                DateTimeOffset.MaxValue,
                EvictionBatchLimit,
                cancellationToken);
            var lruCandidates = lruListed switch
            {
                IReadOnlyList<LocalCacheRecord> items => items,
                FileCatalogStorageError err => LogEmptyCache(err.Message),
            };
            if (lruCandidates.Count == 0)
            {
                break;
            }

            var evictedAny = false;
            for (var i = 0; i < lruCandidates.Count && total > files.MaxCacheBytes; i++)
            {
                var entry = lruCandidates[i];
                files.DeleteLocalCacheFile(entry.LocalPath);
                var removed = await catalog.RemoveCachedBlobAsync(entry.BlobId, cancellationToken);
                var ok = removed switch
                {
                    bool => true,
                    FileCatalogStorageError err => LogRemoveCacheFailure(err.Message),
                };
                if (ok)
                {
                    total = Math.Max(0L, total - entry.SizeBytes);
                    evictedAny = true;
                }
            }

            files.SetCachedBytesEstimate(total);
            if (!evictedAny)
            {
                break;
            }
        }
    }

    private async ValueTask ShutdownAsync()
    {
        try
        {
            _ = await catalog.FlushPendingTouchesAsync(CancellationToken.None);
            _ = await catalog.CheckpointAsync(ConfiguredPeerNodes(), CancellationToken.None, trackedPeers: coordinator.GetTrackedPeerNodes());
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogShutdownFailed(logger, ex);
        }
    }

    private IReadOnlyList<StorageJobRecord> LogEmptyJobs(string step, string reason)
    {
        LogWorkerStepWarning(logger, step, reason);
        return [];
    }

    private IReadOnlyList<LocalCacheRecord> LogEmptyCache(string reason)
    {
        LogWorkerStepWarning(logger, "list_eviction_candidates", reason);
        return [];
    }

    private bool LogRemoveCacheFailure(string reason)
    {
        LogWorkerStepWarning(logger, "remove_cached_blob", reason);
        return false;
    }

    [LoggerMessage(EventId = 4171, Level = LogLevel.Warning, Message = "File storage worker step {Step} failed: {Reason}")]
    private static partial void LogWorkerStepWarning(ILogger logger, string step, string reason);

    [LoggerMessage(EventId = 4172, Level = LogLevel.Warning, Message = "File storage worker shutdown flush/checkpoint failed")]
    private static partial void LogShutdownFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 4173, Level = LogLevel.Error, Message = "File storage worker step {Step} threw an unhandled exception")]
    private static partial void LogWorkerStepException(ILogger logger, string step, Exception exception);

    [LoggerMessage(EventId = 4174, Level = LogLevel.Warning, Message = "Discarding invalid delete-blob job {JobId} for key {StorageKey}: {Reason}")]
    private static partial void LogInvalidDeleteJobDiscarded(ILogger logger, string jobId, string storageKey, string reason);
}
