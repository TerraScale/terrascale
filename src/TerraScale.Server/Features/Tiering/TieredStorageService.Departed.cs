using TerraScale.Engine;
using TerraScale.Server.Infrastructure;
using TerraScale.Storage;

namespace TerraScale.Server.Features.Tiering;

public interface IClusterCopies
{
    bool MembershipKnown { get; }

    bool IsMember(string node);

    bool Covers(string node, TieredManifest copy);
}

public sealed partial class TieredStorageService
{
    private const string ColdRoot = "dbs/";

    private static readonly TimeSpan DepartedSweepInterval = TimeSpan.FromDays(1);

    private static readonly TimeSpan DepartedSweepStartDelay = TimeSpan.FromMinutes(10);

    private IClusterCopies? _clusterCopies;
    private DateTimeOffset _nextDepartedSweep;

    private readonly union DepartedCopyOutcome(bool, TierStorageFailure);

    private readonly union PrefixListOutcome(IReadOnlyList<string>, TierStorageFailure);

    public void SetClusterCopies(IClusterCopies copies)
    {
        Volatile.Write(ref _clusterCopies, copies);
        _nextDepartedSweep = _timeProvider.GetUtcNow() + Shorter(DepartedSweepStartDelay, _config.DepartedGrace);
    }

    internal async ValueTask SweepDepartedNodesAsync(CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow();
        if (!_s3.IsEnabled || !_purges.IsReady || LocalWritesSealed || now < _nextDepartedSweep
            || Volatile.Read(ref _clusterCopies) is not { MembershipKnown: true } cluster)
        {
            return;
        }

        _nextDepartedSweep = now + Shorter(DepartedSweepInterval, _config.DepartedGrace);
        var roots = await ListPrefixesAsync(ColdRoot, cancellationToken) switch
        {
            IReadOnlyList<string> found => found,
            TierStorageFailure failure => SweepFailed(failure),
        };
        foreach (var root in roots)
        {
            if (NodeOfRoot(root) is not { } node)
            {
                continue;
            }

            var changed = cluster.IsMember(node)
                ? await _purges.ForgetAsync(root, cancellationToken)
                : await _purges.ScheduleOnceAsync(root, $"departed:{node}", _config.DepartedGrace, cancellationToken);
            if (changed is TierStorageFailure failure)
            {
                LogPurgeFailed(_logger, root, failure.Message);
            }
        }

        IReadOnlyList<string> SweepFailed(TierStorageFailure failure)
        {
            LogPurgeFailed(_logger, ColdRoot, failure.Message);
            return [];
        }
    }

    private static TimeSpan Shorter(TimeSpan a, TimeSpan b) => a < b ? a : b;

    private static string? NodeOfRoot(string root)
    {
        if (!root.StartsWith(ColdRoot, StringComparison.Ordinal) || !root.EndsWith('/') || root.Length <= ColdRoot.Length + 1)
        {
            return null;
        }

        var segment = root[ColdRoot.Length..^1];
        return segment.Contains('/', StringComparison.Ordinal) || segment.StartsWith("p_", StringComparison.Ordinal) ? null : segment;
    }

