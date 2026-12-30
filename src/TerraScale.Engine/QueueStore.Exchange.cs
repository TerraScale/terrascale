using TerraScale.Engine.Replication;

namespace TerraScale.Engine;

internal readonly partial struct QueueStore
{
    internal QueueExchangeResult Exchange(IReadOnlyList<AckQueueBatchItem> items, ReceiveQueueCommand receive, List<PendingOp>? pending, out bool mutated)
    {
        mutated = false;
        if (receive.Limit is < 1 or > MaxReceiveMessages || receive.VisibilitySeconds is < 1 or > 3600)
        {
            return Invalid("Use a limit of 1–250 and visibility of 1–3600 seconds.");
        }

        var acked = AckBatch(receive.Queue, items, pending, out var removed);
        if (acked is not AckQueueBatchOutcome settled)
        {
            return acked switch
            {
                QueueFailure failure => failure,
                StorageFailure storage => storage,
                AckQueueBatchOutcome => throw new InvalidOperationException(),
            };
        }

        var received = Receive(receive, pending, out var leased);
        mutated = removed || leased;
        return received switch
        {
            QueueReceived messages => new QueueExchanged(settled, messages),
            QueueFailure failure => failure,
            StorageFailure storage => storage,
            _ => new QueueFailure(500, "internal_error", "Unexpected queue outcome."),
        };
    }

    private QueueOutcome Release(ReleaseQueueMessagesCommand cmd, List<PendingOp>? pending, out bool mutated)
    {
        mutated = false;
        if (cmd.Messages.Count is 0 or > MaxBatchMessages) { return Invalid($"messages must contain 1 to {MaxBatchMessages} items."); }
        var released = 0;
        List<string> lost = [];
        foreach (var message in cmd.Messages)
        {
            var outcome = Settle(new SettleQueueCommand(cmd.Queue, message.Id, message.Lease, "retry", DelayMs: 0) { KeepAttempt = true }, pending, out _);
            if (outcome is QueueMutation) { released++; }
            else if (outcome is QueueFailure { Status: 409 }) { lost.Add(message.Id); }
            else { return outcome; }
        }

        mutated = released > 0;
        return new QueueReleased(released, lost);
    }
}
