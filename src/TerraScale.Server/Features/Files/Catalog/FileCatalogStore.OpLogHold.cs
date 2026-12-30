namespace TerraScale.Server.Features.Files.Catalog;

public sealed partial class FileCatalogStore
{
    private static readonly TimeSpan OpLogHoldReportAfter = TimeSpan.FromMinutes(10);

    private string? _opLogHoldStatus;
    private string? _opLogHoldLogged;

    public string? OpLogHoldStatus => Volatile.Read(ref _opLogHoldStatus);

    private ValueTask<CatalogUnitOutcome> DropUnconfiguredAcksAsync(IReadOnlyList<string> configuredPeers, CancellationToken cancellationToken) =>
        configuredPeers.Count == 0
            ? ValueTask.FromResult<CatalogUnitOutcome>(true)
            : _db.WriteAsync<CatalogUnitOutcome>(
            async (conn, tx, ct) =>
            {
                var names = new List<string>();
                await using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    var placeholders = new string[configuredPeers.Count];
                    for (var i = 0; i < configuredPeers.Count; i++)
                    {
                        placeholders[i] = $"@p{i}";
                        cmd.Parameters.AddWithValue(placeholders[i], configuredPeers[i]);
                    }

                    cmd.CommandText = $"DELETE FROM file_peer_acks WHERE peer_node NOT IN ({string.Join(", ", placeholders)}) RETURNING peer_node;";
                    await using var reader = await cmd.ExecuteReaderAsync(ct);
                    while (await reader.ReadAsync(ct))
                    {
                        names.Add(reader.GetString(0));
                    }
                }

                await tx.CommitAsync(ct);
                for (var i = 0; i < names.Count; i++)
                {
                    _recordedAcks.TryRemove(names[i], out _);
                    LogAckDropped(_logger, names[i]);
                }

                return true;
            },
            ex => new FileCatalogStorageError($"Failed to drop the op-log positions of removed peers: {ex.Message}"),
            msg => new FileCatalogStorageError(msg),
            cancellationToken);

    private ValueTask<CatalogUnitOutcome> ReportOpLogHoldAsync(
        string? blockingFormatPeer,
        IReadOnlyList<string>? configuredPeers,
        OpLogAckHolder? ackHolder,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var formatHold = blockingFormatPeer is null ? null : FormatHoldPeer(configuredPeers, now);
        var (peer, reason, afterSeq) = (formatHold, blockingFormatPeer is null ? ackHolder : null) switch
        {
            ({ } older, _) => (older.Peer, older.Reason, 0L),
            (null, { } holder) => (holder.PeerNode, "the peer has not acknowledged them", holder.AckedSeq),
            (null, null) => (string.Empty, string.Empty, long.MaxValue),
        };
        return _db.ReadAsync<CatalogUnitOutcome>(
            async (conn, ct) =>
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*), COALESCE(MIN(hlc), 0) FROM file_oplog WHERE seq > @after;";
                cmd.Parameters.AddWithValue("@after", afterSeq);
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                await reader.ReadAsync(ct);
                var rows = reader.GetInt64(0);
                var since = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(1) >> HlcLogicalBits);
                NoteOpLogHold(rows > 0 && now - since >= OpLogHoldReportAfter ? peer : null, reason, since, rows);
                return true;
            },
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
    }

    private void NoteOpLogHold(string? peer, string reason, DateTimeOffset since, long rows)
    {
        if (peer is null)
        {
            Volatile.Write(ref _opLogHoldStatus, null);
            _opLogHoldLogged = null;
            return;
        }

        Volatile.Write(ref _opLogHoldStatus, $"op log held for peer {peer} since {since:O}, {rows} rows ({reason})");
        var key = $"{peer}\n{reason}";
        if (!string.Equals(_opLogHoldLogged, key, StringComparison.Ordinal))
        {
            _opLogHoldLogged = key;
            LogOpLogHeld(_logger, peer, since, rows, reason);
        }
    }

    private sealed record OpLogAckHolder(string PeerNode, long AckedSeq);

    [LoggerMessage(EventId = 4188, Level = LogLevel.Warning, Message = "File op log held for peer {PeerNode} since {Since}: {Rows} rows are kept because {Reason}; remove the peer from the peer list if it is gone for good")]
    private static partial void LogOpLogHeld(ILogger logger, string peerNode, DateTimeOffset since, long rows, string reason);

    [LoggerMessage(EventId = 4189, Level = LogLevel.Information, Message = "Dropped the file op-log position of peer {PeerNode}: it is no longer in the peer list, so it no longer holds the op log")]
    private static partial void LogAckDropped(ILogger logger, string peerNode);
}
