using TerraScale.Engine;
using TerraScale.Server.Infrastructure;
using TerraScale.Storage;

namespace TerraScale.Server.Features.Tiering;

internal readonly record struct PendingPurgePass(int Attempted, int Completed)
{
    public int StillPending => Attempted - Completed;

    public bool MayHaveMoreDue => Attempted >= PrefixPurgeStore.MaxBatch && Completed > 0;
}

public sealed partial class TieredStorageService
{
    private const int PurgeListBatch = 1000;

    private const int MaxPurgePages = 10_000;

    private readonly Lock _subscriptionLock = new();
    private readonly SemaphoreSlim _workSignal = new(0, 1);
    private IDisposable? _subscription;
    private IDisposable? _engineSubscription;

    public Task WhenCleanupIdleAsync() => Task.CompletedTask;

    public async ValueTask WaitForWorkAsync(TimeSpan interval, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var delay = Task.Delay(interval, _timeProvider, linked.Token);
        var signal = _workSignal.WaitAsync(linked.Token);
        await Task.WhenAny(delay, signal);
        await linked.CancelAsync();
        try
        {
            await Task.WhenAll(delay, signal);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return;
        }
    }

    public void SignalWork()
    {
        if (_workSignal.CurrentCount == 0)
        {
            try
            {
                _workSignal.Release();
            }
            catch (SemaphoreFullException)
            {
                return;
            }
        }
    }

    public async ValueTask<TierPurgeOutcome> PurgeDatabaseAsync(string databaseKey, CancellationToken cancellationToken)
    {
        if (ValidateDatabaseKey(databaseKey) is { } invalid)
        {
            return new TierStorageFailure(invalid.Message);
        }

        using var lease = await _snapshotGates.AcquireAsync(databaseKey, cancellationToken);
        _metadata.RemoveDatabase(databaseKey);
        var deleted = 0;
        if (_s3.IsEnabled)
        {
            var purged = await DeletePrefixAsync(NodePrefix(NodeId, databaseKey), cancellationToken);
            switch (purged)
            {
                case TierPurged done:
                    deleted += done.ObjectsDeleted;
                    break;
                case TierStorageFailure failure:
                    return failure;
            }

            foreach (var key in new[] { LegacyManifestKey(databaseKey), LegacySnapshotKey(databaseKey) })
            {
                var removed = await _s3.DeleteAsync(key, cancellationToken);
                var removeFailure = removed switch
                {
                    ObjectDeleted => (TierStorageFailure?)null,
                    StorageError error => new TierStorageFailure($"Deleting {key} failed: {error.Code} {error.Detail}"),
                };
                if (removeFailure is { } failedRemove)
                {
                    return failedRemove;
                }
            }
        }

        var cleared = await _store.DeleteAsync(databaseKey, cancellationToken);
        return cleared switch
        {
            TierStateSaved => new TierPurged(databaseKey, deleted),
            TierStorageFailure failure => failure,
        };
    }

    public async ValueTask<TierPurgeOutcome> PurgeProjectAsync(string projectId, CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDocumentId(projectId))
        {
            return new TierStorageFailure($"Project id '{projectId}' is not valid.");
        }

        _metadata.RemoveProject(projectId);
        var keyPrefix = SystemStore.ProjectDbKey(projectId, string.Empty);
        var deleted = 0;
        if (_s3.IsEnabled)
        {
            foreach (var prefix in new[] { $"dbs/{NodeId}/{keyPrefix}", $"dbs/{keyPrefix}" })
            {
                var purged = await DeletePrefixAsync(prefix, cancellationToken);
                switch (purged)
                {
                    case TierPurged done:
                        deleted += done.ObjectsDeleted;
                        break;
                    case TierStorageFailure failure:
                        return failure;
                }
            }
        }

