using TerraScale.Engine;

namespace TerraScale.Server.Features.Queues;

public sealed partial class QueueService
{
    private async ValueTask<QueueOutcome> PublishTopicAsync(string databaseKey, PublishTopicCommand command, CancellationToken cancellationToken)
    {
        var outcome = await OwnedQueueAsync(databaseKey, command, cancellationToken).ConfigureAwait(false);
        if (outcome is not TopicPublished published)
        {
            return outcome;
        }

        Dictionary<string, (int Count, long Bytes)> added = new(StringComparer.Ordinal);
        for (var i = 0; i < published.Messages.Count; i++)
        {
            var bytes = command.Messages[i].BodyUtf8Span().Length;
            foreach (var delivery in published.Messages[i].Queues)
            {
                if (delivery.Duplicate) { continue; }
                var sum = added.GetValueOrDefault(delivery.Queue);
                added[delivery.Queue] = (sum.Count + 1, sum.Bytes + bytes);
                _metrics?.RecordTransactionEnqueue(databaseKey, delivery.Queue, bytes);
            }
        }

        foreach (var (queue, (count, _)) in added)
        {
            InvalidateStats(databaseKey, queue);
            NotifyLocal(databaseKey, queue, count);
        }

        return published;
    }
}
