using System.Collections.Concurrent;
using TerraScale.Engine;
using TerraScale.Server.Features.Replication;

namespace TerraScale.Server.Features.Queues;

public sealed partial class QueueService : IDisposable
{
    public const int MaxWaitMs = 30_000;
    public const int MaxWaitingReceivers = 10_000;
    private const int MaxCachedQueues = 4_096;

    private static readonly TimeSpan DueSlack = TimeSpan.FromMilliseconds(5);
    private static readonly TimeSpan PastDueRecheck = TimeSpan.FromSeconds(1);

    private readonly DocumentEngine _engine;
    private readonly TimeProvider _time;
    private readonly QueueMetricsRecorder? _metrics;
    private readonly QueueAuthority? _authority;
    private readonly ILogger<QueueService>? _logger;
    private readonly ConcurrentDictionary<(string DatabaseKey, string Queue), QueueSignal> _signals = new();
    private readonly ConcurrentDictionary<(string DatabaseKey, string Queue), long> _lastReceivedAt = new();
    private readonly IDisposable _deleted;
    private readonly IDisposable _restored;
    private readonly CancellationTokenRegistration _stopping;
    private int _totalWaiters;
    private volatile bool _stopped;

    public QueueService(
        DocumentEngine engine,
        TimeProvider time,
        IHostApplicationLifetime lifetime,
        ReplicationCoordinator replication,
        QueueMetricsRecorder? metrics = null,
        QueueAuthority? authority = null,
        ILogger<QueueService>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(lifetime);
        _engine = engine;
        _replication = replication;
        _time = time;
        _metrics = metrics;
        _authority = authority;
        _logger = logger;
        _deleted = engine.AddDatabaseDeletedListener(deleted =>
        {
            _metrics?.RemoveDatabase(deleted.DatabaseKey);
            NotifyDatabase(deleted.DatabaseKey, deleted: true);
        });
        _restored = engine.AddDatabaseRestoredListener(restored =>
        {
            _metrics?.RemoveDatabase(restored.DatabaseKey);
            NotifyDatabase(restored.DatabaseKey);
        });
        if (authority is not null) { authority.OwnerLost += WakeAfterLoss; }
        _stopping = lifetime.ApplicationStopping.Register(static state => ((QueueService)state!).Stop(), this);
    }

    public async ValueTask<QueueOutcome> ExecuteAsync(string databaseKey, QueueCommand command, int waitMs, CancellationToken cancellationToken)
    {
        var outcome = await ExecuteCoreAsync(databaseKey, command, waitMs, cancellationToken).ConfigureAwait(false);
        if (outcome is StorageFailure failure && _logger is not null)
        {
            switch (failure.Kind)
            {
                case StorageFault:
                    LogQueueStorageFailure(_logger, databaseKey, failure.Detail);
                    break;
                case StorageContended:
                    LogQueueStorageContended(_logger, databaseKey, failure.Detail);
                    break;
                case StorageTimedOut or StorageWriteTimedOut or StorageTransactionTimedOut:
                    LogQueueStorageTimedOut(_logger, databaseKey, failure.Detail);
                    break;
                case StorageNodeRetiring or StorageStrongUnavailable or StorageStrongUndecided:
                    LogQueueStorageUnavailable(_logger, databaseKey, failure.Detail);
                    break;
            }
        }
        _metrics?.Record(databaseKey, command, outcome);
        return outcome;
    }

    [LoggerMessage(EventId = 7490, Level = LogLevel.Error, Message = "Queue storage failure on database {DatabaseKey}: {Detail}")]
    private static partial void LogQueueStorageFailure(ILogger logger, string databaseKey, string detail);

    [LoggerMessage(EventId = 7491, Level = LogLevel.Debug, Message = "Queue storage contended on database {DatabaseKey}: {Detail}")]
    private static partial void LogQueueStorageContended(ILogger logger, string databaseKey, string detail);

    [LoggerMessage(EventId = 7492, Level = LogLevel.Warning, Message = "Queue storage timed out on database {DatabaseKey}: {Detail}")]
    private static partial void LogQueueStorageTimedOut(ILogger logger, string databaseKey, string detail);

