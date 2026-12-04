using TerraScale.Engine;
using TerraScale.Server.Infrastructure;
using TerraScale.Server.Infrastructure.ObjectStorage;

namespace TerraScale.Server.Features.Tiering;

public sealed partial class TieredStorageService
{
    private const int PurgeListBatch = 1000;

    private readonly Lock _subscriptionLock = new();
    private readonly CleanupTracker _cleanup = new();
    private IDisposable? _subscription;

    public Task WhenCleanupIdleAsync() => _cleanup.WhenIdleAsync();

    public async ValueTask<TierPurgeOutcome> PurgeDatabaseAsync(string databaseKey, CancellationToken cancellationToken)
    {
        if (ValidateDatabaseKey(databaseKey) is { } invalid)
        {
            return new TierStorageFailure(invalid.Message);
        }

        var deleted = 0;
        if (_s3.IsEnabled)
        {
            foreach (var key in new[] { ManifestKey(databaseKey), SnapshotKey(databaseKey) })
            {
                var removed = await _s3.DeleteObjectAsync(key, cancellationToken);
                if (removed is S3Error error)
                {
                    return new TierStorageFailure($"Deleting {key} failed: {error.Code} {error.Detail}");
                }

                deleted++;
            }
        }

        _lastAccess.TryRemove(databaseKey, out _);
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

        var keyPrefix = SystemStore.ProjectDbKey(projectId, string.Empty);
        var deleted = 0;
        if (_s3.IsEnabled)
        {
            var purged = await DeletePrefixAsync($"dbs/{keyPrefix}", cancellationToken);
            if (purged is TierStorageFailure purgeFailure)
            {
                return purgeFailure;
            }

            deleted = purged is TierPurged done ? done.ObjectsDeleted : 0;
        }

        _store.ForgetPrefix(keyPrefix);
        foreach (var key in _lastAccess.Keys)
        {
            if (key.StartsWith(keyPrefix, StringComparison.Ordinal))
            {
                _lastAccess.TryRemove(key, out _);
            }
        }

        var states = await _store.ListByProjectAsync(projectId, cancellationToken);
        if (states is IReadOnlyList<DatabaseStorageState> remaining)
        {
            foreach (var state in remaining)
            {
                await _store.DeleteAsync(state.DatabaseKey, cancellationToken);
            }
        }

        return new TierPurged(keyPrefix, deleted);
    }

    private async ValueTask<TierPurgeOutcome> DeletePrefixAsync(string prefix, CancellationToken cancellationToken)
    {
        var deleted = 0;
        while (true)
        {
            var listed = await _s3.ListObjectsAsync(prefix, PurgeListBatch, cancellationToken);
            if (listed is S3Error listError)
            {
                return new TierStorageFailure($"Listing {prefix} failed: {listError.Code} {listError.Detail}");
            }

            var page = listed is S3ObjectList list ? list : new S3ObjectList([], false);
            var ordered = page.Objects
                .OrderBy(static o => o.Key.EndsWith("/manifest.json", StringComparison.Ordinal) ? 0 : 1)
                .ThenBy(static o => o.Key, StringComparer.Ordinal);
            foreach (var summary in ordered)
            {
                var removed = await _s3.DeleteObjectAsync(summary.Key, cancellationToken);
                if (removed is S3Error error)
                {
                    return new TierStorageFailure($"Deleting {summary.Key} failed: {error.Code} {error.Detail}");
                }

                deleted++;
            }

            if (!page.IsTruncated || page.Objects.Count == 0)
            {
                return new TierPurged(prefix, deleted);
            }
        }
    }

    private void SubscribeToPlatformEvents()
    {
        lock (_subscriptionLock)
        {
            _subscription ??= _bus.Subscribe(OnPlatformEvent);
        }
    }

    private void OnPlatformEvent(PlatformEvent platformEvent)
    {
        Func<CancellationToken, Task>? work = platformEvent switch
        {
            Infrastructure.DatabaseDeletedEvent deleted => token => PurgeDeletedDatabaseAsync(deleted, token),
            ProjectDeletedEvent project => token => PurgeDeletedProjectAsync(project, token),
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

    private async Task PurgeDeletedDatabaseAsync(Infrastructure.DatabaseDeletedEvent deleted, CancellationToken cancellationToken)
    {
        var databaseKey = ResolveDeletedDatabaseKey(deleted.ProjectId, deleted.DatabaseId);
        var outcome = await PurgeDatabaseAsync(databaseKey, cancellationToken);
        LogPurge(outcome, databaseKey);
    }

    private async Task PurgeDeletedProjectAsync(ProjectDeletedEvent project, CancellationToken cancellationToken)
    {
        var outcome = await PurgeProjectAsync(project.ProjectId, cancellationToken);
        LogPurge(outcome, project.ProjectId);
    }

    public static string ResolveDeletedDatabaseKey(string projectId, string databaseIdOrName)
    {
        var keyPrefix = SystemStore.ProjectDbKey(projectId, string.Empty);
        return databaseIdOrName.StartsWith(keyPrefix, StringComparison.Ordinal)
            ? databaseIdOrName
            : SystemStore.ProjectDbKey(projectId, databaseIdOrName);
    }

    private void LogPurge(TierPurgeOutcome outcome, string subject)
    {
        var (succeeded, objects, reason) = outcome switch
        {
            TierPurged purged => (true, purged.ObjectsDeleted, string.Empty),
            TierStorageFailure failure => (false, 0, failure.Message),
        };
        if (succeeded)
        {
            LogPurged(_logger, subject, objects);
        }
        else
        {
            LogPurgeFailed(_logger, subject, reason);
        }
    }

    private void DisposeCleanup()
    {
        lock (_subscriptionLock)
        {
            _subscription?.Dispose();
            _subscription = null;
        }

        _cleanup.Dispose();
    }

    [LoggerMessage(EventId = 7420, Level = LogLevel.Information, Message = "Purged cold storage for {Subject} ({ObjectsDeleted} objects)")]
    private static partial void LogPurged(ILogger logger, string subject, int objectsDeleted);

    [LoggerMessage(EventId = 7421, Level = LogLevel.Warning, Message = "Cold storage purge for {Subject} failed: {Reason}")]
    private static partial void LogPurgeFailed(ILogger logger, string subject, string reason);
}
