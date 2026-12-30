using Microsoft.Data.Sqlite;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;
using TerraScale.Storage;

namespace TerraScale.Engine;

public readonly record struct StrongCommitGranted(object? Turn);

public readonly record struct StrongCommitRefused;

public readonly record struct StrongCommitUndecided;

public readonly union StrongCommitVerdict(StrongCommitGranted, StrongCommitRefused, StrongCommitUndecided);

public interface IStrongCommits
{
    bool IsKnownEventual(string databaseKey);

    ValueTask<bool?> IsStrongAsync(string databaseKey, CancellationToken cancellationToken);

    ValueTask<StrongCommitVerdict> ReplicateAsync(string databaseKey, IReadOnlyList<OpLogEntry> entries, long previousSeq, CancellationToken cancellationToken);

    void Settle(object? turn, bool committed);
}

public sealed partial class DocumentEngine
{
    public const string StrongUnavailableDetail =
        "No server can confirm this write for the strongly consistent database right now; nothing was written. Retry after the Retry-After delay.";

    public const string StrongUndecidedDetail =
        "The strongly consistent database could not confirm this write in time. It may or may not be saved: read the data before you send it again.";

    private const string StrongFastPathDetail = "A strongly consistent database cannot commit on the synchronous write path.";

    private IStrongCommits? _strongCommits;

    public void UseStrongCommits(IStrongCommits strongCommits)
    {
        ArgumentNullException.ThrowIfNull(strongCommits);
        Volatile.Write(ref _strongCommits, strongCommits);
    }

    private bool NeedsStrongPath(string databaseKey) =>
        Volatile.Read(ref _strongCommits) is { } strong && !IsPlatformDatabaseKey(databaseKey) && !strong.IsKnownEventual(databaseKey);

    public ValueTask<bool> KeepsOwnerOrderAsync(string databaseKey, CancellationToken cancellationToken = default) =>
        NeedsStrongPath(databaseKey) && Volatile.Read(ref _strongCommits) is { } strong
            ? IsDecidedStrongAsync(strong, databaseKey, cancellationToken)
            : ValueTask.FromResult(false);

    private static async ValueTask<bool> IsDecidedStrongAsync(IStrongCommits strong, string databaseKey, CancellationToken cancellationToken) =>
        await strong.IsStrongAsync(databaseKey, cancellationToken).ConfigureAwait(false) is not false;

    private bool TryRentLocalRawWriter(DbLeaseSlot slot, string databaseKey, out DedicatedRawWriterLease lease)
    {
        if (NeedsStrongPath(databaseKey))
        {
            lease = default;
            return false;
        }

        return TryRentDedicatedRawWriter(slot, out lease);
    }

    private async ValueTask<(IStrongCommits? Strong, bool Known)> StrongCommitsForAsync(string databaseKey, CancellationToken cancellationToken)
    {
        if (!NeedsStrongPath(databaseKey) || Volatile.Read(ref _strongCommits) is not { } strong)
        {
            return (null, true);
        }

        return await strong.IsStrongAsync(databaseKey, cancellationToken).ConfigureAwait(false) is { } decided
            ? (decided ? strong : null, true)
            : (null, false);
    }

    private static async ValueTask<SqliteWriteOutcome> CommitStrongAsync(
        IStrongCommits strong, SqliteConnection conn, SqliteTransaction tx, string databaseKey, List<OpLogEntry> entries, CancellationToken cancellationToken)
    {
        var previous = await SqliteAdapter.ScalarAsync(
            conn, tx, "SELECT seq FROM _ts_oplog WHERE seq < @first ORDER BY seq DESC LIMIT 1;", [("@first", entries[0].Seq)], cancellationToken).ConfigureAwait(false);
        if (previous is not SqliteScalarValue { Value: var value })
        {
            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return new SqliteBusy(StrongUnavailableDetail);
        }

        var verdict = await strong.ReplicateAsync(databaseKey, entries, value is long seq ? seq : 0L, cancellationToken).ConfigureAwait(false);
        object? turn = null;
        switch (verdict)
        {
            case StrongCommitRefused:
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                return new SqliteBusy(StrongUnavailableDetail);
            case StrongCommitUndecided:
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                return new SqliteBusy(StrongUndecidedDetail);
            case StrongCommitGranted granted:
                turn = granted.Turn;
                break;
        }

        var committed = false;
        try
        {
            var commit = await SqliteAdapter.CommitAsync(tx, CancellationToken.None).ConfigureAwait(false);
            committed = commit is int;
            if (committed)
            {
                return commit;
            }

            await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
            return new SqliteBusy(StrongUndecidedDetail);
        }
        finally
        {
            strong.Settle(turn, committed);
        }
    }

