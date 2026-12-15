using System.Text.Json;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    public async ValueTask<QueueOutcome> QueueAsync(string databaseKey, QueueCommand command, CancellationToken cancellationToken = default)
    {
        if (IsPlatformDatabaseKey(databaseKey)) { return new QueueFailure(403, "protected_database", "Queues require an application database."); }
        await using var gate = await _gates.AcquireAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        var opened = await OpenHotLockedAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return opened switch
        {
            HotConnectionScope scope => await RunQueueAsync(scope, databaseKey, command, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private async ValueTask<QueueOutcome> RunQueueAsync(HotConnectionScope scope, string databaseKey, QueueCommand command, CancellationToken cancellationToken)
    {
        using (scope)
        {
            var conn = scope.Connection;
            if (!SqliteAdapter.TryBeginImmediate(conn, out var opened, out var failure)) { return failure; }
            await using var tx = opened;
            List<PendingOp> pending = [];
            var result = ExecuteQueue(conn, tx, command, pending);
            if (result is StorageFailure or QueueFailure || pending.Count == 0)
            {
                await SqliteAdapter.RollbackQuietlyAsync(tx).ConfigureAwait(false);
                return result;
            }
            var commit = await CommitWithOpLogAsync(conn, tx, databaseKey, pending, cancellationToken).ConfigureAwait(false);
            return commit switch
            {
                int => result,
                SqliteUniqueViolation u => new StorageFailure(u.Detail),
                SqliteForeignKeyViolation f => new StorageFailure(f.Detail),
                SqliteConstraintViolation c => new StorageFailure(c.Detail),
                SqliteBusy b => StorageFailure.Busy(b.Detail),
                SqliteStorageFailure s => new StorageFailure(s.Detail),
            };
        }
    }

    private QueueOutcome ExecuteQueue(SqliteConnection conn, SqliteTransaction tx, QueueCommand command, List<PendingOp> pending)
    {
        try
        {
            return new QueueStore(conn, tx, timeProvider.GetUtcNow().ToUnixTimeMilliseconds()).Run(command, pending);
        }
        catch (SqliteException ex)
        {
            return new StorageFailure(ex.Message);
        }
        catch (JsonException)
        {
            return new QueueFailure(400, "validation_error", "The queue message cannot be represented as JSON.");
        }
    }

    private TransactionOutcome? EnqueueInTransaction(SqliteConnection conn, SqliteTransaction tx, string databaseKey,
        TransactionOperation op, List<TransactionResultItem> results, List<PendingOp> pending)
    {
        if (IsPlatformDatabaseKey(databaseKey) || op.Id is not null || op.Data is not { ValueKind: JsonValueKind.Object } data)
        {
            return new EngineValidationFailure("Enqueue requires an application database, a queue name in collection and a send request in data.");
        }
        QueueSend? message;
        try { message = data.Deserialize<QueueSend>(EngineJson.Options); }
        catch (JsonException) { return new EngineValidationFailure("Invalid Enqueue data."); }
        if (message is null) { return new EngineValidationFailure("Missing Enqueue data."); }
        var outcome = ExecuteQueue(conn, tx, new SendQueueCommand(op.Collection, [message]), pending);
        if (outcome is QueueFailure failure) { return new EngineValidationFailure(failure.Message); }
        if (outcome is StorageFailure storage) { return storage; }
        if (outcome is not QueueSent sent) { return new StorageFailure("Missing queue receipt."); }
        results.Add(new TransactionResultItem(op.Op, op.Collection, sent.Messages[0].Id, null));
        return null;
    }
}
