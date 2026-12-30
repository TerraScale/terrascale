using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace TerraScale.Server.Features.Files.Catalog;

public sealed partial class FileCatalogStore
{
    private const string TombstoneHorizonMetaKey = "tombstone_horizon_hlc";
    private const int PruneBatchRows = 5_000;
    private const int MaxPeerNodeLength = 128;
    private static readonly TimeSpan TombstoneRetention = TimeSpan.FromDays(7);
    private static readonly TimeSpan PeerSilenceLimit = TimeSpan.FromDays(30);
    private static readonly TimeSpan HorizonHoldWarnAfter = TimeSpan.FromDays(3);
    private static readonly TimeSpan DepartedPeerHoldBound = TimeSpan.FromDays(7);
    private static readonly TimeSpan HorizonHoldLogInterval = TimeSpan.FromHours(1);

    private static readonly string[] TombstonePruneStatements =
    [
        "DELETE FROM object_tombstones WHERE (bucket_id, object_key) IN (SELECT bucket_id, object_key FROM object_tombstones WHERE hlc < @horizon LIMIT @batch);",
        "DELETE FROM bucket_tombstones WHERE bucket_id IN (SELECT bt.bucket_id FROM bucket_tombstones bt WHERE bt.hlc < @horizon AND ('purge-bucket:' || bt.bucket_id) NOT IN (SELECT job_id FROM storage_jobs)"
        + " AND NOT EXISTS (SELECT 1 FROM buckets b JOIN storage_jobs j ON j.job_id = 'purge-bucket:' || b.id WHERE bt.bucket_name <> '' AND b.project_id = bt.project_id AND b.name = bt.bucket_name) LIMIT @batch);",
        "DELETE FROM project_tombstones WHERE project_id IN (SELECT project_id FROM project_tombstones WHERE hlc < @horizon LIMIT @batch);",
    ];

    private readonly ConcurrentDictionary<string, long> _recordedAcks = new(StringComparer.Ordinal);
    private long _tombstoneHorizon;
    private long _lastHorizonHoldLogMs;

