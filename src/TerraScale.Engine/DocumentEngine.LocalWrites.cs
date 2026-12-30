using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    public const string LocalWritesSealedDetail =
        "This node is retiring and no longer accepts writes; nothing was written. Retry after the Retry-After delay to reach a node that accepts them.";

    private static readonly Func<string, bool> SealsEveryDatabase = static _ => true;

    private int _localWritesSealed;
    private Func<string, bool> _sealedDatabases = SealsEveryDatabase;

    public bool LocalWritesSealed => Volatile.Read(ref _localWritesSealed) == 1;

    public void SealLocalWrites() => Volatile.Write(ref _localWritesSealed, 1);

    public void UnsealLocalWrites() => Volatile.Write(ref _localWritesSealed, 0);

    public void ScopeLocalWriteSeal(Func<string, bool> sealsDatabase)
    {
        ArgumentNullException.ThrowIfNull(sealsDatabase);
        Volatile.Write(ref _sealedDatabases, sealsDatabase);
    }

    public bool RefusesLocalWrite(string databaseKey) =>
        Volatile.Read(ref _localWritesSealed) == 1 && Volatile.Read(ref _sealedDatabases)(databaseKey);

    private List<OpLogEntry> DrainAfterLocalDrop(string databaseKey, List<OpLogEntry> entries)
    {
        for (var i = 0; i < entries.Count; i++)
        {
            if (string.Equals(entries[i].Kind, OpLogKinds.CollectionDrop, StringComparison.Ordinal))
            {
                RequestParkedDrain(databaseKey);
                break;
            }
        }

        return entries;
    }

    private SqliteWriteOutcome? LocalCommitRefusal(string databaseKey)
    {
        if (RefusesLocalWrite(databaseKey))
        {
            return new SqliteBusy(LocalWritesSealedDetail);
        }

        return !_pendingRemoteDeletes.IsEmpty && _pendingRemoteDeletes.TryGetValue(databaseKey, out var deletedAt)
            ? new SqliteStorageFailure(
                $"Database '{databaseKey}' was deleted on another node (HLC {deletedAt}); the delete is still being applied here, so new writes are refused.")
            : null;
    }
}
