using System.Text.Json;
using TerraScale.Engine.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Replication;

public sealed record PeerWalkState(long ModifiedSinceMs, long StartedAtMs, string? After);

public sealed record PeerLedgerEntry(string Node, string Region, string Url)
{
    public long ReconciledThroughMs { get; init; } = -1;

    public PeerWalkState? Walk { get; init; }

    public IReadOnlyList<string> Pending { get; init; } = [];

    public DateTimeOffset? DepartedAt { get; init; }

    public PeerDescriptor Descriptor => new(Node, Region, Url);
}

public sealed record ReplicationLedgerDocument(IReadOnlyList<PeerLedgerEntry>? Peers);

public sealed record ColdCursorRecord(long LastSeq, long MaxHlc, long RestoreEpoch, IReadOnlyList<PeerCursor> PeerCursors);

public sealed partial class ReplicationSyncLedger
{
    private const string LedgerFileName = "peers-ledger.json";
    private const string ColdDirectoryName = "cold";

    private readonly string _ledgerPath;
    private readonly string _coldDirectory;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, PeerLedgerEntry> _peers = new(StringComparer.Ordinal);

    public ReplicationSyncLedger(string stateDirectory, ILogger logger)
    {
        _logger = logger;
        _ledgerPath = Path.Combine(stateDirectory, LedgerFileName);
        _coldDirectory = Path.Combine(stateDirectory, ColdDirectoryName);
        Directory.CreateDirectory(_coldDirectory);
        Load();
    }

    public PeerLedgerEntry? Get(string node)
    {
        lock (_gate)
        {
            return _peers.TryGetValue(node, out var entry) ? entry : null;
        }
    }

    public IReadOnlyList<PeerLedgerEntry> Snapshot()
    {
        lock (_gate)
        {
            return [.. _peers.Values];
        }
    }

    public PeerLedgerEntry Track(PeerDescriptor peer)
    {
        lock (_gate)
        {
            if (_peers.TryGetValue(peer.Node, out var existing))
            {
                if (existing.DepartedAt is null
                    && string.Equals(existing.Url, peer.Url, StringComparison.Ordinal)
                    && string.Equals(existing.Region, peer.Region, StringComparison.Ordinal))
                {
                    return existing;
                }

                var rejoined = existing with { Region = peer.Region, Url = peer.Url, DepartedAt = null };
                _peers[peer.Node] = rejoined;
                SaveLocked();
                return rejoined;
            }

            var created = new PeerLedgerEntry(peer.Node, peer.Region, peer.Url);
            _peers[peer.Node] = created;
            SaveLocked();
            return created;
        }
    }

    public void Update(PeerLedgerEntry entry)
    {
        lock (_gate)
        {
            _peers[entry.Node] = entry;
            SaveLocked();
        }
    }

    public void Remove(string node)
    {
        lock (_gate)
        {
            if (_peers.Remove(node))
            {
                SaveLocked();
            }
        }
    }

    public ColdCursorRecord? ReadCold(string databaseKey)
    {
        try
        {
            var path = ColdPath(databaseKey);
            return File.Exists(path)
                ? JsonSerializer.Deserialize<ColdCursorRecord>(File.ReadAllBytes(path), ServerJson.Options)
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            LogStateIoFailed(_logger, databaseKey, ex.Message);
            return null;
        }
    }

    public bool WriteCold(string databaseKey, ColdCursorRecord record) =>
        WriteAtomic(ColdPath(databaseKey), JsonSerializer.SerializeToUtf8Bytes(record, ServerJson.Options), databaseKey);

    public void DeleteCold(string databaseKey)
    {
        try
        {
            File.Delete(ColdPath(databaseKey));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogStateIoFailed(_logger, databaseKey, ex.Message);
        }
    }

    private string ColdPath(string databaseKey) => Path.Combine(_coldDirectory, $"{databaseKey}.json");

    private void Load()
    {
        ReplicationLedgerDocument? document;
        try
        {
            if (!File.Exists(_ledgerPath))
            {
                return;
            }

            document = JsonSerializer.Deserialize<ReplicationLedgerDocument>(File.ReadAllBytes(_ledgerPath), ServerJson.Options);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            LogStateIoFailed(_logger, LedgerFileName, ex.Message);
            return;
        }

        foreach (var entry in document?.Peers ?? [])
        {
            if (entry is { Node.Length: > 0, Url.Length: > 0 })
            {
                _peers[entry.Node] = entry with { Pending = entry.Pending ?? [] };
            }
        }
    }

    private void SaveLocked()
    {
        var document = new ReplicationLedgerDocument([.. _peers.Values.OrderBy(static peer => peer.Node, StringComparer.Ordinal)]);
        WriteAtomic(_ledgerPath, JsonSerializer.SerializeToUtf8Bytes(document, ServerJson.Options), LedgerFileName);
    }

    private bool WriteAtomic(string path, byte[] content, string subject)
    {
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
            {
                stream.Write(content);
            }

            File.Move(temp, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogStateIoFailed(_logger, subject, ex.Message);
            PeerHttpClient.DiscardFile(temp);
            return false;
        }
    }

    [LoggerMessage(EventId = 7130, Level = LogLevel.Warning, Message = "Replication state file for {Subject} could not be read or written: {Detail}")]
    private static partial void LogStateIoFailed(ILogger logger, string subject, string detail);
}
