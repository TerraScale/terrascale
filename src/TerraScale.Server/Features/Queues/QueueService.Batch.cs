using TerraScale.Engine;
using TerraScale.Engine.Replication;

namespace TerraScale.Server.Features.Queues;

public sealed partial class QueueService
{
    private const int MaxGroupBatchItems = 250;

    private readonly Lock _receiveLock = new();
    private readonly Dictionary<(string Database, string Queue), ReceiveGroup> _receiveTails = [];
    private readonly Lock _ackLock = new();
    private readonly Dictionary<(string Database, string Queue), AckGroup> _ackTails = [];

    private sealed class ReceiveGroup(ReceiveQueueBatchItem first, bool writing)
    {
        public TaskCompletionSource<QueueReceiveBatchResult>? Completion;
        public List<ReceiveQueueBatchItem>? Combined;
        public int Count => Combined?.Count ?? 1;
        public int TotalLimit = first.Limit;
        public bool Writing = writing;
        public CausalBookmark? Bookmark;

        public Task<QueueReceiveBatchResult> WaitAsync() =>
            (Completion ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

        public void Append(ReceiveQueueBatchItem item)
        {
            if (Combined is null)
            {
                Combined = new List<ReceiveQueueBatchItem>(8) { first };
            }
            Combined.Add(item);
            TotalLimit += item.Limit;
        }
    }

    private sealed class AckGroup
    {
        public TaskCompletionSource<QueueAckBatchResult>? Completion;
        public List<AckQueueBatchItem>? Combined;
        public readonly AckQueueBatchItem First;
        public int Count => Combined?.Count ?? 1;
        public bool Writing;
        public CausalBookmark? Bookmark;

        public AckGroup(AckQueueBatchItem first, bool writing)
        {
            First = first;
            Writing = writing;
        }

        public AckGroup(IReadOnlyList<AckQueueBatchItem> items, bool writing)
        {
            First = items[0];
            Writing = writing;
            if (items.Count > 1)
            {
                Combined = new List<AckQueueBatchItem>(items.Count);
                for (var i = 0; i < items.Count; i++) { Combined.Add(items[i]); }
            }
        }

        public Task<QueueAckBatchResult> WaitAsync() =>
            (Completion ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

        public void Append(AckQueueBatchItem item)
        {
            if (Combined is null)
            {
                Combined = new List<AckQueueBatchItem>(8) { First };
            }
            Combined.Add(item);
        }

        public void AppendRange(IReadOnlyList<AckQueueBatchItem> items)
        {
            if (Combined is null)
            {
                Combined = new List<AckQueueBatchItem>(Math.Max(8, 1 + items.Count)) { First };
            }
            for (var i = 0; i < items.Count; i++) { Combined.Add(items[i]); }
        }
    }

