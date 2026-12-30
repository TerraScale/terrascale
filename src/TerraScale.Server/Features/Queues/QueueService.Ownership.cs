using TerraScale.Engine;

namespace TerraScale.Server.Features.Queues;

public sealed partial class QueueService
{
    private static QueueFailure OwnerUnavailable() =>
        new(503, "queue_owner_unavailable", DocumentEngine.QueueOwnerUnavailableDetail);

    private static bool IsOwnerLost(StorageFailure failure) =>
        string.Equals(failure.Detail, DocumentEngine.QueueOwnerUnavailableDetail, StringComparison.Ordinal);

    private async ValueTask<QueueOutcome> OwnedQueueAsync(string databaseKey, QueueCommand command, CancellationToken cancellationToken)
    {
        if (command is GetQueueCommand or ListQueues or BrowseQueueMessagesCommand or GetQueueMessageCommand)
        {
            return await _engine.QueueAsync(databaseKey, command, cancellationToken).ConfigureAwait(false);
        }
        using var operation = Enter();
        if (!operation.Allowed) { return OwnerUnavailable(); }
        var outcome = await _engine.QueueAsync(databaseKey, command, cancellationToken).ConfigureAwait(false);
        if (outcome is StorageFailure failure && IsOwnerLost(failure)) { return OwnerUnavailable(); }
        if (!operation.StillValid() && outcome is not QueueFailure and not StorageFailure) { return OwnerUnavailable(); }
        return outcome;
    }

    private async ValueTask<QueueReceiveBatchResult> OwnedReceiveBatchAsync(
        string databaseKey, string queue, IReadOnlyList<ReceiveQueueBatchItem> items, CancellationToken cancellationToken)
    {
        using var operation = Enter();
        if (!operation.Allowed) { return OwnerUnavailable(); }
        var outcome = await _engine.ReceiveQueueBatchAsync(databaseKey, queue, items, cancellationToken).ConfigureAwait(false);
        if (outcome is StorageFailure failure && IsOwnerLost(failure)) { return OwnerUnavailable(); }
        if (!operation.StillValid() && outcome is not QueueFailure and not StorageFailure) { return OwnerUnavailable(); }
        return outcome;
    }

    private async ValueTask<QueueAckBatchResult> OwnedAckBatchAsync(
        string databaseKey, string queue, IReadOnlyList<AckQueueBatchItem> items, CancellationToken cancellationToken)
    {
        using var operation = Enter();
        if (!operation.Allowed) { return OwnerUnavailable(); }
        var outcome = await _engine.AckQueueBatchAsync(databaseKey, queue, items, cancellationToken).ConfigureAwait(false);
        if (outcome is StorageFailure failure && IsOwnerLost(failure)) { return OwnerUnavailable(); }
        if (!operation.StillValid() && outcome is not QueueFailure and not StorageFailure) { return OwnerUnavailable(); }
        return outcome;
    }

    private QueueOpHandle Enter() => _authority?.EnterOperation() ?? new QueueOpHandle(null, string.Empty, 0, 0, Allowed: true);
}
