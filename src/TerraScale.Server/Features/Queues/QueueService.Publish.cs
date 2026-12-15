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

    private sealed class PublishGroup(SendQueueCommand first, int bytes, bool writing)
    {
        public TaskCompletionSource<QueueOutcome>? Completion;
        public List<QueueSend>? Combined;
        public int Count => Combined?.Count ?? first.Messages.Count;
        public int Bytes = bytes;
        public bool Writing = writing;
        public CausalBookmark? Bookmark;

        public Task<QueueOutcome> WaitAsync() =>
            (Completion ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

        public void Append(SendQueueCommand send, int bytes)
        {
            if (Combined is null)
            {
                Combined = new List<QueueSend>(first.Messages.Count + send.Messages.Count);
                Combined.AddRange(first.Messages);
            }
            Combined.AddRange(send.Messages);
            Bytes += bytes;
        }
    }

    private static bool CanCombine(SendQueueCommand send, out int bytes)
    {
        bytes = 0;
        if (send.Messages is not { Count: > 0 and <= QueueEndpointSupport.MaxBatchMessages }) { return false; }
        for (var i = 0; i < send.Messages.Count; i++)
        {
            var message = send.Messages[i];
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
        Task<QueueOutcome>? pending;
        PublishGroup group;
        int index;
        lock (_publishLock)
        {
            if (_tails.TryGetValue(key, out var tail) && !tail.Writing
                && tail.Count + send.Messages.Count <= SendQueueCommand.MaxCommitMessages
                && tail.Bytes + bytes <= 1024 * 1024)
            {
                group = tail;
                index = group.Count;
                group.Append(send, bytes);
                pending = group.WaitAsync();
            }
            else
            {
                pending = tail?.WaitAsync();
                index = 0;
                group = new PublishGroup(send, bytes, pending is null);
                _tails[key] = group;
            }
        }

        QueueOutcome result;
        if (index == 0)
        {
            try
            {
                if (pending is not null)
                {
                    await ((Task)pending).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    lock (_publishLock) { group.Writing = true; }
                }

                var command = group.Combined is { } messages ? new SendQueueCommand(send.Queue, messages) : send;
                result = await _engine.QueueAsync(database, command, group.Combined is null ? ct : CancellationToken.None).ConfigureAwait(false);
                if (result is QueueSent)
                {
                    if (group.Combined is not null) { group.Bookmark = _replication.CurrentCommitScope?.Resolve(database); }
                    Notify(database, send.Queue);
                }
            }
            catch (Exception ex)
            {
                Finish(key, group)?.SetException(ex);
                throw;
            }
            Finish(key, group)?.SetResult(result);
        }
        else
        {
            result = await pending!.ConfigureAwait(false);
            if (group.Bookmark is { } bookmark) { _replication.CurrentCommitScope?.Record(database, bookmark); }
        }
        if (result is QueueSent sent && sent.Messages.Count != send.Messages.Count)
        {
            var receipts = new QueueReceipt[send.Messages.Count];
            for (var i = 0; i < receipts.Length; i++) { receipts[i] = sent.Messages[index + i]; }
            return new QueueSent(receipts);
        }
        return result;
    }

    private TaskCompletionSource<QueueOutcome>? Finish((string Database, string Queue) key, PublishGroup group)
    {
        lock (_publishLock)
        {
            if (_tails.TryGetValue(key, out var tail) && ReferenceEquals(tail, group)) { _tails.Remove(key); }
            return group.Completion;
        }
    }
}
