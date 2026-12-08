namespace TerraScale.Server.Features.Files.Catalog;

public sealed partial class FileCatalogStore
{
    private readonly Lock _peerFormatGate = new();
    private readonly HashSet<string> _newFormatPeers = new(StringComparer.Ordinal);

    public void NotePeerCatalogFormat(string peerNode, bool newFormat)
    {
        lock (_peerFormatGate)
        {
            if (newFormat)
            {
                _newFormatPeers.Add(peerNode);
            }
            else
            {
                _newFormatPeers.Remove(peerNode);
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