    public async ValueTask<CatalogUnitOutcome> RecordPeerAckAsync(string peerNode, long ackedSeq, CancellationToken cancellationToken)
    {
        if (peerNode.Length is 0 or > MaxPeerNodeLength
            || (_recordedAcks.TryGetValue(peerNode, out var recorded) && recorded == ackedSeq))
        {
            return true;
        }

        var nowMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
        var outcome = await _db.WriteAsync<CatalogUnitOutcome>(
            async (conn, tx, ct) =>
            {
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText =
                    """
                    INSERT INTO file_peer_acks (peer_node, acked_seq, advanced_at_ms)
                    VALUES (@peerNode, @ackedSeq, @nowMs)
                    ON CONFLICT(peer_node) DO UPDATE SET
                        advanced_at_ms = CASE WHEN excluded.acked_seq <> acked_seq THEN excluded.advanced_at_ms ELSE advanced_at_ms END,
                        acked_seq = excluded.acked_seq;
                    """;
                cmd.Parameters.AddWithValue("@peerNode", peerNode);
                cmd.Parameters.AddWithValue("@ackedSeq", ackedSeq);
                cmd.Parameters.AddWithValue("@nowMs", nowMs);
                await cmd.ExecuteNonQueryAsync(ct);
                await tx.CommitAsync(ct);
                return true;
            },
            ex => new FileCatalogStorageError($"Failed to record the file op log position of peer '{peerNode}': {ex.Message}"),
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
        var recordedNow = outcome switch
        {
            bool => true,
            FileCatalogStorageError => false,
        };
        if (recordedNow)
        {
            _recordedAcks[peerNode] = ackedSeq;
        }

        return outcome;
    }

    public ValueTask<CatalogUnitOutcome> ForgetPeerAsync(string peerNode, CancellationToken cancellationToken)
    {
        if (peerNode.Length == 0)
        {
            return ValueTask.FromResult<CatalogUnitOutcome>(true);
        }

        return _db.WriteAsync<CatalogUnitOutcome>(
            async (conn, tx, ct) =>
            {
                await using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    cmd.CommandText =
                        """
                        DELETE FROM file_peer_cursors WHERE peer_node = @peerNode;
                        DELETE FROM file_peer_acks WHERE peer_node = @peerNode;
                        DELETE FROM file_reconcile_holds WHERE peer_node = @peerNode;
                        """;
                    cmd.Parameters.AddWithValue("@peerNode", peerNode);
                    await cmd.ExecuteNonQueryAsync(ct);
                }

                await tx.CommitAsync(ct);
                ClearPeerMemory(peerNode);
                return true;
            },
            ex => new FileCatalogStorageError($"Failed to forget peer '{peerNode}' from file catalog state: {ex.Message}"),
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
    }

    public async ValueTask<CatalogUnitOutcome> PruneReplicationStateAsync(
        IReadOnlyList<string>? configuredPeers,
        CancellationToken cancellationToken,
        IReadOnlySet<string>? trackedPeers = null)
    {
        var now = _timeProvider.GetUtcNow();
        var liveSinceMs = (now - PeerSilenceLimit).ToUnixTimeMilliseconds();
        var dropped = configuredPeers is null ? true : await DropUnconfiguredAcksAsync(configuredPeers, cancellationToken);
        if (dropped is FileCatalogStorageError dropFailure)
        {
            return dropFailure;
        }

        var read = await _db.ReadAsync<PruneBoundsOutcome>(
            async (conn, ct) =>
            {
                long boundary;
                OpLogAckHolder? holder = null;
                await using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText =
                        """
                        SELECT a.peer_node, a.acked_seq, COALESCE((SELECT seq FROM sqlite_sequence WHERE name = 'file_oplog'), 0)
                        FROM (SELECT 1) LEFT JOIN (SELECT peer_node, acked_seq, advanced_at_ms FROM file_peer_acks WHERE advanced_at_ms >= @liveSince ORDER BY acked_seq, peer_node LIMIT 1) a;
                        """;
                    cmd.Parameters.AddWithValue("@liveSince", liveSinceMs);
                    await using var reader = await cmd.ExecuteReaderAsync(ct);
                    await reader.ReadAsync(ct);
                    if (reader.IsDBNull(0))
                    {
                        boundary = reader.GetInt64(2) + 1;
                    }
                    else
                    {
                        boundary = reader.GetInt64(1);
                        holder = new OpLogAckHolder(reader.GetString(0), reader.GetInt64(1));
                    }
                }

                var caughtUp = new Dictionary<string, (long Hlc, long UpdatedAtMs)>(StringComparer.Ordinal);
                await using (var cursorCmd = conn.CreateCommand())
                {
                    cursorCmd.CommandText = "SELECT peer_node, caught_up_hlc, updated_at_ms FROM file_peer_cursors;";
                    await using var reader = await cursorCmd.ExecuteReaderAsync(ct);
                    while (await reader.ReadAsync(ct))
                    {
                        caughtUp[reader.GetString(0)] = (reader.GetInt64(1), reader.GetInt64(2));
                    }
                }

                return new PruneBounds(boundary, holder, caughtUp);
            },
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
        if (read is FileCatalogStorageError readFailure)
        {
            return readFailure;
        }

        var bounds = read switch
        {
            PruneBounds found => found,
            FileCatalogStorageError => new PruneBounds(0L, null, []),
        };
        var departedPeers = CollectDepartedCursorPeers(configuredPeers, trackedPeers, bounds.CaughtUp, now);
        if (departedPeers.Count > 0)
        {
            if (await DeleteDepartedPeerStateAsync(departedPeers, cancellationToken) is FileCatalogStorageError departedFailure)
            {
                return departedFailure;
            }

            for (var i = 0; i < departedPeers.Count; i++)
            {
                bounds.CaughtUp.Remove(departedPeers[i]);
            }
        }

        var olderFormatPeer = OlderFormatPeer(configuredPeers);
        if (olderFormatPeer is null)
        {
            if (await RetireOlderFormatOpsAsync(cancellationToken) is FileCatalogStorageError retireFailure)
            {
                return retireFailure;
            }

            var opLog = await RunPruneBatchesAsync(
                "DELETE FROM file_oplog WHERE seq < MIN(@boundary, (SELECT MIN(seq) FROM file_oplog) + @batch);",
                "@boundary",
                bounds.OpLogBoundary,
                cancellationToken);
            if (opLog is FileCatalogStorageError opLogFailure)
            {
                return opLogFailure;
            }
        }

        var reported = await ReportOpLogHoldAsync(olderFormatPeer, configuredPeers, bounds.Holder, now, cancellationToken);
        if (reported is FileCatalogStorageError holdFailure)
        {
            return holdFailure;
        }

        var retentionHlc = Math.Max(0L, (now - TombstoneRetention).ToUnixTimeMilliseconds()) << HlcLogicalBits;
        var stable = StableHlc(configuredPeers, bounds.CaughtUp, now);
        ReportHorizonHolder(configuredPeers, bounds.CaughtUp, stable, retentionHlc, now);
        var candidate = Math.Min(retentionHlc, stable.Hlc);
        if (await RaiseTombstoneHorizonAsync(candidate, liveSinceMs, cancellationToken) is FileCatalogStorageError horizonFailure)
        {
            return horizonFailure;
        }

        var horizon = _tombstoneHorizon;
        for (var i = 0; i < TombstonePruneStatements.Length; i++)
        {
            if (await RunPruneBatchesAsync(TombstonePruneStatements[i], "@horizon", horizon, cancellationToken) is FileCatalogStorageError tombstoneFailure)
            {
                return tombstoneFailure;
            }
        }

        return true;
    }

    private static (long Hlc, string? Holder) StableHlc(
        IReadOnlyList<string>? configuredPeers,
        Dictionary<string, (long Hlc, long UpdatedAtMs)> cursors,
        DateTimeOffset now)
    {
        if (configuredPeers is { Count: 0 })
        {
            return (0L, null);
        }

        var stable = long.MaxValue;
        string? holder = null;
        for (var i = 0; configuredPeers is not null && i < configuredPeers.Count; i++)
        {
            var hlc = cursors.TryGetValue(configuredPeers[i], out var cursor) ? cursor.Hlc : 0L;
            if (hlc < stable)
            {
                (stable, holder) = (hlc, configuredPeers[i]);
            }
        }

        foreach (var (peer, cursor) in cursors)
        {
            var departed = configuredPeers is not null
                && !configuredPeers.Contains(peer, StringComparer.Ordinal)
                && now.ToUnixTimeMilliseconds() - cursor.UpdatedAtMs > (long)DepartedPeerHoldBound.TotalMilliseconds;
            if (!departed && cursor.Hlc < stable)
            {
                (stable, holder) = (cursor.Hlc, peer);
            }
        }

        return (stable, holder);
    }

    private void ReportHorizonHolder(
        IReadOnlyList<string>? configuredPeers,
        Dictionary<string, (long Hlc, long UpdatedAtMs)> cursors,
        (long Hlc, string? Holder) stable,
        long retentionHlc,
        DateTimeOffset now)
    {
        var nowMs = now.ToUnixTimeMilliseconds();
        if (nowMs - _lastHorizonHoldLogMs < (long)HorizonHoldLogInterval.TotalMilliseconds)
        {
            return;
        }

        if (stable.Hlc >= retentionHlc)
        {
            return;
        }

        var horizon = Volatile.Read(ref _tombstoneHorizon);
        var horizonAge = horizon <= 0
            ? "not yet set"
            : string.Create(CultureInfo.InvariantCulture, $"{(nowMs - (horizon >> HlcLogicalBits)) / 86_400_000d:F1} days old");
        if (configuredPeers is { Count: 0 })
        {
            _lastHorizonHoldLogMs = nowMs;
            LogHorizonHeldByEmptyPeerList(_logger);
            return;
        }

        if (stable.Holder is not { } holder)
        {
            return;
        }

        var configured = configuredPeers is not null && configuredPeers.Contains(holder, StringComparer.Ordinal);
        var silentMs = cursors.TryGetValue(holder, out var cursor) ? nowMs - cursor.UpdatedAtMs : long.MaxValue;
        if (configured && silentMs < (long)HorizonHoldWarnAfter.TotalMilliseconds)
        {
            return;
        }

        _lastHorizonHoldLogMs = nowMs;
        var reason = configured
            ? (silentMs == long.MaxValue ? "configured, has never synced" : $"configured, silent for {silentMs / 86_400_000d:F1} days")
            : "no longer configured, its cursor row is kept";
        LogHorizonHeld(_logger, holder, reason, horizonAge);
    }

    private void ClearPeerMemory(string peerNode)
    {
        _recordedAcks.TryRemove(peerNode, out _);
        lock (_holdsGate)
        {
            _holds.RemoveAll(hold => string.Equals(hold.PeerNode, peerNode, StringComparison.Ordinal));
        }

        ForgetPeerFormat(peerNode);
        ForgetSnapshotBuckets(peerNode);
    }

    private static List<string> CollectDepartedCursorPeers(
        IReadOnlyList<string>? configuredPeers,
        IReadOnlySet<string>? trackedPeers,
        Dictionary<string, (long Hlc, long UpdatedAtMs)> cursors,
        DateTimeOffset now)
    {
        var departed = new List<string>();
        if (configuredPeers is not { Count: > 0 })
        {
            return departed;
        }

        var nowMs = now.ToUnixTimeMilliseconds();
        var boundMs = (long)DepartedPeerHoldBound.TotalMilliseconds;
        foreach (var (peer, cursor) in cursors)
        {
            if (configuredPeers.Contains(peer, StringComparer.Ordinal))
            {
                continue;
            }

            var expired = nowMs - cursor.UpdatedAtMs > boundMs;
            var forgotten = trackedPeers is { Count: > 0 } && !trackedPeers.Contains(peer);
            if (expired || forgotten)
            {
                departed.Add(peer);
            }
        }

        return departed;
    }

    private ValueTask<CatalogUnitOutcome> DeleteDepartedPeerStateAsync(
        List<string> departedPeers,
        CancellationToken cancellationToken) =>
        _db.WriteAsync<CatalogUnitOutcome>(
            async (conn, tx, ct) =>
            {
                await using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    var placeholders = new string[departedPeers.Count];
                    for (var i = 0; i < departedPeers.Count; i++)
                    {
                        placeholders[i] = $"@p{i}";
                        cmd.Parameters.AddWithValue(placeholders[i], departedPeers[i]);
                    }

                    var inList = string.Join(", ", placeholders);
                    cmd.CommandText =
                        $"""
                        DELETE FROM file_peer_cursors WHERE peer_node IN ({inList});
                        DELETE FROM file_peer_acks WHERE peer_node IN ({inList});
                        DELETE FROM file_reconcile_holds WHERE peer_node IN ({inList});
                        """;
                    await cmd.ExecuteNonQueryAsync(ct);
                }

                await tx.CommitAsync(ct);
                for (var i = 0; i < departedPeers.Count; i++)
                {
                    ClearPeerMemory(departedPeers[i]);
                    LogDepartedPeerDropped(_logger, departedPeers[i]);
                }

                return true;
            },
            ex => new FileCatalogStorageError($"Failed to drop file catalog state for departed peers: {ex.Message}"),
            msg => new FileCatalogStorageError(msg),
            cancellationToken);