    private async ValueTask<QueueOutcome> ReceiveGroupedAsync(string database, ReceiveQueueCommand command, CancellationToken ct)
    {
        if (command.Limit is < 1 or > QueueEndpointSupport.MaxBatchMessages || command.VisibilitySeconds is < 1 or > 3600)
        {
            return new QueueFailure(400, "validation_error", "Use a limit of 1–250 and visibility of 1–3600 seconds.");
        }

        ct.ThrowIfCancellationRequested();
        var item = new ReceiveQueueBatchItem(command.Limit, command.VisibilitySeconds, command.RawBodyOnly);
        var key = (database, command.Queue);
        Task<QueueReceiveBatchResult>? pending;
        ReceiveGroup group;
        int index;
        lock (_receiveLock)
        {
            if (_receiveTails.TryGetValue(key, out var tail) && !tail.Writing
                && tail.Count < MaxGroupBatchItems
                && tail.TotalLimit + command.Limit <= MaxGroupBatchItems)
            {
                group = tail;
                index = group.Count;
                group.Append(item);
                pending = group.WaitAsync();
            }
            else
            {
                pending = tail?.WaitAsync();
                index = 0;
                group = new ReceiveGroup(item, pending is null);
                _receiveTails[key] = group;
            }
        }

        QueueReceiveBatchResult batchResult;
        if (index == 0)
        {
            try
            {
                if (pending is not null)
                {
                    await ((Task)pending).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    lock (_receiveLock) { group.Writing = true; }
                }

                if (group.Combined is null)
                {
                    var statsToken = BeginStatsMutation(database, command.Queue);
                    var statsDone = false;
                    QueueOutcome singleOutcome;
                    try
                    {
                        singleOutcome = await OwnedQueueAsync(database, command, ct).ConfigureAwait(false);
                        if (singleOutcome is QueueReceived singleReceived && (singleReceived.Messages.Count > 0 || singleReceived.DeadLettered > 0))
                        {
                            try
                            {
                                EndStatsMutationReceived(statsToken, singleReceived.Messages, singleReceived.DeadLettered);
                                statsDone = true;
                                if (singleReceived.DeadLettered > 0)
                                {
                                    NotifyLocal(database, command.Queue, singleReceived.DeadLettered);
                                }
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
                    FinishReceive(key, group)?.SetResult(singleOutcome switch
                    {
                        QueueReceived r => new ReceiveQueueBatchOutcome([r], r.NextDueAt, r.DeadLettered),
                        QueueFailure f => f,
                        StorageFailure s => s,
                        _ => new QueueFailure(500, "internal_error", "Unexpected queue outcome."),
                    });
                    return singleOutcome;
                }

                var batchStatsToken = BeginStatsMutation(database, command.Queue);
                var batchStatsDone = false;
                try
                {
                    batchResult = await OwnedReceiveBatchAsync(database, command.Queue, group.Combined, CancellationToken.None).ConfigureAwait(false);
                    if (batchResult is ReceiveQueueBatchOutcome okBatch)
                    {
                        try
                        {
                            group.Bookmark = _replication.CurrentCommitScope?.Resolve(database);
                            var deliveredCount = 0;
                            var anyAttemptGt1 = false;
                            var minExpiresMs = long.MaxValue;
                            var anyDead = okBatch.DeadLettered > 0;
                            for (var i = 0; i < okBatch.Results.Length; i++)
                            {
                                var msgs = okBatch.Results[i].Messages;
                                if (msgs.Count == 0) { continue; }
                                deliveredCount += msgs.Count;
                                if (!anyAttemptGt1)
                                {
                                    for (var j = 0; j < msgs.Count; j++)
                                    {
                                        if (msgs[j].Attempt > 1) { anyAttemptGt1 = true; break; }
                                        var expMs = msgs[j].ExpiresAt.ToUnixTimeMilliseconds();
                                        if (expMs < minExpiresMs) { minExpiresMs = expMs; }
                                    }
                                }
                            }
                            if (deliveredCount > 0 || anyDead)
                            {
                                EndStatsMutationReceivedSummary(batchStatsToken, deliveredCount, anyAttemptGt1, minExpiresMs, okBatch.DeadLettered);
                                batchStatsDone = true;
                            }
                            if (anyDead)
                            {
                                NotifyLocal(database, command.Queue, okBatch.DeadLettered);
                            }
                        }
                        catch (Exception ex) when (ex is not OutOfMemoryException)
                        {
                            if (_logger is not null) { LogQueueStorageFailure(_logger, database, ex.Message); }
                            if (!batchStatsDone) { EndStatsMutationInvalidate(batchStatsToken); batchStatsDone = true; }
                        }
                    }
                }
                catch
                {
                    EndStatsMutationInvalidate(batchStatsToken);
                    batchStatsDone = true;
                    throw;
                }
                finally
                {
                    if (!batchStatsDone) { EndStatsMutationNoChange(batchStatsToken); }
                }
            }
            catch (Exception ex)
            {
                FinishReceive(key, group)?.SetException(ex);
                throw;
            }
            FinishReceive(key, group)?.SetResult(batchResult);
        }
        else
        {
            batchResult = await pending!.ConfigureAwait(false);
            if (group.Bookmark is { } bookmark) { _replication.CurrentCommitScope?.Record(database, bookmark); }
        }

        return UnwrapReceive(batchResult, index);
    }

    private static QueueOutcome UnwrapReceive(QueueReceiveBatchResult result, int index) => result switch
    {
        ReceiveQueueBatchOutcome ok => ok.Results[index],
        QueueFailure f => f,
        StorageFailure s => s,
    };

    private TaskCompletionSource<QueueReceiveBatchResult>? FinishReceive((string Database, string Queue) key, ReceiveGroup group)
    {
        lock (_receiveLock)
        {
            if (_receiveTails.TryGetValue(key, out var tail) && ReferenceEquals(tail, group)) { _receiveTails.Remove(key); }
            return group.Completion;
        }
    }

    private async ValueTask<QueueOutcome> AckGroupedAsync(string database, SettleQueueCommand command, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(command.Id) || string.IsNullOrEmpty(command.Lease))
        {
            return new QueueFailure(400, "validation_error", "Supply a message ID and lease, a nonnegative retry delay and visibility of 1–3600 seconds.");
        }

        ct.ThrowIfCancellationRequested();
        var item = new AckQueueBatchItem(command.Id, command.Lease);
        var key = (database, command.Queue);
        Task<QueueAckBatchResult>? pending;
        AckGroup group;
        int index;
        lock (_ackLock)
        {
            if (_ackTails.TryGetValue(key, out var tail) && !tail.Writing && tail.Count < MaxGroupBatchItems)
            {
                group = tail;
                index = group.Count;
                group.Append(item);
                pending = group.WaitAsync();
            }
            else
            {
                pending = tail?.WaitAsync();
                index = 0;
                group = new AckGroup(item, pending is null);
                _ackTails[key] = group;
            }
        }

        QueueAckBatchResult batchResult;
        if (index == 0)
        {
            try
            {
                if (pending is not null)
                {
                    await ((Task)pending).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    lock (_ackLock) { group.Writing = true; }
                }

                if (group.Combined is null)
                {
                    var statsToken = BeginStatsMutation(database, command.Queue);
                    var statsDone = false;
                    QueueOutcome singleOutcome;
                    try
                    {
                        singleOutcome = await OwnedQueueAsync(database, command, ct).ConfigureAwait(false);
                        if (singleOutcome is QueueMutation)
                        {
                            try
                            {
                                EndStatsMutationAcked(statsToken, 1);
                                statsDone = true;
                                NotifyLocal(database, command.Queue, 1);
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
                    FinishAck(key, group)?.SetResult(singleOutcome switch
                    {
                        QueueMutation m => new AckQueueBatchOutcome([m], 1),
                        QueueFailure f => new AckQueueBatchOutcome([f], 0),
                        StorageFailure s => s,
                        _ => new QueueFailure(500, "internal_error", "Unexpected queue outcome."),
                    });
                    return singleOutcome;
                }

                var batchStatsToken = BeginStatsMutation(database, command.Queue);
                var batchStatsDone = false;
                try
                {
                    batchResult = await OwnedAckBatchAsync(database, command.Queue, group.Combined, CancellationToken.None).ConfigureAwait(false);
                    if (batchResult is AckQueueBatchOutcome okBatch && okBatch.AckedCount > 0)
                    {
                        try
                        {
                            group.Bookmark = _replication.CurrentCommitScope?.Resolve(database);
                            EndStatsMutationAcked(batchStatsToken, okBatch.AckedCount);
                            batchStatsDone = true;
                            NotifyLocal(database, command.Queue, okBatch.AckedCount);
                        }
                        catch (Exception ex) when (ex is not OutOfMemoryException)
                        {
                            if (_logger is not null) { LogQueueStorageFailure(_logger, database, ex.Message); }
                            if (!batchStatsDone) { EndStatsMutationInvalidate(batchStatsToken); batchStatsDone = true; }
                        }
                    }
                }
                catch
                {
                    EndStatsMutationInvalidate(batchStatsToken);
                    batchStatsDone = true;
                    throw;
                }
                finally
                {
                    if (!batchStatsDone) { EndStatsMutationNoChange(batchStatsToken); }
                }
            }
            catch (Exception ex)
            {
                FinishAck(key, group)?.SetException(ex);
                throw;
            }
            FinishAck(key, group)?.SetResult(batchResult);
        }
        else
        {
            batchResult = await pending!.ConfigureAwait(false);
            if (group.Bookmark is { } bookmark) { _replication.CurrentCommitScope?.Record(database, bookmark); }
        }

        return UnwrapAck(batchResult, index);
    }

    internal ValueTask<QueueAckBatchResult> AckBatchGroupedAsync(
        string database,
        string queue,
        IReadOnlyList<AckQueueBatchItem> items,
        CancellationToken ct)
    {
        if (items.Count == 0 || items.Count > MaxGroupBatchItems)
        {
            return ValueTask.FromResult<QueueAckBatchResult>(new QueueFailure(400, "validation_error", $"messages must contain 1 to {MaxGroupBatchItems} items."));
        }
        for (var i = 0; i < items.Count; i++)
        {
            if (string.IsNullOrEmpty(items[i].Id) || string.IsNullOrEmpty(items[i].Lease))
            {
                return ValueTask.FromResult<QueueAckBatchResult>(new QueueFailure(400, "validation_error", $"messages[{i}]: id and lease are required."));
            }
        }
        return RunAckBatchSliceAsync(database, queue, items, ct);
    }

    private async ValueTask<QueueAckBatchResult> RunAckBatchSliceAsync(
        string database,
        string queue,
        IReadOnlyList<AckQueueBatchItem> items,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var key = (database, queue);
        Task<QueueAckBatchResult>? pending;
        AckGroup group;
        int index;
        lock (_ackLock)
        {
            if (_ackTails.TryGetValue(key, out var tail) && !tail.Writing && tail.Count + items.Count <= MaxGroupBatchItems)
            {
                group = tail;
                index = group.Count;
                group.AppendRange(items);
                pending = group.WaitAsync();
            }
            else
            {
                pending = tail?.WaitAsync();
                index = 0;
                group = new AckGroup(items, pending is null);
                _ackTails[key] = group;
            }
        }

        QueueAckBatchResult batchResult;
        if (index == 0)
        {
            try
            {
                if (pending is not null)
                {
                    await ((Task)pending).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    lock (_ackLock) { group.Writing = true; }
                }

                var target = group.Combined is { } combined ? combined : items;
                var statsToken = BeginStatsMutation(database, queue);
                var statsDone = false;
                try
                {
                    batchResult = await OwnedAckBatchAsync(database, queue, target, group.Combined is null ? ct : CancellationToken.None).ConfigureAwait(false);
                    if (batchResult is AckQueueBatchOutcome okBatch && okBatch.AckedCount > 0)
                    {
                        try
                        {
                            group.Bookmark = _replication.CurrentCommitScope?.Resolve(database);
                            EndStatsMutationAcked(statsToken, okBatch.AckedCount);
                            statsDone = true;
                            NotifyLocal(database, queue, okBatch.AckedCount);
                        }
                        catch (Exception ex) when (ex is not OutOfMemoryException)
                        {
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
                FinishAck(key, group)?.SetException(ex);
                throw;
            }
            FinishAck(key, group)?.SetResult(batchResult);
        }
        else
        {
            batchResult = await pending!.ConfigureAwait(false);
            if (group.Bookmark is { } bookmark) { _replication.CurrentCommitScope?.Record(database, bookmark); }
        }

        var sliced = SliceAckBatch(batchResult, index, items.Count);
        if (sliced is StorageFailure failure && _logger is not null)
        {
            LogQueueStorageFailure(_logger, database, failure.Detail);
        }
        if (sliced is AckQueueBatchOutcome callerOk)
        {
            _metrics?.RecordAckBatch(database, queue, items, callerOk);
        }
        return sliced;
    }

    private static QueueAckBatchResult SliceAckBatch(QueueAckBatchResult result, int index, int count) => result switch
    {
        AckQueueBatchOutcome ok => SliceAckOk(ok, index, count),
        QueueFailure f => f,
        StorageFailure s => s,
    };

    private static AckQueueBatchOutcome SliceAckOk(AckQueueBatchOutcome ok, int index, int count)
    {
        if (index == 0 && ok.Results.Length == count) { return ok; }
        var slice = new QueueOutcome[count];
        var acked = 0;
        for (var i = 0; i < count; i++)
        {
            var item = ok.Results[index + i];
            slice[i] = item;
            if (item is QueueMutation) { acked++; }
        }
        return new AckQueueBatchOutcome(slice, acked);
    }

    private static QueueOutcome UnwrapAck(QueueAckBatchResult result, int index) => result switch
    {
        AckQueueBatchOutcome ok => ok.Results[index],
        QueueFailure f => f,
        StorageFailure s => s,
    };

    private TaskCompletionSource<QueueAckBatchResult>? FinishAck((string Database, string Queue) key, AckGroup group)
    {
        lock (_ackLock)
        {
            if (_ackTails.TryGetValue(key, out var tail) && ReferenceEquals(tail, group)) { _ackTails.Remove(key); }
            return group.Completion;
        }
    }
}