    private static PendingOp DocumentWriteOpFromSnapshot(string kind, string collection, string docId, byte[] snapshotUtf8) =>
        new(kind, collection, docId, string.Empty, 0, snapshotUtf8);

    private static SqliteWriteOutcome? CollectEntry(List<OpLogEntry> entries, OpLogEntry entry)
    {
        entries.Add(entry);
        return null;
    }

    public static void SyncDirectory(string directory) => DurableFiles.SyncDirectory(directory);

    public async ValueTask<bool> HoldsOperationAsync(string databaseKey, string opId, CancellationToken cancellationToken = default)
    {
        var opened = await OpenLocalAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        if (opened is not SqliteConnection conn)
        {
            return false;
        }

        await using (conn)
        {
            return await SqliteAdapter.ScalarAsync(conn, transaction: null, "SELECT 1 FROM _ts_oplog WHERE op_id = @opId LIMIT 1;", [("@opId", opId)], cancellationToken).ConfigureAwait(false)
                is SqliteScalarValue { Value: long };
        }
    }

    public void FlushDatabaseToDisk(string databaseKey)
    {
        var path = DatabasePath(databaseKey);
        foreach (var file in new[] { path + "-wal", path })
        {
            if (!File.Exists(file))
            {
                continue;
            }

            using var handle = File.OpenHandle(file, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            RandomAccess.FlushToDisk(handle);
        }
    }

    public async ValueTask<bool> FollowsPeerCursorAsync(
        string databaseKey, string sourceNode, IReadOnlyList<OpLogEntry> entries, IReadOnlyList<OpLogSkip> skipped, CancellationToken cancellationToken = default)
    {
        for (var i = 1; i < entries.Count; i++)
        {
            if (entries[i].Seq <= entries[i - 1].Seq)
            {
                return false;
            }
        }

        if (await OpenLocalAsync(databaseKey, cancellationToken).ConfigureAwait(false) is not SqliteConnection conn)
        {
            return false;
        }

        await using (conn)
        {
            return await ContiguousCursorAsync(conn, null, sourceNode, entries, skipped, entries.Count, cancellationToken).ConfigureAwait(false) is long reached
                && reached >= entries[^1].Seq;
        }
    }

    public async ValueTask<StorageFailure?> SkipOpLogSequenceAsync(string databaseKey, long by, long atLeast, CancellationToken cancellationToken = default)
    {
        await using var gate = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        var opened = await OpenHotLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            HotConnectionScope scope => await SkipOpLogSequenceAsync(scope, by, atLeast, cancellationToken).ConfigureAwait(false),
            SqliteBusy busy => StorageFailure.Busy(busy.Detail),
            SqliteStorageFailure failure => new StorageFailure(failure.Detail),
        };
    }

    private static async ValueTask<StorageFailure?> SkipOpLogSequenceAsync(HotConnectionScope scope, long by, long atLeast, CancellationToken cancellationToken)
    {
        using (scope)
        {
            var seeded = await SqliteAdapter.ExecuteAsync(
                scope.Connection,
                transaction: null,
                "INSERT INTO sqlite_sequence (name, seq) SELECT '_ts_oplog', 0 WHERE NOT EXISTS (SELECT 1 FROM sqlite_sequence WHERE name = '_ts_oplog');",
                [],
                cancellationToken).ConfigureAwait(false);
            return MapReplicationWriteFailure(seeded) ?? MapReplicationWriteFailure(await SqliteAdapter.ExecuteAsync(
                scope.Connection,
                transaction: null,
                "UPDATE sqlite_sequence SET seq = MAX(seq + @by, @atLeast) WHERE name = '_ts_oplog';",
                [("@by", by), ("@atLeast", atLeast)],
                cancellationToken).ConfigureAwait(false));
        }
    }
}
