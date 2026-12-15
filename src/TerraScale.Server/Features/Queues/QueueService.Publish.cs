using System.Runtime.InteropServices;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Replication;
using TerraScale.Server.Features.Replication;

namespace TerraScale.Server.Features.Queues;

public sealed partial class QueueService
{
    private readonly ReplicationCoordinator _replication;
    private readonly Lock _publishLock = new();
    private readonly Dictionary<(string Database, string Queue), PublishGroup> _tails = [];

    private sealed class PublishGroup
    {
        public readonly TaskCompletionSource<QueueOutcome> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly List<QueueSend> Messages = [];
        public int Bytes;
        public bool Writing;
        public CausalBookmark? Bookmark;
    }

    private static bool CanCombine(SendQueueCommand send, out int bytes)
    {
        bytes = 0;
        if (send.Messages is not { Count: > 0 and <= QueueEndpointSupport.MaxBatchMessages }) { return false; }
        foreach (var message in send.Messages)
        {
            if (message is not { Group: null, DeduplicationId: null, DelayMs: null, DeliverAt: null }
                || message.Body.ValueKind == JsonValueKind.Undefined) { return false; }
            bytes += JsonMarshal.GetRawUtf8Value(message.Body).Length;
            if (bytes > 256 * 1024) { return false; }
        }
        return true;
    }

    private async ValueTask<QueueOutcome> PublishAsync(string database, SendQueueCommand send, int bytes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var key = (database, send.Queue);
        Task<QueueOutcome>? previous = null;
        PublishGroup group;
        int index;
        lock (_publishLock)
        {
            if (_tails.TryGetValue(key, out var tail) && !tail.Writing
                && tail.Messages.Count + send.Messages.Count <= SendQueueCommand.MaxCommitMessages
                && tail.Bytes + bytes <= 1024 * 1024)
            {
                group = tail;
            }
            else
            {
                previous = tail?.Completion.Task;
                group = new PublishGroup { Writing = previous is null };
                _tails[key] = group;
            }

            index = group.Messages.Count;
            group.Messages.AddRange(send.Messages);
            group.Bytes += bytes;
        }

        if (index == 0)
        {
            try
            {
                if (previous is not null)
                {
                    await ((Task)previous).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    lock (_publishLock) { group.Writing = true; }
                }

                var combined = group.Messages.Count == send.Messages.Count ? send : new SendQueueCommand(send.Queue, group.Messages);
                var outcome = await _engine.QueueAsync(database, combined, ReferenceEquals(combined, send) ? ct : CancellationToken.None).ConfigureAwait(false);
                if (outcome is QueueSent)
                {
                    group.Bookmark = _replication.CurrentCommitScope?.Resolve(database);
                    Notify(database, send.Queue);
                }
                group.Completion.SetResult(outcome);
            }
            catch (Exception ex)
            {
                group.Completion.SetException(ex);
            }
            finally
            {
                lock (_publishLock)
                {
                    if (_tails.TryGetValue(key, out var tail) && ReferenceEquals(tail, group)) { _tails.Remove(key); }
                }
            }
        }

        var result = await group.Completion.Task.ConfigureAwait(false);
        if (index > 0 && group.Bookmark is { } bookmark)
        {
            _replication.CurrentCommitScope?.Record(database, bookmark);
        }
        if (result is QueueSent sent && sent.Messages.Count != send.Messages.Count)
        {
            var receipts = new QueueReceipt[send.Messages.Count];
            for (var i = 0; i < receipts.Length; i++) { receipts[i] = sent.Messages[index + i]; }
            return new QueueSent(receipts);
        }
        return result;
    }
}