    [LoggerMessage(EventId = 4196, Level = LogLevel.Warning, Message = "File tombstone horizon is held by peer {Peer} ({Reason}); the horizon is {HorizonAge} and tombstones are kept until the peer catches up")]
    private static partial void LogHorizonHeld(ILogger logger, string peer, string reason, string horizonAge);

    [LoggerMessage(EventId = 4197, Level = LogLevel.Warning, Message = "Replication is configured but the peer list is empty or unreadable; the file tombstone horizon is not advanced")]
    private static partial void LogHorizonHeldByEmptyPeerList(ILogger logger);

    [LoggerMessage(EventId = 4200, Level = LogLevel.Information, Message = "Dropped the file catalog cursor and holds of departed peer {PeerNode}")]
    private static partial void LogDepartedPeerDropped(ILogger logger, string peerNode);

    private ValueTask<CatalogUnitOutcome> RaiseTombstoneHorizonAsync(long candidate, long liveSinceMs, CancellationToken cancellationToken) =>
        _db.WriteAsync<CatalogUnitOutcome>(
            async (conn, tx, ct) =>
            {
                await using (var acksCmd = conn.CreateCommand())
                {
                    acksCmd.Transaction = tx;
                    acksCmd.CommandText = "DELETE FROM file_peer_acks WHERE advanced_at_ms < @liveSince;";
                    acksCmd.Parameters.AddWithValue("@liveSince", liveSinceMs);
                    await acksCmd.ExecuteNonQueryAsync(ct);
                }

                var raised = candidate > _tombstoneHorizon;
                if (raised)
                {
                    await WriteMetaLockedAsync(conn, tx, TombstoneHorizonMetaKey, candidate.ToString(CultureInfo.InvariantCulture), ct);
                }

                await tx.CommitAsync(ct);
                if (raised)
                {
                    _tombstoneHorizon = candidate;
                }

                _recordedAcks.Clear();
                return true;
            },
            ex => new FileCatalogStorageError($"Failed to raise the file tombstone horizon: {ex.Message}"),
            msg => new FileCatalogStorageError(msg),
            cancellationToken);

