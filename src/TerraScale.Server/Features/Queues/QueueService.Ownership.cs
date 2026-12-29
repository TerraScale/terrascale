using TerraScale.Engine;

namespace TerraScale.Server.Features.Queues;

public sealed partial class QueueService
{
    private static QueueFailure OwnerUnavailable() =>
        new(503, "queue_owner_unavailable", "The database queue owner is unavailable. Retry when it is reachable.");

    private async ValueTask<QueueOutcome> OwnedQueueAsync(string databaseKey, QueueCommand command, CancellationToken cancellationToken)
    {
        if (command is GetQueueCommand or ListQueues or BrowseQueueMessagesCommand or GetQueueMessageCommand)
        {
            return await _engine.QueueAsync(databaseKey, command, cancellationToken).ConfigureAwait(false);
        }
        using var operation = Enter();
        return operation.Allowed
            ? await _engine.QueueAsync(databaseKey, command, cancellationToken).ConfigureAwait(false)
            : OwnerUnavailable();
    }

    private async ValueTask<QueueReceiveBatchResult> OwnedReceiveBatchAsync(
        string databaseKey, string queue, IReadOnlyList<ReceiveQueueBatchItem> items, CancellationToken cancellationToken)
    {
        using var operation = Enter();
        return operation.Allowed
            ? await _engine.ReceiveQueueBatchAsync(databaseKey, queue, items, cancellationToken).ConfigureAwait(false)
            : OwnerUnavailable();
    }

    private async ValueTask<QueueAckBatchResult> OwnedAckBatchAsync(
        string databaseKey, string queue, IReadOnlyList<AckQueueBatchItem> items, CancellationToken cancellationToken)
    {
        using var operation = Enter();
        return operation.Allowed
            ? await _engine.AckQueueBatchAsync(databaseKey, queue, items, cancellationToken).ConfigureAwait(false)
            : OwnerUnavailable();
    }

    private QueueOpHandle Enter() => _authority?.EnterOperation() ?? new QueueOpHandle(null, string.Empty, Allowed: true);
}
