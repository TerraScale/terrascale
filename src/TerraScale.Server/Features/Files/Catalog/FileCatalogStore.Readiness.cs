using System.Text.Json;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Files.Catalog;

public readonly record struct FilePeerContact(string Node, DateTimeOffset? FirstContactAt);

public sealed partial class FileCatalogStore
{
    public static readonly TimeSpan FirstSyncWaitBound = TimeSpan.FromMinutes(2);

    private readonly Lock _readinessGate = new();
    private readonly HashSet<string> _settledPeers = new(StringComparer.Ordinal);
    private readonly HashSet<string> _snapshotsCopying = new(StringComparer.Ordinal);
    private int _routesOpen;

    public void NotePeerOlderFormat(string peerNode)
    {
        lock (_readinessGate)
        {
            _settledPeers.Add(peerNode);
            _snapshotsCopying.Remove(peerNode);
        }
    }

    public void NotePeerSynced(string peerNode)
    {
        lock (_readinessGate)
        {
            _settledPeers.Add(peerNode);
            _snapshotsCopying.Remove(peerNode);
        }
    }

    private void NoteSnapshotCopying(string peerNode)
    {
        lock (_readinessGate)
        {
            _snapshotsCopying.Add(peerNode);
        }
    }

    internal bool AnySnapshotCopying()
    {
        lock (_readinessGate)
        {
            return _snapshotsCopying.Count > 0;
        }
    }

    internal async ValueTask<bool> AllPeersCaughtUpAsync(IReadOnlyList<FilePeerContact> peers, CancellationToken cancellationToken)
    {
        if (peers.Count == 0)
        {
            return true;
        }

        var read = await _db.ReadAsync<CatalogPopulatedOutcome>(
            async (conn, ct) =>
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT NOT EXISTS (
                        SELECT 1 FROM json_each(@peers) AS p
                        LEFT JOIN file_peer_cursors AS c ON c.peer_node = p.value AND c.caught_up_at_ms > 0
                        WHERE c.peer_node IS NULL);
                    """;
                cmd.Parameters.AddWithValue("@peers", JsonSerializer.Serialize(peers.Select(static p => p.Node), ServerJson.Options));
                return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture) != 0;
            },
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
        if (read is FileCatalogStorageError failure)
        {
            ReadinessReadFailed(failure);
        }

        return read switch
        {
            bool caughtUp => caughtUp,
            FileCatalogStorageError => false,
        };
    }

    public async ValueTask<FileRouteReadiness> ReadinessAsync(
        IReadOnlyList<FilePeerContact> peers,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(peers);
        if (Volatile.Read(ref _firstImportDone) == 0)
        {
            return new FileRoutesImporting();
        }

        if (peers.Count == 0 || Volatile.Read(ref _routesOpen) != 0)
        {
            return new FileRoutesOpen();
        }

        var read = await IsCatalogPopulatedAsync(cancellationToken);
        var populated = read switch
        {
            bool holdsRows => holdsRows,
            FileCatalogStorageError => false,
        };
        if (read switch { bool => false, FileCatalogStorageError failure => ReadinessReadFailed(failure) })
        {
            return new FileRoutesSyncing();
        }

        if (populated && !AnySnapshotCopying())
        {
            return OpenRoutes(populated, peers.Count);
        }

        var pending = new List<string>();
        DateTimeOffset? lastFirstContact = null;
        var allContacted = true;
        lock (_readinessGate)
        {
            for (var i = 0; i < peers.Count; i++)
            {
                if (!_settledPeers.Contains(peers[i].Node))
                {
                    pending.Add(peers[i].Node);
                }

                if (peers[i].FirstContactAt is not { } contact)
                {
                    allContacted = false;
                }
                else if (lastFirstContact is null || contact > lastFirstContact)
                {
                    lastFirstContact = contact;
                }
            }
        }

        if (pending.Count == 0)
        {
            return OpenRoutes(populated, peers.Count);
        }

        if (!allContacted || lastFirstContact is not { } since || _timeProvider.GetUtcNow() - since < FirstSyncWaitBound)
        {
            return new FileRoutesSyncing();
        }

        if (Interlocked.Exchange(ref _routesOpen, 1) == 0)
        {
            LogRoutesOpenedWithoutPeers(_logger, (long)FirstSyncWaitBound.TotalSeconds, string.Join(", ", pending));
        }

        return new FileRoutesOpen();
    }

    private FileRoutesOpen OpenRoutes(bool populated, int peerCount)
    {
        if (Interlocked.Exchange(ref _routesOpen, 1) == 0)
        {
            if (populated)
            {
                LogRoutesOpenedWithRows(_logger);
            }
            else
            {
                LogRoutesOpenedPeersEmpty(_logger, peerCount);
            }
        }

        return new FileRoutesOpen();
    }

    public bool FileRoutesOpenLatched => Volatile.Read(ref _firstImportDone) != 0 && Volatile.Read(ref _routesOpen) != 0;

    private bool ReadinessReadFailed(FileCatalogStorageError failure)
    {
        LogCatalogReadWarning(_logger, nameof(ReadinessAsync), failure.Message);
        return true;
    }

    private async ValueTask<CatalogUnitOutcome> OpenRoutesIfPopulatedAsync(CancellationToken cancellationToken)
    {
        var read = await IsCatalogPopulatedAsync(cancellationToken);
        return read switch
        {
            bool populated => LatchRoutesWhen(populated),
            FileCatalogStorageError failure => failure,
        };
    }

    private bool LatchRoutesWhen(bool populated)
    {
        if (populated)
        {
            Volatile.Write(ref _routesOpen, 1);
        }

        return true;
    }

    private ValueTask<CatalogPopulatedOutcome> IsCatalogPopulatedAsync(CancellationToken cancellationToken) =>
        _db.ReadAsync<CatalogPopulatedOutcome>(
            async (conn, ct) =>
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT EXISTS (SELECT 1 FROM buckets) OR EXISTS (SELECT 1 FROM bucket_tombstones) OR EXISTS (SELECT 1 FROM project_tombstones);";
                return Convert.ToInt64(await cmd.ExecuteScalarAsync(ct), System.Globalization.CultureInfo.InvariantCulture) != 0;
            },
            msg => new FileCatalogStorageError(msg),
            cancellationToken);

    [LoggerMessage(EventId = 4182, Level = LogLevel.Warning, Message = "File routes opened {BoundSeconds} s after every configured peer was first tried, without a complete catalog copy from these peers: {Peers}")]
    private static partial void LogRoutesOpenedWithoutPeers(ILogger logger, long boundSeconds, string peers);

    [LoggerMessage(EventId = 4183, Level = LogLevel.Information, Message = "File routes opened: the local file catalog holds rows and no peer snapshot is half copied, so this node serves what it holds whatever the state of its other peers")]
    private static partial void LogRoutesOpenedWithRows(ILogger logger);

    [LoggerMessage(EventId = 4184, Level = LogLevel.Information, Message = "File routes opened with an empty file catalog: all {PeerCount} configured peers have synced or are on the older file-catalog format, and none delivered a row")]
    private static partial void LogRoutesOpenedPeersEmpty(ILogger logger, int peerCount);
}
