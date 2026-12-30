using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    public const string LocalWritesSealedDetail =
        "This node is retiring and no longer accepts writes; nothing was written. Retry after the Retry-After delay to reach a node that accepts them.";

    public const string QueueOwnerUnavailableDetail =
        "The database queue owner is unavailable. Retry when it is reachable.";

    private static readonly Func<string, bool> SealsEveryDatabase = static _ => true;

    private int _localWritesSealed;
    private Func<string, bool> _sealedDatabases = SealsEveryDatabase;
    private Func<string, bool>? _queueCommitAllowed;

    public void SetQueueCommitGuard(Func<string, bool> allowed)
    {
        ArgumentNullException.ThrowIfNull(allowed);
        Volatile.Write(ref _queueCommitAllowed, allowed);
    }

    private bool IsQueueCommitAllowed(string databaseKey) =>
        Volatile.Read(ref _queueCommitAllowed) is not { } guard || guard(databaseKey);

    private static bool HasQueueOp(List<PendingOp> ops)
    {
        for (var i = 0; i < ops.Count; i++)
        {
            if (string.Equals(ops[i].Kind, OpLogKinds.Queue, StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    public bool TryGetCachedLocalWatermark(string databaseKey, out long lastSeq, out long restoreEpoch)
    {
        if (_hot.Peek(databaseKey) is { State: HotState.Hot } slot && slot.TryGetOriginWatermark(nodeId, out var watermark))
        {
            lastSeq = watermark.MaxSeq;
            restoreEpoch = slot.RestoreEpoch;
            return true;
        }
        lastSeq = 0;
        restoreEpoch = 0;
        return false;
    }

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
            if (entries[i].Kind is not (OpLogKinds.DocumentInsert or OpLogKinds.DocumentUpdate or OpLogKinds.DocumentUpsert or OpLogKinds.DocumentDelete or OpLogKinds.Queue or OpLogKinds.DatabaseDelete or OpLogKinds.DatabaseDeleteCollection))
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
