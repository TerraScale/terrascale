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

    private sealed class PublishGroup(SendQueueCommand first, int bytes, bool allSimple, bool writing)
    {
        public TaskCompletionSource<QueueOutcome>? Completion;
        public List<QueueSend>? Combined;
        public int Count => Combined?.Count ?? first.Messages.Count;
        public int Bytes = bytes;
        public bool AllSimple = allSimple;
        public bool Writing = writing;
        public CausalBookmark? Bookmark;

        public Task<QueueOutcome> WaitAsync() =>
            (Completion ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

        public void Append(SendQueueCommand send, int bytes, bool simple)
        {
            if (Combined is null)
            {
                Combined = new List<QueueSend>(first.Messages.Count + send.Messages.Count);
                Combined.AddRange(first.Messages);
            }
            Combined.AddRange(send.Messages);
            Bytes += bytes;
            if (!simple) { AllSimple = false; }
        }
    }

    private static bool CanCombine(SendQueueCommand send, out int bytes, out bool allSimple)
    {
        bytes = 0;
        allSimple = true;
        if (send.Messages is not { Count: > 0 and <= QueueEndpointSupport.MaxBatchMessages }) { return false; }
        for (var i = 0; i < send.Messages.Count; i++)
        {
            var message = send.Messages[i];
            if (message is null || !message.HasBody || message.DeliverAt.HasValue) { return false; }
            if (message.DelayMs is < 0 or > 7 * 86_400_000
                || message.Group is { Length: 0 or > 128 }
                || message.DeduplicationId is { Length: 0 or > 128 })
            {
                return false;
            }
            if (message.Priority is < 0 or > QueueSend.MaxPriority || message.OnDuplicate is not null) { return false; }
            if (message.HasExtras || message.Tenant is not null || message.Group is not null || message.DeduplicationId is not null || message.DelayMs is > 0)
            {
                allSimple = false;
            }
            var msgBytes = message.BodyUtf8Span().Length;
            if (msgBytes > 256 * 1024) { return false; }
            bytes += msgBytes;
            if (bytes > 1024 * 1024) { return false; }
        }
        return true;
    }

    private async ValueTask<QueueOutcome> PublishAsync(string database, SendQueueCommand send, int bytes, bool allSimple, CancellationToken ct)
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
                group.Append(send, bytes, allSimple);
                pending = group.WaitAsync();
            }
            else
            {
                pending = tail?.WaitAsync();
                index = 0;
                group = new PublishGroup(send, bytes, allSimple, pending is null);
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
                var statsToken = BeginStatsMutation(database, send.Queue);
                var statsDone = false;
                try
                {
                    result = await OwnedQueueAsync(database, command, group.Combined is null ? ct : CancellationToken.None).ConfigureAwait(false);
                    if (result is QueueSent published)
                    {
                        var added = 0;
                        for (var i = 0; i < published.Messages.Count; i++)
                        {
                            if (!published.Messages[i].Duplicate) { added++; }
                        }
                        try
                        {
                            if (group.Combined is not null) { group.Bookmark = _replication.CurrentCommitScope?.Resolve(database); }
                            EndStatsMutationSent(statsToken, added, immediateOnly: group.AllSimple, minDueMs: _time.GetUtcNow().ToUnixTimeMilliseconds());
                            statsDone = true;
                            if (added > 0) { NotifyLocal(database, send.Queue, added); }
                        }
                        catch (Exception ex) when (ex is not OutOfMemoryException)
                        {
                            if (_logger is not null) { LogQueueStorageFailure(_logger, database, ex.Message); }
                            if (!statsDone) { EndStatsMutationInvalidate(statsToken); statsDone = true; }
                        }
                    }
                }
                catch
                {
                    EndStatsMutationInvalidate(statsToken);
                    statsDone = true;
                    throw;
                }
                finally
                {
                    if (!statsDone) { EndStatsMutationNoChange(statsToken); }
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