    [LoggerMessage(EventId = 7493, Level = LogLevel.Warning, Message = "Queue storage unavailable on database {DatabaseKey}: {Detail}")]
    private static partial void LogQueueStorageUnavailable(ILogger logger, string databaseKey, string detail);

    private async ValueTask<QueueOutcome> ExecuteCoreAsync(string databaseKey, QueueCommand command, int waitMs, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(databaseKey);

        if (command is ListQueues listCommand)
        {
            return await ListQueuesCachedAsync(databaseKey, listCommand, cancellationToken).ConfigureAwait(false);
        }

        if (command is GetQueueCommand { DeadReasons: false } getCommand)
        {
            return await GetQueueStatsCachedAsync(databaseKey, getCommand.Queue, cancellationToken).ConfigureAwait(false);
        }

        if (command is DeleteQueueCommand deleteCommand)
        {
            return await DeleteChunkedAsync(databaseKey, deleteCommand, cancellationToken).ConfigureAwait(false);
        }

        if (command is ReplayQueueCommand { All: true } replayAll)
        {
            return await ReplayAllChunkedAsync(databaseKey, replayAll, cancellationToken).ConfigureAwait(false);
        }

        if (command is PurgeQueueCommand purgeCommand)
        {
            return await PurgeChunkedAsync(databaseKey, purgeCommand, cancellationToken).ConfigureAwait(false);
        }

        if (command is ReceiveQueueCommand { WaitOnly: false, Tenant: null } receive)
        {
            return waitMs > 0 && !_stopped
                ? await ReceiveAsync(databaseKey, receive, Math.Min(waitMs, MaxWaitMs), cancellationToken).ConfigureAwait(false)
                : await ReceiveGroupedAsync(databaseKey, receive, cancellationToken).ConfigureAwait(false);
        }

        if (command is PublishTopicCommand publish)
        {
            return await PublishTopicAsync(databaseKey, publish, cancellationToken).ConfigureAwait(false);
        }

        if (command is SettleQueueCommand { Action: "ack", Tenant: null } ack)
        {
            return await AckGroupedAsync(databaseKey, ack, cancellationToken).ConfigureAwait(false);
        }

        if (command is SendQueueCommand send && CanCombine(send, out var bytes, out var allSimple))
        {
            return await PublishAsync(databaseKey, send, bytes, allSimple, cancellationToken).ConfigureAwait(false);
        }

        var statsQueue = MutationQueue(command);
        var statsToken = statsQueue is not null ? BeginStatsMutation(databaseKey, statsQueue) : default;
        var statsDone = false;
        QueueOutcome outcome;
        try
        {
            outcome = await OwnedQueueAsync(databaseKey, command, cancellationToken).ConfigureAwait(false);
            if (command is ReceiveQueueCommand { Tenant: not null } scoped && outcome is QueueReceived received &&
                (received.Messages.Count > 0 || received.DeadLettered > 0))
            {
                EndStatsMutationReceived(statsToken, received.Messages, received.DeadLettered);
                statsDone = true;
                if (received.DeadLettered > 0) { NotifyLocal(databaseKey, scoped.Queue, received.DeadLettered); }
                return outcome;
            }

            if (command is ConfigureQueueCommand or SubscribeQueueCommand && outcome is QueueStats configuredStats)
            {
                if (statsQueue is not null) { EndStatsMutationInvalidate(statsToken); statsDone = true; }
                NotifyLocal(databaseKey, configuredStats.Name);
                return EnrichStats(databaseKey, configuredStats);
            }

            if (Wakes(command, outcome) is { } queue)
            {
                if (statsQueue is not null) { EndStatsMutationInvalidate(statsToken); statsDone = true; }
                NotifyLocal(databaseKey, queue, WakeCount(command, outcome));
            }
            return outcome;
        }
        catch
        {
            if (statsQueue is not null) { EndStatsMutationInvalidate(statsToken); statsDone = true; }
            throw;
        }
        finally
        {
            if (statsQueue is not null && !statsDone) { EndStatsMutationNoChange(statsToken); }
        }
    }

    private QueueStats EnrichStats(string databaseKey, QueueStats stats) =>
        _lastReceivedAt.TryGetValue((databaseKey, stats.Name), out var ms)
            ? stats with { LastReceivedAt = DateTimeOffset.FromUnixTimeMilliseconds(ms) }
            : stats;