    private async ValueTask<TierPurgeOutcome> PurgeDepartedNodeAsync(string node, string root, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _clusterCopies) is not { MembershipKnown: true } cluster)
        {
            return new TierStorageFailure($"The peer list is unknown, so the copies of {node} are kept.");
        }

        if (cluster.IsMember(node) || string.Equals(node, NodeId, StringComparison.Ordinal))
        {
            return new TierPurged(root, 0);
        }

        var listed = await ListPrefixesAsync(root, cancellationToken);
        if (listed is not IReadOnlyList<string> prefixes)
        {
            return listed switch
            {
                TierStorageFailure failure => failure,
                IReadOnlyList<string> => new TierPurged(root, 0),
            };
        }

        var deleted = 0;
        var kept = 0;
        foreach (var prefix in prefixes)
        {
            var databaseKey = prefix[root.Length..^1];
            switch (await IsDepartedCopyObsoleteAsync(cluster, node, databaseKey, cancellationToken))
            {
                case TierStorageFailure failure:
                    return failure;
                case bool obsolete when !obsolete:
                    kept++;
                    continue;
                case bool:
                    break;
            }

            switch (await DeletePrefixAsync(prefix, cancellationToken))
            {
                case TierPurged done:
                    deleted += done.ObjectsDeleted;
                    break;
                case TierStorageFailure failure:
                    return failure;
            }
        }

        if (kept > 0)
        {
            LogDepartedKept(_logger, kept, node);
            return new TierPurged(root, deleted);
        }

        return await ForgetDepartedRowsAsync(node, cancellationToken) is { } rowFailure ? rowFailure : new TierPurged(root, deleted);
    }

    private async ValueTask<DepartedCopyOutcome> IsDepartedCopyObsoleteAsync(IClusterCopies cluster, string node, string databaseKey, CancellationToken cancellationToken)
    {
        if (ValidateDatabaseKey(node, databaseKey) is not null)
        {
            return false;
        }

        var read = await ReadManifestAsync(ManifestKey(node, databaseKey), databaseKey, cancellationToken);
        if (read is not TieredManifest manifest)
        {
            return read switch
            {
                ManifestMissing => true,
                ManifestReadFailed failed => new TierStorageFailure($"Reading the tier manifest of departed node {node} for {databaseKey} failed: {failed.Message}"),
                TieredManifest => false,
            };
        }

        if (cluster.Covers(node, manifest))
        {
            return true;
        }

        return await _engine.GetTombstoneHlcAsync(databaseKey, cancellationToken) switch
        {
            long cutoff => cutoff >= manifest.Hlc && cutoff > 0,
            StorageFailure failure => new TierStorageFailure($"Reading the database tombstone failed: {failure.Detail}"),
        };
    }

    private async ValueTask<TierStorageFailure?> ForgetDepartedRowsAsync(string node, CancellationToken cancellationToken)
    {
        for (var round = 0; round < MaxPurgePages; round++)
        {
            var page = await _store.ListPageByNodeAsync(node, PurgeListBatch, cancellationToken);
            if (page is not IReadOnlyList<DatabaseStorageState> states)
            {
                return page is TierStorageFailure failure ? failure : null;
            }

            if (states.Count == 0)
            {
                break;
            }

            foreach (var state in states)
            {
                if (await _store.DeleteRowAsync(state, cancellationToken) is TierStorageFailure failedRow)
                {
                    return failedRow;
                }
            }
        }

        return await _purges.ForgetNodeAsync(node, cancellationToken) is TierStorageFailure failedQueue ? failedQueue : null;
    }

    private async ValueTask<PrefixListOutcome> ListPrefixesAsync(string root, CancellationToken cancellationToken)
    {
        var found = new List<string>();
        string? continuation = null;
        for (var page = 0; page < MaxPurgePages; page++)
        {
            var listed = await _s3.ListPageAsync(
                new ObjectListOptions(Prefix: root, Delimiter: "/", ContinuationToken: continuation, MaxKeys: PurgeListBatch),
                cancellationToken);
            switch (listed)
            {
                case ObjectListPage objects:
                    found.AddRange(objects.CommonPrefixes);
                    if (!objects.IsTruncated || string.IsNullOrEmpty(objects.NextContinuationToken))
                    {
                        return found;
                    }

                    continuation = objects.NextContinuationToken;
                    break;
                case StorageError error:
                    return new TierStorageFailure($"Listing {root} failed: {error.Code} {error.Detail}");
            }
        }

        return new TierStorageFailure($"Listing {root} exceeded {MaxPurgePages} pages.");
    }

    [LoggerMessage(EventId = 7422, Level = LogLevel.Warning, Message = "Kept the cold copies of {Kept} databases left by departed node {Node}: this node cannot prove it holds everything in them")]
    private static partial void LogDepartedKept(ILogger logger, int kept, string node);
}