    private async ValueTask<CatalogUnitOutcome> RunPruneBatchesAsync(
        string sql,
        string boundName,
        long bound,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            var deleted = await _db.WriteAsync<CatalogCountOutcome>(
                async (conn, tx, ct) =>
                {
                    await using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = sql;
                    cmd.Parameters.AddWithValue(boundName, bound);
                    cmd.Parameters.AddWithValue("@batch", PruneBatchRows);
                    var rows = await cmd.ExecuteNonQueryAsync(ct);
                    await tx.CommitAsync(ct);
                    return rows;
                },
                ex => new FileCatalogStorageError($"Failed to prune file replication state: {ex.Message}"),
                msg => new FileCatalogStorageError(msg),
                cancellationToken);
            var step = deleted switch
            {
                FileCatalogStorageError failure => (CatalogUnitOutcome?)failure,
                int rows when rows < PruneBatchRows => (CatalogUnitOutcome?)true,
                int => null,
            };
            if (step is { } done)
            {
                return done;
            }
        }
    }

    private async ValueTask SeedClockAsync(CancellationToken cancellationToken)
    {
        var (maxHlc, hasBucketOrProjectTombstones, objectTombstones) = await _db.ReadAsync<(long, bool, List<(string BucketId, string Key)>?)>(
            async (conn, ct) =>
            {
                long hlc;
                await using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = "SELECT MAX(hlc) FROM file_oplog WHERE origin_node = @self;";
                    cmd.Parameters.AddWithValue("@self", _nodeId);
                    hlc = await cmd.ExecuteScalarAsync(ct) is long value ? value : 0L;
                }

                var bucketOrProjectPresent = true;
                await using (var tombCmd = conn.CreateCommand())
                {
                    tombCmd.CommandText =
                        """
                        SELECT EXISTS(SELECT 1 FROM bucket_tombstones LIMIT 1)
                            OR EXISTS(SELECT 1 FROM project_tombstones LIMIT 1);
                        """;
                    var tombScalar = await tombCmd.ExecuteScalarAsync(ct);
                    bucketOrProjectPresent = tombScalar is not null and not DBNull
                        && Convert.ToInt64(tombScalar, System.Globalization.CultureInfo.InvariantCulture) != 0;
                }

                var loaded = new List<(string BucketId, string Key)>();
                await using (var objCmd = conn.CreateCommand())
                {
                    objCmd.CommandText = "SELECT bucket_id, object_key FROM object_tombstones LIMIT @limit;";
                    objCmd.Parameters.AddWithValue("@limit", MaxTrackedTombstones + 1);
                    await using var reader = await objCmd.ExecuteReaderAsync(ct);
                    while (await reader.ReadAsync(ct))
                    {
                        loaded.Add((reader.GetString(0), reader.GetString(1)));
                    }
                }

                return (hlc, bucketOrProjectPresent, loaded);
            },
            static _ => (0L, true, null),
            cancellationToken);
        if (maxHlc > 0)
        {
            _clock.SeedFrom(maxHlc);
        }

        _hasBucketTombstones = hasBucketOrProjectTombstones;
        _tombstones.Clear();
        if (objectTombstones is not null && objectTombstones.Count <= MaxTrackedTombstones)
        {
            for (var i = 0; i < objectTombstones.Count; i++)
            {
                _tombstones.Add(objectTombstones[i]);
            }

            _tombstonesTracked = true;
        }
        else
        {
            _tombstonesTracked = false;
        }
    }
}