    private async ValueTask<QueueOutcome> DeleteChunkedAsync(string databaseKey, DeleteQueueCommand command, CancellationToken cancellationToken)
    {
        long totalDeleted = 0;
        while (true)
        {
            var statsToken = BeginStatsMutation(databaseKey, command.Queue);
            var statsDone = false;
            QueueOutcome outcome;
            try
            {
                outcome = await OwnedQueueAsync(databaseKey, command, cancellationToken).ConfigureAwait(false);
                if (outcome is not QueueDeleted deleted)
                {
                    return outcome;
                }
                totalDeleted += deleted.DeletedMessages;
                if (deleted.DeletedMessages > 0 || deleted.Done)
                {
                    EndStatsMutationInvalidate(statsToken);
                    statsDone = true;
                }
                if (deleted.Done)
                {
                    InvalidateStats(databaseKey, command.Queue);
                    _lastReceivedAt.TryRemove((databaseKey, command.Queue), out _);
                    _statsCache.TryRemove((databaseKey, command.Queue), out _);
                    NotifyLocal(databaseKey, command.Queue, int.MaxValue, deleted: true);
                    return new QueueDeleted(deleted.Name, totalDeleted, Done: true);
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
    }

    private async ValueTask<QueueOutcome> ReplayAllChunkedAsync(string databaseKey, ReplayQueueCommand command, CancellationToken cancellationToken)
    {
        long totalReplayed = 0;
        long? maxSeq = command.MaxSeq;
        while (true)
        {
            var step = command with { MaxSeq = maxSeq };
            var statsToken = BeginStatsMutation(databaseKey, command.Queue);
            var statsDone = false;
            try
            {
                var outcome = await OwnedQueueAsync(databaseKey, step, cancellationToken).ConfigureAwait(false);
                if (outcome is not QueueReplayed replayed)
                {
                    return outcome;
                }
                totalReplayed += replayed.Replayed;
                maxSeq ??= replayed.MaxSeq;
                if (replayed.Replayed > 0)
                {
                    EndStatsMutationInvalidate(statsToken);
                    statsDone = true;
                }
                if (replayed.Done)
                {
                    if (totalReplayed > 0)
                    {
                        NotifyLocal(databaseKey, command.Queue);
                    }
                    return new QueueReplayed(totalReplayed, [], Done: true, MaxSeq: maxSeq ?? 0);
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
    }

    private const int PurgeStep = 250;

    private async ValueTask<QueueOutcome> PurgeChunkedAsync(string databaseKey, PurgeQueueCommand command, CancellationToken cancellationToken)
    {
        long totalPurged = 0;
        long? maxSeq = command.MaxSeq;
        while (true)
        {
            var step = command with { MaxSeq = maxSeq, Limit = (int)Math.Min(PurgeStep, command.Limit - totalPurged) };
            var statsToken = BeginStatsMutation(databaseKey, command.Queue);
            var statsDone = false;
            try
            {
                var outcome = await OwnedQueueAsync(databaseKey, step, cancellationToken).ConfigureAwait(false);
                if (outcome is not QueuePurged purged)
                {
                    return outcome;
                }
                totalPurged += purged.Purged;
                maxSeq ??= purged.MaxSeq;
                if (purged.Purged > 0)
                {
                    EndStatsMutationInvalidate(statsToken);
                    statsDone = true;
                }
                if (purged.Done || totalPurged >= command.Limit)
                {
                    if (totalPurged > 0)
                    {
                        NotifyLocal(databaseKey, command.Queue);
                    }
                    return new QueuePurged(totalPurged, purged.Done, maxSeq ?? 0);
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
    }

    private void RecordLastReceivedAt(string databaseKey, string queue, long nowMs)
    {
        var key = (databaseKey, queue);
        if (!_lastReceivedAt.ContainsKey(key) && _lastReceivedAt.Count >= MaxCachedQueues)
        {
            var removed = 0;
            foreach (var existing in _lastReceivedAt.Keys)
            {
                if (_lastReceivedAt.TryRemove(existing, out _) && ++removed >= 64) { break; }
            }
        }
        _lastReceivedAt[key] = nowMs;
    }

    public async ValueTask<bool> WaitForDueAsync(string databaseKey, string queue, int waitMs, CancellationToken cancellationToken)
    {
        if (_stopped)
        {
            await Task.Delay(PastDueRecheck, _time, cancellationToken).ConfigureAwait(false);
            return false;
        }

        var waiting = Interlocked.Increment(ref _totalWaiters);
        if (waiting > MaxWaitingReceivers)
        {
            Interlocked.Decrement(ref _totalWaiters);
            await Task.Delay(PastDueRecheck, _time, cancellationToken).ConfigureAwait(false);
            return false;
        }

        var key = (databaseKey, queue);
        var signal = Acquire(key);
        try
        {
            var generation = signal.Generation;
            var outcome = await OwnedQueueAsync(databaseKey, new ReceiveQueueCommand(queue) { WaitOnly = true }, cancellationToken).ConfigureAwait(false);
            if (outcome is not QueueReceived probe)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), _time, cancellationToken).ConfigureAwait(false);
                return false;
            }

            if (probe.NextDueAt is { } due)
            {
                var untilDue = due - _time.GetUtcNow();
                if (untilDue <= TimeSpan.Zero)
                {
                    return true;
                }

                var maxWait = TimeSpan.FromMilliseconds(Math.Clamp(waitMs, 50, MaxWaitMs));
                var target = untilDue + DueSlack;
                _ = await signal.WaitAsync(generation, target < maxWait ? target : maxWait, _time, cancellationToken).ConfigureAwait(false);
                return false;
            }

            var timeout = TimeSpan.FromMilliseconds(Math.Clamp(waitMs, 50, MaxWaitMs));
            _ = await signal.WaitAsync(generation, timeout, _time, cancellationToken).ConfigureAwait(false);
            return false;
        }
        finally
        {
            Release(key, signal);
            Interlocked.Decrement(ref _totalWaiters);
        }
    }

    public void Notify(string databaseKey, string queue)
    {
        ArgumentNullException.ThrowIfNull(databaseKey);
        ArgumentNullException.ThrowIfNull(queue);
        InvalidateStats(databaseKey, queue);
        NotifyLocal(databaseKey, queue);
    }

    internal event Action<string, string>? QueueChanged;

    private void NotifyLocal(string databaseKey, string queue, int count = int.MaxValue, bool deleted = false)
    {
        if (count <= 0 && !deleted) { return; }
        QueueChanged?.Invoke(databaseKey, queue);
        if (_signals.TryGetValue((databaseKey, queue), out var signal))
        {
            signal.Wake(count, deleted);
        }
    }

    public void Dispose()
    {
        _deleted.Dispose();
        _restored.Dispose();
        if (_authority is not null) { _authority.OwnerLost -= WakeAfterLoss; }
        _stopping.Dispose();
        Stop();
    }

    private static string? MutationQueue(QueueCommand command) =>
        command switch
        {
            ReceiveQueueCommand { Tenant: not null } receive => receive.Queue,
            SendQueueCommand send => send.Queue,
            SettleQueueCommand settle => settle.Queue,
            ConfigureQueueCommand configure => configure.Queue,
            ReplayQueueCommand replay => replay.Queue,
            DeleteQueueCommand delete => delete.Queue,
            PurgeQueueCommand purge => purge.Queue,
            ListQueues or GetQueueCommand or ReceiveQueueCommand or BrowseQueueMessagesCommand or GetQueueMessageCommand or PublishTopicCommand or ListTopicsCommand => null,
            SubscribeQueueCommand subscribe => subscribe.Queue,
            CancelQueueMessageCommand cancel => cancel.Queue,
            ReleaseQueueMessagesCommand release => release.Queue,
        };

    private static string? Wakes(QueueCommand command, QueueOutcome outcome) =>
        command switch
        {
            SendQueueCommand send => outcome is QueueSent sent && HasNonDuplicate(sent.Messages) ? send.Queue : null,
            SettleQueueCommand settle => outcome is QueueMutation ? settle.Queue : null,
            ConfigureQueueCommand configure => outcome is QueueStats ? configure.Queue : null,
            ReplayQueueCommand replay => outcome is QueueReplayed { Replayed: > 0 } ? replay.Queue : null,
            ListQueues or GetQueueCommand or DeleteQueueCommand or ReceiveQueueCommand or BrowseQueueMessagesCommand or GetQueueMessageCommand or PurgeQueueCommand or PublishTopicCommand or ListTopicsCommand or SubscribeQueueCommand => null,
            CancelQueueMessageCommand cancel => outcome is QueueMutation ? cancel.Queue : null,
            ReleaseQueueMessagesCommand release => outcome is QueueReleased { Released: > 0 } ? release.Queue : null,
        };

    private static bool HasNonDuplicate(IReadOnlyList<QueueReceipt> receipts)
    {
        for (var i = 0; i < receipts.Count; i++)
        {
            if (!receipts[i].Duplicate) { return true; }
        }
        return false;
    }

    private static int CountNonDuplicate(IReadOnlyList<QueueReceipt> receipts)
    {
        var count = 0;
        for (var i = 0; i < receipts.Count; i++)
        {
            if (!receipts[i].Duplicate) { count++; }
        }
        return count;
    }

    private static int WakeCount(QueueCommand command, QueueOutcome outcome) =>
        command switch
        {
            SendQueueCommand => outcome is QueueSent sent ? CountNonDuplicate(sent.Messages) : 0,
            SettleQueueCommand => 1,
            ReleaseQueueMessagesCommand => outcome is QueueReleased freed ? freed.Released : 0,
            ReplayQueueCommand => outcome is QueueReplayed replayed ? (replayed.Replayed > int.MaxValue ? int.MaxValue : (int)replayed.Replayed) : 0,
            ConfigureQueueCommand or DeleteQueueCommand or ListQueues or GetQueueCommand or ReceiveQueueCommand or BrowseQueueMessagesCommand or GetQueueMessageCommand or PurgeQueueCommand
                or PublishTopicCommand or ListTopicsCommand or SubscribeQueueCommand or CancelQueueMessageCommand => int.MaxValue,
        };

    private async ValueTask<QueueOutcome> ReceiveAsync(string databaseKey, ReceiveQueueCommand receive, int waitMs, CancellationToken cancellationToken)
    {
        var waiting = Interlocked.Increment(ref _totalWaiters);
        if (waiting > MaxWaitingReceivers)
        {
            Interlocked.Decrement(ref _totalWaiters);
            return new QueueFailure(503, "queue_waiters_full", "Too many waiting queue receivers on this server. Retry shortly.");
        }

        var started = _time.GetTimestamp();
        var budget = TimeSpan.FromMilliseconds(waitMs);
        var key = (databaseKey, receive.Queue);
        var signal = Acquire(key);
        QueueReceived? waited = null;
        try
        {
            while (true)
            {
                var generation = signal.Generation;
                var deletedGeneration = signal.DeletedGeneration;
                var outcome = await ReceiveGroupedAsync(databaseKey, receive, cancellationToken).ConfigureAwait(false);
                if (waited is not null && outcome is QueueFailure { Code: "queue_owner_unavailable" or QueueAuthority.MovingCode }) { return waited; }
                if (outcome is not QueueReceived { Messages.Count: 0 } empty || _stopped || signal.DeletedGeneration != deletedGeneration)
                {
                    return outcome;
                }

                if (empty.DeadLettered > 0 || empty.LeasesExpired > 0)
                {
                    _metrics?.Record(databaseKey, receive, empty);
                    empty = empty with { DeadLettered = 0, LeasesExpired = 0 };
                }

                var remaining = budget - _time.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero)
                {
                    return empty;
                }

                if (empty.MoreReady)
                {
                    await Task.Yield();
                    continue;
                }

                if (empty.NextDueAt is { } due)
                {
                    var untilDue = due - _time.GetUtcNow();
                    var dueWait = untilDue > TimeSpan.Zero ? untilDue + DueSlack : PastDueRecheck;
                    remaining = dueWait < remaining ? dueWait : remaining;
                }

                var woken = await signal.WaitAsync(generation, remaining, _time, cancellationToken).ConfigureAwait(false);
                if (signal.DeletedGeneration != deletedGeneration || (!woken && empty.NextDueAt is null))
                {
                    return empty;
                }
                waited = empty;
            }
        }
        finally
        {
            Release(key, signal);
            Interlocked.Decrement(ref _totalWaiters);
        }
    }

    private QueueSignal Acquire((string DatabaseKey, string Queue) key)
    {
        while (true)
        {
            var signal = _signals.GetOrAdd(key, static _ => new QueueSignal());
            if (signal.TryEnter())
            {
                return signal;
            }
        }
    }

    private void Release((string DatabaseKey, string Queue) key, QueueSignal signal)
    {
        if (signal.Leave())
        {
            _signals.TryRemove(new KeyValuePair<(string DatabaseKey, string Queue), QueueSignal>(key, signal));
        }
    }

    private void WakeAfterLoss(string databaseKey) => NotifyDatabase(databaseKey);

    private void NotifyDatabase(string databaseKey, bool deleted = false)
    {
        foreach (var key in _lastReceivedAt.Keys)
        {
            if (string.Equals(key.DatabaseKey, databaseKey, StringComparison.Ordinal))
            {
                _lastReceivedAt.TryRemove(key, out _);
            }
        }
        InvalidateDatabaseStats(databaseKey);
        foreach (var (key, signal) in _signals)
        {
            if (string.Equals(key.DatabaseKey, databaseKey, StringComparison.Ordinal))
            {
                signal.Wake(int.MaxValue, deleted);
            }
        }
    }

    private void Stop()
    {
        _stopped = true;
        foreach (var signal in _signals.Values)
        {
            signal.Wake(int.MaxValue);
        }
    }

    private sealed class QueueSignal
    {
        private readonly Lock _gate = new();
        private readonly LinkedList<TaskCompletionSource<bool>> _queue = new();
        private long _generation;
        private long _deletedGeneration;
        private int _refs;
        private bool _retired;

        public long Generation
        {
            get
            {
                lock (_gate)
                {
                    return _generation;
                }
            }
        }

        public long DeletedGeneration
        {
            get
            {
                lock (_gate)
                {
                    return _deletedGeneration;
                }
            }
        }

        public bool TryEnter()
        {
            lock (_gate)
            {
                if (_retired)
                {
                    return false;
                }

                _refs++;
                return true;
            }
        }

        public bool Leave()
        {
            lock (_gate)
            {
                _refs--;
                if (_refs > 0)
                {
                    return false;
                }

                _retired = true;
                return true;
            }
        }

        public async Task<bool> WaitAsync(long observedGeneration, TimeSpan timeout, TimeProvider time, CancellationToken cancellationToken)
        {
            TaskCompletionSource<bool> tcs;
            LinkedListNode<TaskCompletionSource<bool>> node;
            lock (_gate)
            {
                if (_generation != observedGeneration)
                {
                    return true;
                }

                tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                node = _queue.AddLast(tcs);
            }

            var passBaton = false;
            try
            {
                await tcs.Task.WaitAsync(timeout, time, cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (TimeoutException)
            {
                passBaton = RemoveOrFlagPass(node, tcs);
                return false;
            }
            catch (OperationCanceledException)
            {
                passBaton = RemoveOrFlagPass(node, tcs);
                throw;
            }
            finally
            {
                if (passBaton)
                {
                    Wake(1);
                }
            }
        }

        private bool RemoveOrFlagPass(LinkedListNode<TaskCompletionSource<bool>> node, TaskCompletionSource<bool> tcs)
        {
            lock (_gate)
            {
                if (node.List is not null)
                {
                    _queue.Remove(node);
                    return false;
                }
                return tcs.Task.IsCompletedSuccessfully;
            }
        }

        public void Wake(int count, bool deleted = false)
        {
            if (count <= 0 && !deleted)
            {
                return;
            }

            List<TaskCompletionSource<bool>>? toWake = null;
            TaskCompletionSource<bool>? single = null;
            lock (_gate)
            {
                _generation++;
                if (deleted)
                {
                    _deletedGeneration++;
                }
                while (count > 0 && _queue.First is { } first)
                {
                    _queue.RemoveFirst();
                    if (single is null && toWake is null)
                    {
                        single = first.Value;
                    }
                    else
                    {
                        toWake ??= new List<TaskCompletionSource<bool>>(4) { single! };
                        single = null;
                        toWake.Add(first.Value);
                    }
                    count--;
                }
            }

            if (single is not null)
            {
                single.TrySetResult(true);
            }
            else if (toWake is not null)
            {
                for (var i = 0; i < toWake.Count; i++)
                {
                    toWake[i].TrySetResult(true);
                }
            }
        }
    }
}
