using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Files.Catalog;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Replication;

public sealed partial class ReplicationCoordinator
{
    private static bool HasTenantFiles(DocumentEngine engine)
    {
        foreach (var (databaseKey, _) in engine.EnumerateDatabaseFiles())
        {
            if (IsTenantKey(databaseKey))
            {
                return true;
            }
        }

        return false;
    }

    public async ValueTask<ReplicationStatusResponse> GetStatusAsync(CancellationToken cancellationToken, string? peerRegion = null)
    {
        _active.Touch(SystemStore.SystemDb);
        var expired = new List<string>();
        var active = _active.Snapshot(expired);
        ForgetPushCursors(expired);
        var summaries = new List<DatabaseReplicationSummary>(active.Count);
        for (var i = 0; i < active.Count; i++)
        {
            if (StatusSummary(active[i]) is { } held
                && (peerRegion is null || await IsRegionAllowedForPeerAsync(held.DatabaseKey, peerRegion, cancellationToken)))
            {
                summaries.Add(held);
            }
        }

        var stores = PlatformReplication.Stores;
        var platformAt = 0;
        for (var i = 0; i < stores.Count; i++)
        {
            var platform = await _engine.GetReplicationSummaryAsync(stores[i], cancellationToken);
            var platformSummary = platform switch
            {
                DatabaseReplicationSummary found => found,
                StorageFailure => null,
            };
            if (platformSummary is not null)
            {
                summaries.Insert(platformAt++, platformSummary);
            }
        }

        return new ReplicationStatusResponse(
            _config.NodeId,
            _config.Region,
            _engine.Clock.Current(),
            _discovery.GetSyncStates(),
            summaries)
        {
            Waiters = new ReplicationWaiterSummary(PulseCount, PushCursorCount),
            Backlog = BacklogStatus(),
            Index = _index.Mark,
            Convergence = GetConvergence(),
            FileReconcileHeldBuckets = _blobSync.FileReconcileHeldBuckets,
            FileOpLogHold = _blobSync.FileOpLogHold,
            Restores = await ReadRestoreStatusAsync(summaries, cancellationToken),
            OpLog = _opLogReport.Snapshot(),
            Capabilities = ReplicationWireCapabilities.Current,
            PlatformLayout = PlatformReplication.LocalLayout,
            Files = Retirement.Sealed ? null : await ReadFileHeadAsync(cancellationToken),
            Retiring = Retirement.Sealed,
            HandedOver = Retirement.Sealed && Volatile.Read(ref _handedOver),
        };
    }

    private async ValueTask<ReplicationFileHead?> ReadFileHeadAsync(CancellationToken cancellationToken)
    {
        var head = await _blobSync.FileCatalog.ReadOpLogHeadAsync(cancellationToken);
        return head switch
        {
            FileOpLogPage page when page.CatalogId.Length > 0 => new ReplicationFileHead(page.CatalogId, page.HeadSeq, page.HeadHlc),
            FileOpLogPage => null,
            FileCatalogStorageError => null,
        };
    }

    private DatabaseReplicationSummary? StatusSummary(string databaseKey)
    {
        if (!IsTenantKey(databaseKey) || _unfinished.Contains(databaseKey))
        {
            return null;
        }

        var row = _index.Get(databaseKey);
        if (row is null)
        {
            return _index.Ready && _engine.DatabaseExists(databaseKey)
                ? new DatabaseReplicationSummary(databaseKey, 0, 0, [])
                : null;
        }

        if (row.Cold)
        {
            return null;
        }

        var cursors = new List<PeerCursor>(row.Cursors?.Count ?? 0);
        if (row.Cursors is { } known)
        {
            foreach (var (node, seq) in known)
            {
                cursors.Add(new PeerCursor(node, seq, string.Empty));
            }
        }

        return new DatabaseReplicationSummary(databaseKey, row.LastSeq, row.MaxHlc, cursors) { RestoreEpoch = row.RestoreEpoch, Origins = row.Origins };
    }

    private ReplicationBacklogStatus BacklogStatus()
    {
        var backlog = _engine.LastReplicationBacklog;
        return new ReplicationBacklogStatus(
            backlog.Parked,
            backlog.DeadLetters,
            backlog.DatabasesWithBacklog,
            backlog.PendingDatabaseDeletes,
            backlog.StoppedStreams,
            _engine.GetStaleIncarnationSupersedes());
    }
}
