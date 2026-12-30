using TerraScale.Engine;

namespace TerraScale.Server.Features.Queues;

public sealed partial class QueueService
{
    internal async ValueTask<QueueExchangeResult> ExchangeAsync(
        string database,
        IReadOnlyList<AckQueueBatchItem> items,
        ReceiveQueueCommand receive,
        int waitMs,
        CancellationToken cancellationToken)
    {
        var ackStats = BeginStatsMutation(database, receive.Queue);
        var receiveStats = BeginStatsMutation(database, receive.Queue);
        QueueExchangeResult outcome;
        try
        {
            outcome = await OwnedExchangeAsync(database, items, receive, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            EndStatsMutationInvalidate(ackStats);
            EndStatsMutationInvalidate(receiveStats);
            throw;
        }

        if (outcome is not QueueExchanged exchanged)
        {
            EndStatsMutationNoChange(ackStats);
            EndStatsMutationNoChange(receiveStats);
            if (outcome is StorageFailure failure && _logger is not null) { LogQueueStorageFailure(_logger, database, failure.Detail); }
            return outcome;
        }

        var (acked, received) = exchanged;
        if (acked.AckedCount > 0)
        {
            EndStatsMutationAcked(ackStats, acked.AckedCount);
            NotifyLocal(database, receive.Queue, acked.AckedCount);
        }
        else { EndStatsMutationNoChange(ackStats); }

        if (received.Messages.Count > 0 || received.DeadLettered > 0)
        {
            EndStatsMutationReceived(receiveStats, received.Messages, received.DeadLettered);
            if (received.DeadLettered > 0) { NotifyLocal(database, receive.Queue, received.DeadLettered); }
        }
        else { EndStatsMutationNoChange(receiveStats); }

        _metrics?.RecordAckBatch(database, receive.Queue, items, acked);
        _metrics?.Record(database, receive, received);
        if (received.Messages.Count > 0 || waitMs <= 0)
        {
            return exchanged;
        }

        return await ExecuteAsync(database, receive, waitMs, cancellationToken).ConfigureAwait(false) is QueueReceived later
            ? new QueueExchanged(acked, later)
            : exchanged;
    }
}