        _store.ForgetAll();
        var statesFailure = await PurgeProjectStatesAsync(projectId, cancellationToken);
        return statesFailure is { } failedStates ? failedStates : new TierPurged(keyPrefix, deleted);
    }

    private const long UnknownPendingPurgeCount = -1;

    public async ValueTask<long> CountPendingPurgesAsync(CancellationToken cancellationToken)
    {
        if (!_purges.IsReady)
        {
            return 0;
        }

        var counted = await _purges.CountPendingAsync(cancellationToken);
        return counted switch
        {
            long pending => pending,
            TierStorageFailure => UnknownPendingPurgeCount,
        };
    }

    private async ValueTask EnqueuePurgeAsync(string prefix, string reason, CancellationToken cancellationToken)
    {
        if (!_s3.IsEnabled || StorageKeyRules.ValidatePrefix(prefix) is not null)
        {
            return;
        }

        var queued = await _purges.SchedulePrefixPurgeAsync(prefix, reason, cancellationToken);
        var error = queued switch
        {
            PurgeChangeSaved => null,
            TierStorageFailure failure => failure.Message,
        };
        if (error is not null)
        {
            LogPurgeFailed(_logger, prefix, $"could not enqueue purge: {error}");
        }

        SignalWork();
    }

    internal async ValueTask<PendingPurgePass> ProcessPendingPurgesAsync(CancellationToken cancellationToken)
    {
        if (!_s3.IsEnabled || !_purges.IsReady)
        {
            return default;
        }

        var due = await _purges.ListDueBatchAsync(cancellationToken);
        return due switch
        {
            IReadOnlyList<PendingPrefixPurge> purges => await AttemptDuePurgesAsync(purges, cancellationToken),
            TierStorageFailure failure => ReportQueueUnreadable(failure),
        };

        PendingPurgePass ReportQueueUnreadable(TierStorageFailure failure)
        {
            LogPurgeFailed(_logger, PrefixPurgeStore.Collection, failure.Message);
            return default;
        }
    }

    private async ValueTask<PendingPurgePass> AttemptDuePurgesAsync(IReadOnlyList<PendingPrefixPurge> purges, CancellationToken cancellationToken)
    {
        var completed = 0;
        foreach (var purge in purges)
        {
            var purged = await PurgePendingTargetAsync(purge.Prefix, cancellationToken);
            var recorded = purged switch
            {
                TierPurged done => await RecordPurgeCompletedAsync(purge, done, cancellationToken),
                TierStorageFailure failure => await SchedulePurgeRetryAsync(purge, failure, cancellationToken),
            };
            if (recorded == PurgeDisposition.Completed)
            {
                completed++;
            }
        }

        return new PendingPurgePass(Attempted: purges.Count, Completed: completed);
    }

    private enum PurgeDisposition { Completed, StillPending }

    private async ValueTask<PurgeDisposition> RecordPurgeCompletedAsync(PendingPrefixPurge purge, TierPurged done, CancellationToken cancellationToken)
    {
        var deleted = await _purges.DeleteCompletedAsync(purge, cancellationToken);
        var error = deleted switch
        {
            PurgeChangeSaved => null,
            TierStorageFailure failure => failure.Message,
        };
        if (error is not null)
        {
            LogPurgeFailed(_logger, purge.Prefix, $"Recording purge completion failed: {error}");
            return PurgeDisposition.StillPending;
        }

        LogPurged(_logger, purge.Prefix, done.ObjectsDeleted);
        return PurgeDisposition.Completed;
    }

    private async ValueTask<PurgeDisposition> SchedulePurgeRetryAsync(PendingPrefixPurge purge, TierStorageFailure failure, CancellationToken cancellationToken)
    {
        var rescheduled = await _purges.ScheduleRetryAsync(purge, failure.Message, cancellationToken);
        var message = rescheduled switch
        {
            PurgeChangeSaved => failure.Message,
            TierStorageFailure error => $"{failure.Message} Rescheduling failed: {error.Message}",
        };
        LogPurgeFailed(_logger, purge.Prefix, message);
        return PurgeDisposition.StillPending;
    }

    public async ValueTask ScheduleDatabasePurgeAsync(string databaseKey, CancellationToken cancellationToken)
    {
        if (ValidateDatabaseKey(databaseKey) is not null)
        {
            return;
        }

        using var lease = await _snapshotGates.AcquireAsync(databaseKey, cancellationToken);
        var clearance = await ClearDeletedResidencyAsync(databaseKey, cancellationToken);
        var queue = clearance switch
        {
            long => true,
            TierPurged => false,
            TierStorageFailure failure => QueueAfterFailure(failure),
        };
        if (!queue)
        {
            return;
        }

        _metadata.RemoveDatabase(databaseKey);
        await EnqueuePurgeAsync(NodePrefix(NodeId, databaseKey), $"database:{databaseKey}", cancellationToken);
        await EnqueuePurgeAsync(LegacyManifestKey(databaseKey), $"database:{databaseKey}", cancellationToken);
        await EnqueuePurgeAsync(LegacySnapshotKey(databaseKey), $"database:{databaseKey}", cancellationToken);

        bool QueueAfterFailure(TierStorageFailure failure)
        {
            LogPurgeFailed(_logger, databaseKey, $"could not clear storage state: {failure.Message}");
            return true;
        }
    }

    public async ValueTask ScheduleProjectPurgeAsync(string projectId, CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDocumentId(projectId))
        {
            return;
        }

        _metadata.RemoveProject(projectId);
        var keyPrefix = SystemStore.ProjectDbKey(projectId, string.Empty);
        _store.ForgetAll();
        await EnqueuePurgeAsync($"dbs/{NodeId}/{keyPrefix}", $"project:{projectId}", cancellationToken);
        await EnqueuePurgeAsync($"dbs/{keyPrefix}", $"project:{projectId}", cancellationToken);
    }

    private async ValueTask<TierStorageFailure?> PurgeProjectStatesAsync(string projectId, CancellationToken cancellationToken)
    {
        for (var round = 0; round < MaxPurgePages; round++)
        {
            var page = await _store.ListPageByProjectAsync(projectId, PurgeListBatch, cancellationToken);
            if (page is TierStorageFailure failedPage)
            {
                return failedPage;
            }

            var states = page switch
            {
                IReadOnlyList<DatabaseStorageState> found => found,
                TierStorageFailure => [],
            };
            if (states.Count == 0)
            {
                return null;
            }

            foreach (var state in states)
            {
                if (await _store.DeleteRowAsync(state, cancellationToken) is TierStorageFailure failedRemove)
                {
                    return failedRemove;
                }
            }
        }

        return null;
    }

    private readonly union DatabasePurgeCheck(long, TierPurged, TierStorageFailure);

    private async ValueTask<DatabasePurgeCheck> ClearDeletedResidencyAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var tombstone = await _engine.GetTombstoneHlcAsync(databaseKey, cancellationToken);
        return tombstone switch
        {
            long cutoff when cutoff > 0 => await ClearDeletedResidencyAsync(databaseKey, cutoff, cancellationToken),
            long => new TierPurged(databaseKey, 0),
            StorageFailure failure => new TierStorageFailure($"Reading the database tombstone failed: {failure.Detail}"),
        };
    }

    private async ValueTask<DatabasePurgeCheck> ClearDeletedResidencyAsync(string databaseKey, long cutoff, CancellationToken cancellationToken)
    {
        _store.Invalidate(_store.LocalDocumentId(databaseKey));
        var state = await _store.GetAsync(databaseKey, cancellationToken);
        return state switch
        {
            DatabaseStorageState current when current.MaxHlc > cutoff => new TierPurged(databaseKey, 0),
            DatabaseStorageState => await _store.DeleteAsync(databaseKey, cancellationToken) switch
            {
                TierStateSaved => cutoff,
                TierStorageFailure error => error,
            },
            TierStateMissing => cutoff,
            TierStorageFailure error => error,
        };
    }

    private async ValueTask<TierPurgeOutcome> PurgePendingTargetAsync(string target, CancellationToken cancellationToken)
    {
        if (NodeOfRoot(target) is { } node)
        {
            return await PurgeDepartedNodeAsync(node, target, cancellationToken);
        }

        var root = $"dbs/{NodeId}/";
        if (!target.StartsWith(root, StringComparison.Ordinal) || !target.EndsWith('/') || target.Length <= root.Length)
        {
            return await DeletePrefixAsync(target, cancellationToken);
        }

        var databaseKey = target[root.Length..^1];
        using var lease = await _snapshotGates.AcquireAsync(databaseKey, cancellationToken);
        var clearance = await ClearDeletedResidencyAsync(databaseKey, cancellationToken);
        return clearance switch
        {
            long cutoff => await PurgeDeletedSnapshotAsync(databaseKey, target, cutoff, cancellationToken),
            TierPurged skipped => skipped,
            TierStorageFailure failure => failure,
        };
    }

    private async ValueTask<TierPurgeOutcome> PurgeDeletedSnapshotAsync(string databaseKey, string target, long cutoff, CancellationToken cancellationToken)
    {
        var manifest = await ReadManifestAsync(ManifestKey(databaseKey), databaseKey, cancellationToken);
        if (manifest is ManifestMissing || manifest is TieredManifest snapshot && snapshot.Hlc <= cutoff)
        {
            _metadata.RemoveDatabase(databaseKey);
        }

        return manifest switch
        {
            TieredManifest current when current.Hlc > cutoff => new TierPurged(databaseKey, 0),
            TieredManifest => await DeletePrefixAsync(target, cancellationToken),
            ManifestMissing => await DeletePrefixAsync(target, cancellationToken),
            ManifestReadFailed error => new TierStorageFailure($"Reading the tier manifest before cleanup failed: {error.Message}"),
        };
    }

    private async ValueTask<TierPurgeOutcome> DeletePrefixAsync(string prefix, CancellationToken cancellationToken)
    {
        _blocks.RemovePrefix(prefix);
        _indexedSnapshots.RemovePrefix(prefix);
        _navigation.RemovePrefix(prefix);
        _independentDeletes.RemovePrefix(prefix);
        var deleted = 0;
        string? previousFirst = null;
        for (var page = 0; page < MaxPurgePages; page++)
        {
            var listed = await _s3.ListPageAsync(
                new ObjectListOptions(Prefix: prefix, MaxKeys: PurgeListBatch),
                cancellationToken);
            var listFailure = listed switch
            {
                ObjectListPage => (TierStorageFailure?)null,
                StorageError listError => new TierStorageFailure($"Listing {prefix} failed: {listError.Code} {listError.Detail}"),
            };
            if (listFailure is { } failedList)
            {
                return failedList;
            }

            var objects = listed switch
            {
                ObjectListPage found => found,
                StorageError => new ObjectListPage([], [], false, null),
            };
            if (objects.Objects.Count == 0)
            {
                return new TierPurged(prefix, deleted);
            }

            var manifests = new List<string>();
            var remaining = new List<string>(objects.Objects.Count);
            foreach (var summary in objects.Objects)
            {
                if (summary.Key.EndsWith("/manifest.json", StringComparison.Ordinal))
                {
                    manifests.Add(summary.Key);
                }
                else
                {
                    remaining.Add(summary.Key);
                }
            }

            manifests.Sort(StringComparer.Ordinal);
            remaining.Sort(StringComparer.Ordinal);
            var firstKey = manifests.Count > 0 ? manifests[0] : remaining[0];
            if (string.Equals(previousFirst, firstKey, StringComparison.Ordinal))
            {
                return new TierStorageFailure($"Purging {prefix} made no progress at {firstKey}.");
            }

            previousFirst = firstKey;
            if (manifests.Count > 0)
            {
                var manifestOutcome = await DeleteKeyBatchAsync(manifests, cancellationToken);
                switch (manifestOutcome)
                {
                    case int manifestDeleted:
                        deleted += manifestDeleted;
                        break;
                    case TierStorageFailure failure:
                        return failure;
                }
            }

            if (remaining.Count > 0)
            {
                var remainingOutcome = await DeleteKeyBatchAsync(remaining, cancellationToken);
                switch (remainingOutcome)
                {
                    case int remainingDeleted:
                        deleted += remainingDeleted;
                        break;
                    case TierStorageFailure failure:
                        return failure;
                }
            }

            if (!objects.IsTruncated)
            {
                return new TierPurged(prefix, deleted);
            }
        }

        return new TierStorageFailure($"Purging {prefix} exceeded {MaxPurgePages} pages.");
    }

    private readonly union BatchDeleteStepOutcome(int, TierStorageFailure);

    private async ValueTask<BatchDeleteStepOutcome> DeleteKeyBatchAsync(List<string> keys, CancellationToken cancellationToken)
    {
        var batch = await _s3.DeleteBatchAsync(keys, cancellationToken);
        return batch switch
        {
            BatchDeleteResult { Failures.Count: 0 } ok => ok.DeletedCount,
            BatchDeleteResult partial => new TierStorageFailure(
                $"Deleting {partial.Failures[0].Key} failed: {partial.Failures[0].Code} {partial.Failures[0].Message}"),
            StorageError error => new TierStorageFailure($"Batch deleting {keys.Count} object(s) failed: {error.Code} {error.Detail}"),
        };
    }

    private async ValueTask RemoveSnapshotOrEnqueueAsync(string snapshotKey, CancellationToken cancellationToken)
    {
        var removed = await _s3.DeleteAsync(snapshotKey, cancellationToken);
        var removeFailure = removed switch
        {
            ObjectDeleted => null,
            StorageError error => $"{error.Code} {error.Detail}; queued for retry",
        };
        if (removeFailure is { } reason)
        {
            LogPurgeFailed(_logger, snapshotKey, reason);
            await EnqueuePurgeAsync(snapshotKey, "superseded snapshot", cancellationToken);
        }
    }

    private void SubscribeToPlatformEvents()
    {
        lock (_subscriptionLock)
        {
            _subscription ??= _bus.Subscribe(OnPlatformEvent);
            _engineSubscription ??= _engine.AddDatabaseDeletedListener(OnEngineDatabaseDeleted);
        }
    }

    private void OnEngineDatabaseDeleted(Engine.DatabaseDeletedEvent deleted)
    {
        if (deleted.DatabaseKey.StartsWith("p_", StringComparison.Ordinal))
        {
            QueueBackground(token => ScheduleDatabasePurgeAsync(deleted.DatabaseKey, token));
        }
    }

    private void OnPlatformEvent(PlatformEvent platformEvent)
    {
        Func<CancellationToken, ValueTask>? work = platformEvent switch
        {
            Infrastructure.DatabaseDeletedEvent => null,
            ProjectDeletedEvent project => token => ScheduleProjectPurgeAsync(project.ProjectId, token),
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
            QueueBackground(work);
        }
    }

    public void OnRemoteProjectDeleted(string projectId) =>
        QueueBackground(token => ScheduleProjectPurgeAsync(projectId, token));

    private void QueueBackground(Func<CancellationToken, ValueTask> work)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await work(CancellationToken.None);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogPurgeFailed(_logger, "cleanup", ex.Message);
            }
        });
    }

    private void DisposeCleanup()
    {
        lock (_subscriptionLock)
        {
            _subscription?.Dispose();
            _subscription = null;
            _engineSubscription?.Dispose();
            _engineSubscription = null;
        }

        _workSignal.Dispose();
    }

    [LoggerMessage(EventId = 7420, Level = LogLevel.Information, Message = "Purged cold storage for {Subject} ({ObjectsDeleted} objects)")]
    private static partial void LogPurged(ILogger logger, string subject, int objectsDeleted);

    [LoggerMessage(EventId = 7421, Level = LogLevel.Warning, Message = "Cold storage purge for {Subject} failed: {Reason}")]
    private static partial void LogPurgeFailed(ILogger logger, string subject, string reason);
}
