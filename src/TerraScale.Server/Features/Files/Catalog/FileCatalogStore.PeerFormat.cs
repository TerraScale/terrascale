namespace TerraScale.Server.Features.Files.Catalog;

public sealed partial class FileCatalogStore
{
    private readonly Lock _peerFormatGate = new();
    private readonly HashSet<string> _newFormatPeers = new(StringComparer.Ordinal);
    private readonly HashSet<string> _olderFormatPeers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _unconfirmedSince = new(StringComparer.Ordinal);

    public void NotePeerCatalogFormat(string peerNode, bool newFormat)
    {
        lock (_peerFormatGate)
        {
            _unconfirmedSince.Remove(peerNode);
            if (newFormat)
            {
                _newFormatPeers.Add(peerNode);
                _olderFormatPeers.Remove(peerNode);
            }
            else
            {
                _newFormatPeers.Remove(peerNode);
                _olderFormatPeers.Add(peerNode);
            }
        }
    }

    private string? OlderFormatPeer(IReadOnlyList<string>? configuredPeers)
    {
        if (configuredPeers is null)
        {
            return null;
        }

        lock (_peerFormatGate)
        {
            for (var i = 0; i < configuredPeers.Count; i++)
            {
                if (!_newFormatPeers.Contains(configuredPeers[i]))
                {
                    return configuredPeers[i];
                }
            }
        }

        return null;
    }

    private (string Peer, string Reason)? FormatHoldPeer(IReadOnlyList<string>? configuredPeers, DateTimeOffset now)
    {
        if (configuredPeers is null)
        {
            return null;
        }

        lock (_peerFormatGate)
        {
            string? waiting = null;
            for (var i = 0; i < configuredPeers.Count; i++)
            {
                var peer = configuredPeers[i];
                if (_newFormatPeers.Contains(peer))
                {
                    continue;
                }

                if (_olderFormatPeers.Contains(peer))
                {
                    return (peer, "the peer has not served the current file-catalog format");
                }

                if (!_unconfirmedSince.TryGetValue(peer, out var since))
                {
                    since = now;
                    _unconfirmedSince[peer] = since;
                }

                if (waiting is null && now - since >= OpLogHoldReportAfter)
                {
                    waiting = peer;
                }
            }

            return waiting is null ? null : (waiting, "the peer has not served the current file-catalog format");
        }
    }

    private void ForgetPeerFormat(string peerNode)
    {
        lock (_peerFormatGate)
        {
            _newFormatPeers.Remove(peerNode);
            _olderFormatPeers.Remove(peerNode);
            _unconfirmedSince.Remove(peerNode);
        }
    }

    private ValueTask<CatalogUnitOutcome> RetireOlderFormatOpsAsync(CancellationToken cancellationToken) =>
        _db.WriteAsync<CatalogUnitOutcome>(
            async (conn, tx, ct) =>
            {
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM file_oplog WHERE catalog_format = 0;";
                var removed = await cmd.ExecuteNonQueryAsync(ct);
                await tx.CommitAsync(ct);
                if (removed > 0)
                {
                    LogOlderFormatOpsRetired(_logger, removed);
                }

                return true;
            },
            ex => new FileCatalogStorageError($"Failed to remove older-format file op-log rows: {ex.Message}"),
            msg => new FileCatalogStorageError(msg),
            cancellationToken);

    [LoggerMessage(EventId = 4186, Level = LogLevel.Information, Message = "Removed {Count} older-format file op-log rows: every configured peer serves the current file-catalog format")]
    private static partial void LogOlderFormatOpsRetired(ILogger logger, int count);
}
