using TerraScale.Engine;

namespace TerraScale.Server.Features.Queues;

public sealed partial class QueueService
{
    private static QueueFailure OwnerUnavailable() =>
        new(503, "queue_owner_unavailable", DocumentEngine.QueueOwnerUnavailableDetail);

    private static QueueFailure NothingDone(QueueCommand? command = null) =>
        command is null or SendQueueCommand or ReceiveQueueCommand or SettleQueueCommand or PublishTopicCommand or CancelQueueMessageCommand or ReleaseQueueMessagesCommand
            ? new(503, QueueAuthority.MovingCode, QueueAuthority.MovingDetail)
            : OwnerUnavailable();

    private static bool IsOwnerLost(StorageFailure failure) =>
        string.Equals(failure.Detail, DocumentEngine.QueueOwnerUnavailableDetail, StringComparison.Ordinal);

    private async ValueTask<QueueOutcome> OwnedQueueAsync(string databaseKey, QueueCommand command, CancellationToken cancellationToken)
    {
        if (command is GetQueueCommand or ListQueues or BrowseQueueMessagesCommand or GetQueueMessageCommand or ListTopicsCommand)
        {
            return await _engine.QueueAsync(databaseKey, command, cancellationToken).ConfigureAwait(false);
        }
        using var operation = Enter();
        if (!operation.Allowed) { return NothingDone(command); }
        var outcome = await _engine.QueueAsync(databaseKey, command, cancellationToken).ConfigureAwait(false);
        if (outcome is StorageFailure failure && IsOwnerLost(failure)) { return NothingDone(command); }
        if (command is ReceiveQueueCommand && outcome is QueueReceived && !operation.StillValid()) { return OwnerUnavailable(); }
        return outcome;
    }

    private async ValueTask<QueueReceiveBatchResult> OwnedReceiveBatchAsync(
        string databaseKey, string queue, IReadOnlyList<ReceiveQueueBatchItem> items, CancellationToken cancellationToken)
    {
        using var operation = Enter();
        if (!operation.Allowed) { return NothingDone(); }
        var outcome = await _engine.ReceiveQueueBatchAsync(databaseKey, queue, items, cancellationToken).ConfigureAwait(false);
        if (outcome is StorageFailure failure && IsOwnerLost(failure)) { return NothingDone(); }
        if (!operation.StillValid() && outcome is not QueueFailure and not StorageFailure) { return OwnerUnavailable(); }
        return outcome;
    }

    private async ValueTask<QueueExchangeResult> OwnedExchangeAsync(
        string databaseKey, IReadOnlyList<AckQueueBatchItem> items, ReceiveQueueCommand receive, CancellationToken cancellationToken)
    {
        using var operation = Enter();
        if (!operation.Allowed) { return NothingDone(); }
        var outcome = await _engine.ExchangeQueueAsync(databaseKey, items, receive, cancellationToken).ConfigureAwait(false);
        if (outcome is StorageFailure failure && IsOwnerLost(failure)) { return NothingDone(); }
        if (!operation.StillValid() && outcome is QueueExchanged) { return OwnerUnavailable(); }
        return outcome;
    }

    private async ValueTask<QueueAckBatchResult> OwnedAckBatchAsync(
        string databaseKey, string queue, IReadOnlyList<AckQueueBatchItem> items, CancellationToken cancellationToken)
    {
        using var operation = Enter();
        if (!operation.Allowed) { return NothingDone(); }
        var outcome = await _engine.AckQueueBatchAsync(databaseKey, queue, items, cancellationToken).ConfigureAwait(false);
        if (outcome is StorageFailure failure && IsOwnerLost(failure)) { return NothingDone(); }
        return outcome;
    }

    private QueueOpHandle Enter() => _authority?.EnterOperation() ?? new QueueOpHandle(null, string.Empty, 0, 0, Allowed: true);
}
