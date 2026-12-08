using Microsoft.Data.Sqlite;

namespace TerraScale.Server.Features.Files.Catalog;

public sealed partial class FileCatalogStore
{
    private const int MaxHeldBucketNames = 3;

    private readonly Lock _holdsGate = new();
    private readonly List<FileReconcileHold> _holds = [];

    public int ReconcileHoldCount
    {
        get
        {
            lock (_holdsGate)
            {
                return _holds.Count;
            }
        }
    }

    public string? ReconcileHoldStatus(string peerNode)
    {
        List<FileReconcileHold> mine;
        lock (_holdsGate)
        {
            mine = _holds.Where(hold => string.Equals(hold.PeerNode, peerNode, StringComparison.Ordinal)).ToList();
        }

        if (mine.Count == 0)
        {
            return null;
        }

        var rows = mine.Sum(static hold => (long)hold.Rows);
        var buckets = string.Join(", ", mine.Select(static hold => hold.BucketName).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Take(MaxHeldBucketNames));
        var since = DateTimeOffset.FromUnixTimeMilliseconds(mine.Min(static hold => hold.HeldAtMs));
        return $"File catalog snapshot from {peerNode} kept {rows} local rows (bucket {buckets}) that the peer no longer lists, since {since:O}; they wait for an operator";
    }

