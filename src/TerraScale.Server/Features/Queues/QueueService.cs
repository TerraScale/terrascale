using System.Collections.Concurrent;
using TerraScale.Engine;
using TerraScale.Server.Features.Replication;

namespace TerraScale.Server.Features.Queues;

public sealed partial class QueueService : IDisposable
{
    public const int MaxWaitMs = 30_000;

    private static readonly TimeSpan DueSlack = TimeSpan.FromMilliseconds(5);
    private static readonly TimeSpan PastDueRecheck = TimeSpan.FromSeconds(1);

    private readonly DocumentEngine _engine;
    private readonly TimeProvider _time;
    private readonly QueueJetStreamBroker _broker;
    private readonly ConcurrentDictionary<(string DatabaseKey, string Queue), QueueSignal> _signals = new();
    private readonly IDisposable _deleted;
    private readonly IDisposable _restored;
    private readonly CancellationTokenRegistration _stopping;
    private volatile bool _stopped;

    public QueueService(
        DocumentEngine engine,
        TimeProvider time,
        IHostApplicationLifetime lifetime,
        ReplicationCoordinator replication,
        QueueJetStreamBroker broker)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(lifetime);
        ArgumentNullException.ThrowIfNull(broker);
        _engine = engine;
        _replication = replication;
        _time = time;
        _broker = broker;
        _deleted = engine.AddDatabaseDeletedListener(deleted =>
        {
            _broker.OnDatabaseDeleted(deleted.DatabaseKey);
            NotifyDatabase(deleted.DatabaseKey);
        });
        _restored = engine.AddDatabaseRestoredListener(restored =>
        {
            _broker.OnDatabaseRestored(restored.DatabaseKey);
            NotifyDatabase(restored.DatabaseKey);
        });
        _stopping = lifetime.ApplicationStopping.Register(static state => ((QueueService)state!).Stop(), this);
    }

    private bool BrokerEnabled => _broker.IsEnabled;

    public async ValueTask<QueueOutcome> ExecuteAsync(string databaseKey, QueueCommand command, int waitMs, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(databaseKey);
        if (BrokerEnabled)
        {
            if (command is ReceiveQueueCommand { WaitOnly: false } brokerReceive)
            {
                var effectiveWait = _stopped ? 0 : Math.Min(Math.Max(0, waitMs), MaxWaitMs);
                if (effectiveWait > 0 && !_broker.HasKnownWork(databaseKey, brokerReceive.Queue))
                {
                    var started = _time.GetTimestamp();
                    var ready = await ReceiveAsync(databaseKey, brokerReceive with { WaitOnly = true }, effectiveWait, cancellationToken).ConfigureAwait(false);
                    if (_stopped || ready is not QueueReceived { NextDueAt: { } due } || due > _time.GetUtcNow())
                    {
                        return ready;
                    }
                    effectiveWait = Math.Max(0, effectiveWait - (int)_time.GetElapsedTime(started).TotalMilliseconds);
                }
                return await _broker.ReceiveAsync(databaseKey, brokerReceive, effectiveWait, cancellationToken).ConfigureAwait(false);
            }

            if (command is SettleQueueCommand brokerSettle)
            {
                var settled = await _broker.SettleAsync(databaseKey, brokerSettle, cancellationToken).ConfigureAwait(false);
                if (settled is QueueMutation)
                {
                    NotifyLocal(databaseKey, brokerSettle.Queue);
                }
                return settled;
            }
        }

        if (command is ReceiveQueueCommand receive && waitMs > 0 && !_stopped)
        {
            return await ReceiveAsync(databaseKey, receive, Math.Min(waitMs, MaxWaitMs), cancellationToken).ConfigureAwait(false);
        }

        if (command is SendQueueCommand send && CanCombine(send, out var bytes))
        {
            return await PublishAsync(databaseKey, send, bytes, cancellationToken).ConfigureAwait(false);
        }

        var outcome = await _engine.QueueAsync(databaseKey, command, cancellationToken).ConfigureAwait(false);
        if (BrokerEnabled && command is ConfigureQueueCommand configured && outcome is QueueStats configuredStats)
        {
            await _broker.OnConfiguredAsync(databaseKey, configured.Queue, configuredStats.VisibilitySeconds, cancellationToken).ConfigureAwait(false);
            NotifyLocal(databaseKey, configured.Queue);
            return outcome;
        }

        if (Wakes(command, outcome) is { } queue)
        {
            Notify(databaseKey, queue, outcome is QueueSent sent ? sent.OutboxHints : null);
        }

        return outcome;
    }

    public void Notify(string databaseKey, string queue) => Notify(databaseKey, queue, null);

    private void Notify(string databaseKey, string queue, IReadOnlyList<QueueOutboxItem>? hints)
    {
        ArgumentNullException.ThrowIfNull(databaseKey);
        ArgumentNullException.ThrowIfNull(queue);
        _broker.NotifyOutbox(databaseKey, queue, hints);
        NotifyLocal(databaseKey, queue);
    }

    private void NotifyLocal(string databaseKey, string queue)
    {
        if (_signals.TryGetValue((databaseKey, queue), out var signal))
        {
            signal.Wake();
        }
    }

    public void Dispose()
    {
        _deleted.Dispose();
        _restored.Dispose();
        _stopping.Dispose();
        Stop();
    }

    private static string? Wakes(QueueCommand command, QueueOutcome outcome) =>
        command switch
        {
            SendQueueCommand send => outcome is QueueSent sent && sent.Messages.Any(static receipt => !receipt.Duplicate) ? send.Queue : null,
            SettleQueueCommand settle => outcome is QueueMutation ? settle.Queue : null,
            ConfigureQueueCommand configure => outcome is QueueStats ? configure.Queue : null,
            ReplayQueueCommand replay => outcome is QueueMutation ? replay.Queue : null,
            ListQueues or ReceiveQueueCommand or DeadQueueCommand => null,
        };

    private async ValueTask<QueueOutcome> ReceiveAsync(string databaseKey, ReceiveQueueCommand receive, int waitMs, CancellationToken cancellationToken)
    {
        var started = _time.GetTimestamp();
        var budget = TimeSpan.FromMilliseconds(waitMs);
        var key = (databaseKey, receive.Queue);
        var signal = Acquire(key);
        try
        {
            while (true)
            {
                var ticket = signal.Ticket;
                var outcome = await _engine.QueueAsync(databaseKey, receive, cancellationToken).ConfigureAwait(false);
                if (outcome is not QueueReceived { Messages.Count: 0 } empty || _stopped)
                {
                    return outcome;
                }

                var remaining = budget - _time.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero)
                {
                    return empty;
                }

                if (empty.NextDueAt is { } due)
                {
                    var untilDue = due - _time.GetUtcNow();
                    if (receive.WaitOnly && untilDue <= TimeSpan.Zero) { return empty; }
                    var dueWait = untilDue > TimeSpan.Zero ? untilDue + DueSlack : PastDueRecheck;
                    remaining = dueWait < remaining ? dueWait : remaining;
                }

                await WaitAsync(ticket, remaining, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            Release(key, signal);
        }
    }

    private async Task WaitAsync(Task ticket, TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            await ticket.WaitAsync(timeout, _time, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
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

    private void NotifyDatabase(string databaseKey)
    {
        foreach (var (key, signal) in _signals)
        {
            if (string.Equals(key.DatabaseKey, databaseKey, StringComparison.Ordinal))
            {
                signal.Wake();
            }
        }
    }

    private void Stop()
    {
        _stopped = true;
        foreach (var signal in _signals.Values)
        {
            signal.Wake();
        }
    }

    private sealed class QueueSignal
    {
        private readonly Lock _gate = new();
        private TaskCompletionSource _ticket = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _waiters;
        private bool _retired;

        public Task Ticket
        {
            get
            {
                lock (_gate)
                {
                    return _ticket.Task;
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

                _waiters++;
                return true;
            }
        }

        public bool Leave()
        {
            lock (_gate)
            {
                _waiters--;
                if (_waiters > 0)
                {
                    return false;
                }

                _retired = true;
                return true;
            }
        }

        public void Wake()
        {
            TaskCompletionSource fired;
            lock (_gate)
            {
                if (_waiters == 0)
                {
                    return;
                }

                fired = _ticket;
                _ticket = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            fired.TrySetResult();
        }
    }
}
