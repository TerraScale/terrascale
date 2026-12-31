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
        Span<byte> queueBuf = stackalloc byte[96];
        var queueUtf8 = EncodeAscii(cmd.Queue, queueBuf);
        List<string> lost = [];
        var updates = RentUpdateBuffer(cmd.Messages.Count);
        try
        {
            foreach (var message in cmd.Messages)
            {
                if (string.IsNullOrEmpty(message.Id) || string.IsNullOrEmpty(message.Lease)) { return Invalid("Supply a message ID and lease."); }
                if (!TryFindActiveLease(queueUtf8, message.Id, message.Lease, null, out var seq, out var attempt, out _))
                {
                    lost.Add(message.Id);
                    continue;
                }
                var previous = Math.Max(0, attempt - 1);
                UpdateSingleJobBySeq(seq, _now, previous, null, false);
                updates.Add(new UpdateEntry(seq, message.Id, _now, previous, null, false));
            }
            if (updates.Count > 0)
            {
                BumpQueueCountsNoRet(queueUtf8, 0, 0, -updates.Count);
                MaybePruneKeys(_now, insertedKeys: false);
                mutated = true;
                if (pending is not null)
                {
                    var meta = LoadMeta(queueUtf8);
                    var payload = SerializeUpdateBatchDeltaWriter(in meta, queueUtf8, _now, updates, released: true);
                    pending.Add(new PendingOp(OpLogKinds.Queue, "ts_queues", null, string.Empty, 0, payload));
                }
            }
            return new QueueReleased(updates.Count, lost);
        }
        finally { ReturnUpdateBuffer(updates); }
    }
}