    private ValueTask<CatalogUnitOutcome> LoadReconcileHoldsAsync(CancellationToken cancellationToken) =>
        _db.ReadAsync<CatalogUnitOutcome>(
            async (conn, ct) =>
            {
                var loaded = new List<FileReconcileHold>();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT peer_node, catalog_id, project_id, bucket_name, phase, row_count, held_at_ms, seen_at_ms FROM file_reconcile_holds ORDER BY peer_node, project_id, bucket_name;";
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    loaded.Add(new FileReconcileHold(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetInt32(5), reader.GetInt64(6), reader.GetInt64(7)));
                }

                lock (_holdsGate)
                {
                    _holds.Clear();
                    _holds.AddRange(loaded);
                }

                for (var i = 0; i < loaded.Count; i++)
                {
                    var hold = loaded[i];
                    LogReconcileStillHeld(_logger, hold.PeerNode, hold.CatalogId, hold.Rows, hold.Phase, $"{hold.ProjectId}/{hold.BucketName}", DateTimeOffset.FromUnixTimeMilliseconds(hold.HeldAtMs));
                }

                return true;
            },
            msg => new FileCatalogStorageError(msg),
            cancellationToken);

    private static async ValueTask<PersistedHolds> PersistHoldsLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        List<FileReconcileHold> holds,
        CancellationToken cancellationToken)
    {
        var stored = new List<FileReconcileHold>(holds.Count);
        var fresh = new List<FileReconcileHold>();
        if (holds.Count == 0)
        {
            return new PersistedHolds(stored, fresh);
        }

        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            """
            SELECT catalog_id FROM file_reconcile_holds WHERE peer_node = @peer AND project_id = @project AND bucket_name = @bucket;
            INSERT INTO file_reconcile_holds (peer_node, project_id, bucket_name, catalog_id, phase, row_count, held_at_ms, seen_at_ms)
            VALUES (@peer, @project, @bucket, @catalog, @phase, @rows, @heldAt, @seenAt)
            ON CONFLICT(peer_node, project_id, bucket_name) DO UPDATE SET
                held_at_ms = CASE WHEN file_reconcile_holds.catalog_id = excluded.catalog_id THEN file_reconcile_holds.held_at_ms ELSE excluded.held_at_ms END,
                catalog_id = excluded.catalog_id,
                phase = excluded.phase,
                row_count = excluded.row_count,
                seen_at_ms = excluded.seen_at_ms
            RETURNING held_at_ms;
            """;
        var peer = cmd.Parameters.Add(new SqliteParameter("@peer", string.Empty));
        var project = cmd.Parameters.Add(new SqliteParameter("@project", string.Empty));
        var bucket = cmd.Parameters.Add(new SqliteParameter("@bucket", string.Empty));
        var catalog = cmd.Parameters.Add(new SqliteParameter("@catalog", string.Empty));
        var phase = cmd.Parameters.Add(new SqliteParameter("@phase", string.Empty));
        var rows = cmd.Parameters.Add(new SqliteParameter("@rows", 0));
        var heldAt = cmd.Parameters.Add(new SqliteParameter("@heldAt", 0L));
        var seenAt = cmd.Parameters.Add(new SqliteParameter("@seenAt", 0L));
        for (var i = 0; i < holds.Count; i++)
        {
            var hold = holds[i];
            peer.Value = hold.PeerNode;
            project.Value = hold.ProjectId;
            bucket.Value = hold.BucketName;
            catalog.Value = hold.CatalogId;
            phase.Value = hold.Phase;
            rows.Value = hold.Rows;
            heldAt.Value = hold.HeldAtMs;
            seenAt.Value = hold.SeenAtMs;
            string? known = null;
            var keptHeldAt = hold.HeldAtMs;
            await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
            {
                if (await reader.ReadAsync(cancellationToken))
                {
                    known = reader.GetString(0);
                }

                if (await reader.NextResultAsync(cancellationToken) && await reader.ReadAsync(cancellationToken))
                {
                    keptHeldAt = reader.GetInt64(0);
                }
            }

            if (!string.Equals(known, hold.CatalogId, StringComparison.Ordinal))
            {
                fresh.Add(hold);
            }

            stored.Add(hold with { HeldAtMs = keptHeldAt });
        }

        return new PersistedHolds(stored, fresh);
    }

    private sealed record PersistedHolds(List<FileReconcileHold> Stored, List<FileReconcileHold> Fresh);

    private static async ValueTask ClearHoldsBeforeLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string peerNode,
        long beforeMs,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM file_reconcile_holds WHERE peer_node = @peer AND seen_at_ms < @before;";
        cmd.Parameters.AddWithValue("@peer", peerNode);
        cmd.Parameters.AddWithValue("@before", beforeMs);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private void NoteHolds(List<FileReconcileHold> stored, List<FileReconcileHold> fresh)
    {
        lock (_holdsGate)
        {
            for (var i = 0; i < stored.Count; i++)
            {
                var hold = stored[i];
                _holds.RemoveAll(existing => SameHoldTarget(existing, hold));
                _holds.Add(hold);
            }
        }

        for (var i = 0; i < fresh.Count; i++)
        {
            var hold = fresh[i];
            LogReconcileHeld(_logger, hold.PeerNode, hold.CatalogId, hold.Rows, hold.Phase, $"{hold.ProjectId}/{hold.BucketName}");
        }
    }

    private void NoteHoldsClearedBefore(string peerNode, long beforeMs)
    {
        lock (_holdsGate)
        {
            _holds.RemoveAll(hold => string.Equals(hold.PeerNode, peerNode, StringComparison.Ordinal) && hold.SeenAtMs < beforeMs);
        }
    }

    private static bool SameHoldTarget(FileReconcileHold left, FileReconcileHold right) =>
        string.Equals(left.PeerNode, right.PeerNode, StringComparison.Ordinal)
        && string.Equals(left.ProjectId, right.ProjectId, StringComparison.Ordinal)
        && string.Equals(left.BucketName, right.BucketName, StringComparison.Ordinal);

    [LoggerMessage(EventId = 4191, Level = LogLevel.Warning, Message = "File catalog snapshot from peer {PeerNode} (catalog {CatalogId}) kept {Rows} local {Phase} rows in bucket {Bucket} that the peer no longer lists, above the reconcile limit; later ops keep flowing and the rows wait for an operator")]
    private static partial void LogReconcileHeld(ILogger logger, string peerNode, string catalogId, int rows, string phase, string bucket);

    [LoggerMessage(EventId = 4187, Level = LogLevel.Warning, Message = "File catalog rows held since {HeldAt} for peer {PeerNode} (catalog {CatalogId}): {Rows} local {Phase} rows in bucket {Bucket} that the peer no longer lists still wait for an operator")]
    private static partial void LogReconcileStillHeld(ILogger logger, string peerNode, string catalogId, int rows, string phase, string bucket, DateTimeOffset heldAt);
}
