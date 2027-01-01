using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed record DeleteConflict(string DatabaseKey, string OpId, long Hlc);

public readonly union DeleteConflictPage(IReadOnlyList<DeleteConflict>, StorageFailure);

public readonly record struct DeleteConflictResolved(string Reason);

public readonly record struct DeleteConflictRetained(string Reason);

public readonly union DeleteConflictOutcome(DeleteConflictResolved, DeleteConflictRetained, StorageFailure);

public sealed partial class DocumentEngine
{
    public async ValueTask<DeleteConflictPage> ListDeleteConflictsAsync(string after, CancellationToken cancellationToken)
    {
        IReadOnlyList<DeleteConflict> page = [];
        var failure = await WithSystemConnectionAsync(async conn =>
        {
            var rows = await SqliteAdapter.QueryAsync(
                conn,
                transaction: null,
                """
                SELECT substr(letter_id, length(@prefix) + 1), op_id, hlc FROM _ts_dead_letters
                WHERE reason_code = @code AND kind = @kind AND letter_id > @prefix || @after
                  AND substr(letter_id, 1, length(@prefix)) = @prefix
                ORDER BY letter_id LIMIT @limit;
                """,
                [("@prefix", DeadLetterReasons.DatabaseNewerOps + ":"), ("@after", after), ("@code", DeadLetterReasons.DatabaseNewerOps),
                    ("@kind", OpLogKinds.DatabaseDelete), ("@limit", PendingDeleteBatch)],
                static reader => new DeleteConflict(reader.GetString(0), reader.GetString(1), reader.GetInt64(2)),
                cancellationToken).ConfigureAwait(false);
            if (rows is not IReadOnlyList<DeleteConflict> found)
            {
                return QueryFailure(rows);
            }

            page = found;
            return null;
        }, cancellationToken).ConfigureAwait(false);
        return failure is { } error ? error : (DeleteConflictPage)page;
    }

    public async ValueTask<DeleteConflictOutcome> RecheckDeleteConflictAsync(
        DeleteConflict conflict,
        Func<string, CancellationToken, ValueTask<bool>> confirmedAbsentFromColdStore,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(conflict);
        ArgumentNullException.ThrowIfNull(confirmedAbsentFromColdStore);
        var key = conflict.DatabaseKey;
        if (!Identifiers.IsValidDatabaseKey(key) || IsPlatformDatabaseKey(key) || conflict.Hlc <= 0)
        {
            return new DeleteConflictRetained("invalid");
        }

        await using var lease = await _gates.AcquireAsync(key, cancellationToken).ConfigureAwait(false);
        if (_pendingRemoteDeletes.ContainsKey(key))
        {
            return new DeleteConflictRetained("pending");
        }

        string reason;
        var path = DatabasePath(key);
        if (File.Exists(path))
        {
            var probe = await ProbeForRemoteDeleteAsync(path, conflict.Hlc, cancellationToken).ConfigureAwait(false);
            var verdict = JudgeRemoteDelete(probe, conflict.Hlc, seeded: false);
            if (verdict is StorageFailure error)
            {
                return error;
            }

            if (verdict is not RemoteDeleteSettled)
            {
                return new DeleteConflictRetained(verdict is RemoteDeleteNewer ? "mixed" : "older");
            }

            reason = probe is RemoteDeleteProbe p && p.RestoredHlc > conflict.Hlc ? "restored" : "newer";
        }
        else
        {
            if (_hot.IsHot(key) || !await confirmedAbsentFromColdStore(key, cancellationToken).ConfigureAwait(false))
            {
                return new DeleteConflictRetained("unverified");
            }

            reason = "absent";
        }

        var removed = false;
        var failure = await WithSystemConnectionAsync(async conn =>
        {
            var write = await SqliteAdapter.ExecuteAsync(
                conn,
                transaction: null,
                """
                DELETE FROM _ts_dead_letters
                WHERE letter_id = @id AND reason_code = @code AND kind = @kind AND op_id = @op AND hlc = @hlc
                  AND NOT EXISTS (SELECT 1 FROM _ts_pending_db_deletes WHERE database_key = @key);
                """,
                [("@id", $"{DeadLetterReasons.DatabaseNewerOps}:{key}"), ("@code", DeadLetterReasons.DatabaseNewerOps),
                    ("@kind", OpLogKinds.DatabaseDelete), ("@op", conflict.OpId), ("@hlc", conflict.Hlc), ("@key", key)],
                cancellationToken).ConfigureAwait(false);
            removed = write is 1;
            return MapReplicationWriteFailure(write);
        }, cancellationToken).ConfigureAwait(false);
        if (failure is { } failed)
        {
            return failed;
        }

        return removed ? new DeleteConflictResolved(reason) : new DeleteConflictRetained("changed");
    }
}
