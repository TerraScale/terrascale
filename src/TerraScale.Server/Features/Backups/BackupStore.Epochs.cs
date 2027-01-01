using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Storage;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Backups;

public readonly record struct EpochTieNone(string DatabaseKey);

public readonly record struct EpochTieWon(RestoreEpochInfo Ours, RestoreEpochInfo Remote);

public readonly record struct EpochTieLost(RestoreEpochInfo Ours, RestoreEpochInfo Winner);

public readonly union RestoreEpochTie(EpochTieNone, EpochTieWon, EpochTieLost);

public sealed partial class BackupStore
{
    private const int ProjectEpochPurgeBatch = 500;

    private readonly BoundedLruCache<RestoreEpochInfo> _ownRestores = new(EpochCacheCapacity);

    public static int CompareEpochs(RestoreEpochInfo left, RestoreEpochInfo right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        var byEpoch = left.Epoch.CompareTo(right.Epoch);
        if (byEpoch != 0)
        {
            return byEpoch;
        }

        var byHlc = left.RestoredHlc.CompareTo(right.RestoredHlc);
        return byHlc != 0 ? byHlc : string.CompareOrdinal(left.RestoredByNode ?? string.Empty, right.RestoredByNode ?? string.Empty);
    }

    public async ValueTask<bool> IsOlderThanDeletionAsync(string databaseKey, long restoredHlc, CancellationToken cancellationToken) =>
        restoredHlc > 0 && await engine.GetTombstoneHlcAsync(databaseKey, cancellationToken) is long deletedHlc && restoredHlc <= deletedHlc;

    private async ValueTask<RestoreEpochOutcome> KnownEpochAsync(RestoreEpochInfo info, CancellationToken cancellationToken)
    {
        if (!await IsOlderThanDeletionAsync(info.DatabaseKey, info.RestoredHlc, cancellationToken))
        {
            return CacheEpoch(info);
        }

        ClearCachedEpoch(info.DatabaseKey);
        return CacheEpoch(Unrestored(info.DatabaseKey));
    }

    public RestoreEpochTie ObserveRemoteEpoch(RestoreEpochInfo remote)
    {
        ArgumentNullException.ThrowIfNull(remote);
        if (!_ownRestores.TryGet(remote.DatabaseKey, out var ours)
            || ours.Epoch != remote.Epoch
            || string.Equals(ours.RestoredByNode, remote.RestoredByNode, StringComparison.Ordinal))
        {
            return new EpochTieNone(remote.DatabaseKey);
        }

        if (CompareEpochs(ours, remote) > 0)
        {
            return new EpochTieWon(ours, remote);
        }

        _ownRestores.Remove(remote.DatabaseKey);
        return new EpochTieLost(ours, remote);
    }

    public async ValueTask<RestoreEpochOutcome> ReassertEpochAsync(RestoreEpochInfo ours, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(ours);
        await _epochGate.WaitAsync(cancellationToken);
        try
        {
            var current = await GetRestoreEpochAsync(ours.DatabaseKey, cancellationToken);
            return current switch
            {
                RestoreEpochInfo stored when CompareEpochs(stored, ours) >= 0 => stored,
                RestoreEpochInfo => await WriteEpochAsync(ours, cancellationToken),
                BackupStorageFailure failure => failure,
            };
        }
        finally
        {
            _epochGate.Release();
        }
    }

    public async ValueTask<RestoreEpochOutcome> RaiseEpochAsync(string databaseKey, long localEpoch, string nodeId, long restoredHlc, TimeProvider timeProvider, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        await _epochGate.WaitAsync(cancellationToken);
        try
        {
            var current = await GetRestoreEpochAsync(databaseKey, cancellationToken);
            return current switch
            {
                RestoreEpochInfo stored when stored.Epoch >= localEpoch => stored,
                RestoreEpochInfo => await WriteEpochAsync(
                    new RestoreEpochInfo(databaseKey, localEpoch, null, nodeId, restoredHlc, timeProvider.GetUtcNow()),
                    cancellationToken),
                BackupStorageFailure failure => failure,
            };
        }
        finally
        {
            _epochGate.Release();
        }
    }

    public void ForgetProjectEpochs(string projectId)
    {
        var prefix = SystemStore.ProjectDbKey(projectId, string.Empty);
        _cachedEpochs.RemovePrefix(prefix);
        _ownRestores.RemovePrefix(prefix);
    }

    public async ValueTask<BackupRecordOutcome> DeleteProjectEpochsAsync(string projectId, CancellationToken cancellationToken)
    {
        ForgetProjectEpochs(projectId);
        var prefix = SystemStore.ProjectDbKey(projectId, string.Empty);
        while (true)
        {
            var page = await engine.QueryAsync(
                SystemStore.SystemDb,
                RestoreEpochsCollection,
                new QueryRequest(Where: new FilterNode(FilterOperator.StartsWith, "database_key", SystemDocuments.ToElement(prefix)), Limit: ProjectEpochPurgeBatch),
                cancellationToken);
            IReadOnlyList<StoredDocument>? items = page switch
            {
                QueryResponse response => response.Items,
                CollectionNotFound => [],
                EngineValidationFailure => null,
                StorageFailure => null,
            };
            if (items is null)
            {
                return new BackupStorageFailure($"Listing restore epochs for project '{projectId}' failed.");
            }

            var removed = 0;
            foreach (var document in items)
            {
                var deleted = await DeleteRestoreEpochAsync(document.Id, cancellationToken);
                removed += deleted switch
                {
                    BackupRemoved => 1,
                    BackupStorageFailure => 0,
                };
            }

            if (items.Count < ProjectEpochPurgeBatch || removed == 0)
            {
                ForgetProjectEpochs(projectId);
                return new BackupRemoved(projectId);
            }
        }
    }

    private RestoreEpochInfo RememberOwnRestore(RestoreEpochInfo epoch)
    {
        _ownRestores.Set(epoch.DatabaseKey, epoch);
        return epoch;
    }
}
