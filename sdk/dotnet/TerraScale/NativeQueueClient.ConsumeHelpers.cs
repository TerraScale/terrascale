using System.Diagnostics;
using System.Text.Json;

namespace TerraScale;

public sealed partial class NativeQueueClient
{
    private const int MaxConsumeReceivers = 12;
    private const int MaxConsumeAhead = 4_000;
    private const int ConsumeAckBatchThreshold = 100;
    private static readonly long ConsumeAheadTimeTicks = TimeSpan.FromMilliseconds(500).Ticks;

    private sealed class ConsumeCounters
    {
        public long Received;
        public long Acknowledged;
        public long Retried;
        public long Failed;
        public long LeaseLost;

        public QueueConsumeSummary Snapshot() => new(
            Interlocked.Read(ref Received),
            Interlocked.Read(ref Acknowledged),
            Interlocked.Read(ref Retried),
            Interlocked.Read(ref Failed),
            Interlocked.Read(ref LeaseLost));
    }

    private sealed class HeldLease(string id, string lease, DateTimeOffset expiresAt)
    {
        public string Id { get; } = id;
        public string Lease { get; } = lease;
        public long NextExtendTicks = NextExtend(expiresAt, TimeProvider.System);
        public int Extending;
        public int Lost;
        public int Removed;
    }

    private sealed class AdaptiveWindow(int concurrency, int receiveLimit, int baseCap, int ceiling, long maxMessages) : IDisposable
    {
        private readonly long _concurrency = concurrency;
        private readonly int _receiveLimit = receiveLimit;
        private readonly int _base = baseCap;
        private readonly int _ceiling = ceiling;
        private readonly long _maxMessages = maxMessages;
        private int _pending;
        private long _reservedTotal;
        private long _handlerTicks;
        private int _backlog;
        private readonly SemaphoreSlim _wakeMain = new(0, 1);
        private int _wakeMainSignaled;
        private readonly SemaphoreSlim _wakeExtra = new(0, MaxConsumeReceivers - 1);
        private int _wakeExtraCount;

        public int Ceiling => _ceiling;

        public bool HasBacklog => Volatile.Read(ref _backlog) != 0;

        public void SetBacklog(bool value)
        {
            Volatile.Write(ref _backlog, value ? 1 : 0);
            if (value)
            {
                Wake();
            }
        }

        public int Capacity()
        {
            var spent = Volatile.Read(ref _handlerTicks);
            if (spent <= 0 || _ceiling == _base)
            {
                return _base;
            }
            var ahead = _concurrency * ConsumeAheadTimeTicks / spent;
            if (ahead < _base)
            {
                return _base;
            }
            return ahead > _ceiling ? _ceiling : (int)ahead;
        }

        public void Observe(long stopwatchElapsed)
        {
            var next = stopwatchElapsed * TimeSpan.TicksPerSecond / Stopwatch.Frequency;
            if (next < 1)
            {
                next = 1;
            }
            while (true)
            {
                var last = Volatile.Read(ref _handlerTicks);
                long updated;
                if (last <= 0)
                {
                    updated = next;
                }
                else if (next < last)
                {
                    updated = Math.Max(last - (last - next) / 8, 1);
                }
                else
                {
                    updated = last + (next - last + 1) / 2;
                }
                if (Interlocked.CompareExchange(ref _handlerTicks, updated, last) == last)
                {
                    return;
                }
            }
        }

        public int ReserveSlots()
        {
            while (true)
            {
                var held = Volatile.Read(ref _pending);
                var capacity = Capacity();
                var take = Math.Min(_receiveLimit, capacity - held);
                if (take <= 0 || (held > 0 && take < Math.Min(_receiveLimit, (capacity + 1) / 2)))
                {
                    return 0;
                }
                if (_maxMessages < long.MaxValue)
                {
                    var reserved = Volatile.Read(ref _reservedTotal);
                    var budget = _maxMessages - reserved;
                    if (budget <= 0)
                    {
                        return 0;
                    }
                    if (take > budget)
                    {
                        take = (int)budget;
                    }
                    if (Interlocked.CompareExchange(ref _reservedTotal, reserved + take, reserved) != reserved)
                    {
                        continue;
                    }
                    if (Interlocked.CompareExchange(ref _pending, held + take, held) != held)
                    {
                        Interlocked.Add(ref _reservedTotal, -take);
                        continue;
                    }
                    return take;
                }
                if (Interlocked.CompareExchange(ref _pending, held + take, held) == held)
                {
                    return take;
                }
            }
        }

        public void ReleaseUnused(int count)
        {
            if (count <= 0)
            {
                return;
            }
            if (_maxMessages < long.MaxValue)
            {
                Interlocked.Add(ref _reservedTotal, -count);
            }
            Interlocked.Add(ref _pending, -count);
            Wake();
        }

        public void DoneOne()
        {
            Interlocked.Decrement(ref _pending);
            Wake();
        }

        public void Wake()
        {
            if (Interlocked.Exchange(ref _wakeMainSignaled, 1) == 0)
            {
                _wakeMain.Release();
            }
            if (Volatile.Read(ref _backlog) != 0)
            {
                var current = Volatile.Read(ref _wakeExtraCount);
                if (current < MaxConsumeReceivers - 1
                    && Interlocked.CompareExchange(ref _wakeExtraCount, current + 1, current) == current)
                {
                    _wakeExtra.Release();
                }
            }
        }

        public async Task WaitMainAsync(CancellationToken token)
        {
            await _wakeMain.WaitAsync(token).ConfigureAwait(false);
            Interlocked.Exchange(ref _wakeMainSignaled, 0);
        }

        public async Task WaitExtraAsync(CancellationToken token)
        {
            await _wakeExtra.WaitAsync(token).ConfigureAwait(false);
            Interlocked.Decrement(ref _wakeExtraCount);
        }

        public void Dispose()
        {
            _wakeMain.Dispose();
            _wakeExtra.Dispose();
        }
    }

    private sealed class LeaseSweeper : IDisposable
    {
        private readonly NativeQueueClient _queue;
        private readonly TimeSpan? _visibility;
        private readonly Action<ApiFailure>? _onError;
        private readonly TimeProvider _time;
        private readonly Lock _gate = new();
        private readonly HashSet<HeldLease> _active = [];
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        private readonly SemaphoreSlim _wake = new(0, 1);
        private int _wakeSignaled;
        private long _scheduledTicks = long.MaxValue;

        public LeaseSweeper(NativeQueueClient queue, QueueConsumeOptions options)
        {
            _queue = queue;
            _visibility = options.Visibility;
            _onError = options.OnError;
            _time = queue.Transport.TimeProvider;
            _loop = RunAsync(_stop.Token);
        }

        private void SignalWake()
        {
            if (Interlocked.Exchange(ref _wakeSignaled, 1) == 0)
            {
                _wake.Release();
            }
        }

        public HeldLease Track(string id, string lease, DateTimeOffset expiresAt, long nowTicks)
        {
            var next = NextExtendFromNow(expiresAt.UtcTicks, nowTicks);
            var entry = new HeldLease(id, lease, expiresAt) { NextExtendTicks = next };
            var wake = false;
            lock (_gate)
            {
                _active.Add(entry);
                if (_scheduledTicks == long.MaxValue || next < _scheduledTicks - WakeCoalesceTicks)
                {
                    _scheduledTicks = next;
                    wake = true;
                }
            }
            if (wake)
            {
                SignalWake();
            }
            return entry;
        }

        public void Release(HeldLease entry)
        {
            Volatile.Write(ref entry.Removed, 1);
            lock (_gate)
            {
                _active.Remove(entry);
            }
        }

        public async ValueTask StopAsync()
        {
            await _stop.CancelAsync().ConfigureAwait(false);
            try
            {
                await _loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        public void Dispose()
        {
            _stop.Dispose();
            _wake.Dispose();
        }

        private async Task RunAsync(CancellationToken token)
        {
            var due = new List<HeldLease>();
            while (!token.IsCancellationRequested)
            {
                Volatile.Write(ref _wakeSignaled, 0);
                var now = _time.GetUtcNow().UtcTicks;
                var earliest = long.MaxValue;
                due.Clear();
                lock (_gate)
                {
                    foreach (var entry in _active)
                    {
                        if (Volatile.Read(ref entry.Removed) != 0 || Volatile.Read(ref entry.Lost) != 0 || Volatile.Read(ref entry.Extending) != 0)
                        {
                            continue;
                        }
                        var next = Volatile.Read(ref entry.NextExtendTicks);
                        if (next <= now)
                        {
                            Volatile.Write(ref entry.Extending, 1);
                            due.Add(entry);
                        }
                        else if (next < earliest)
                        {
                            earliest = next;
                        }
                    }
                    _scheduledTicks = earliest;
                }
                for (var i = 0; i < due.Count; i++)
                {
                    _ = ExtendOneAsync(due[i], token);
                }
                if (earliest == long.MaxValue)
                {
                    await _wake.WaitAsync(token).ConfigureAwait(false);
                }
                else
                {
                    var delay = TimeSpan.FromTicks(Math.Max(TimeSpan.TicksPerMillisecond, earliest - now));
                    if (delay > TimeSpan.FromSeconds(30))
                    {
                        delay = TimeSpan.FromSeconds(30);
                    }
                    if (ReferenceEquals(_time, TimeProvider.System))
                    {
                        await _wake.WaitAsync(delay, token).ConfigureAwait(false);
                    }
                    else
                    {
                        var waited = _wake.WaitAsync(token);
                        var delayed = Task.Delay(delay, _time, token);
                        _ = await Task.WhenAny(waited, delayed).ConfigureAwait(false);
                    }
                }
            }
        }

        private async Task ExtendOneAsync(HeldLease entry, CancellationToken token)
        {
            try
            {
                var outcome = await _queue.ExtendAsync(entry.Id, entry.Lease, _visibility, token).ConfigureAwait(false);
                if (Volatile.Read(ref entry.Removed) != 0 || token.IsCancellationRequested)
                {
                    return;
                }
                switch (outcome)
                {
                    case QueueMutation mutation:
                        var next = mutation.ExpiresAt ?? _time.GetUtcNow() + TimeSpan.FromSeconds(10);
                        Reschedule(entry, NextExtend(next, _time));
                        break;
                    case ApiFailure failure when failure.Code == ApiErrorCodes.LeaseLost:
                        Volatile.Write(ref entry.Lost, 1);
                        Release(entry);
                        break;
                    case ApiFailure failure:
                        _onError?.Invoke(failure);
                        Reschedule(entry, (_time.GetUtcNow() + ExtendRetryDelay).UtcTicks);
                        break;
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                Volatile.Write(ref entry.Extending, 0);
            }
        }

        private void Reschedule(HeldLease entry, long nextTicks)
        {
            var wake = false;
            lock (_gate)
            {
                if (Volatile.Read(ref entry.Removed) != 0 || Volatile.Read(ref entry.Lost) != 0)
                {
                    return;
                }
                Volatile.Write(ref entry.NextExtendTicks, nextTicks);
                Volatile.Write(ref entry.Extending, 0);
                if (nextTicks < _scheduledTicks)
                {
                    _scheduledTicks = nextTicks;
                    wake = true;
                }
            }
            if (wake)
            {
                SignalWake();
            }
        }
    }

    private sealed class AckBatcher(NativeQueueClient queue, int maxBatch, ConsumeCounters counters, Action<ApiFailure>? onError)
    {
        private readonly Lock _gate = new();
        private readonly Queue<QueueLeaseRef> _pending = [];
        private int _inFlight;
        private int _closing;
        private TaskCompletionSource? _drained;

        public void Enqueue(string id, string lease)
        {
            List<QueueLeaseRef>? batch = null;
            QueueLeaseRef single = default;
            var sendSingle = false;
            lock (_gate)
            {
                if (_inFlight == 0 && _pending.Count == 0)
                {
                    _inFlight = 1;
                    single = new QueueLeaseRef(id, lease);
                    sendSingle = true;
                }
                else
                {
                    _pending.Enqueue(new QueueLeaseRef(id, lease));
                    if (_inFlight == 0 || (_inFlight < MaxAckInFlight && _pending.Count >= ConsumeAckBatchThreshold))
                    {
                        _inFlight++;
                        batch = DrainLocked(out sendSingle, out single);
                    }
                }
            }
            if (sendSingle)
            {
                _ = SendSingleAsync(single);
            }
            else if (batch is not null)
            {
                _ = SendBatchAsync(batch);
            }
        }

        public Task DrainAsync()
        {
            List<QueueLeaseRef>? batch = null;
            QueueLeaseRef single = default;
            var sendSingle = false;
            Task? wait = null;
            lock (_gate)
            {
                Volatile.Write(ref _closing, 1);
                if (_inFlight < MaxAckInFlight && _pending.Count > 0)
                {
                    _inFlight++;
                    batch = DrainLocked(out sendSingle, out single);
                }
                if (_inFlight > 0)
                {
                    _drained ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    wait = _drained.Task;
                }
            }
            if (sendSingle)
            {
                _ = SendSingleAsync(single);
            }
            else if (batch is not null)
            {
                _ = SendBatchAsync(batch);
            }
            return wait ?? Task.CompletedTask;
        }

        private List<QueueLeaseRef>? DrainLocked(out bool sendSingle, out QueueLeaseRef single)
        {
            sendSingle = false;
            single = default;
            if (_pending.Count == 0)
            {
                return null;
            }
            if (_pending.Count == 1)
            {
                single = _pending.Dequeue();
                sendSingle = true;
                return null;
            }
            var take = Math.Min(maxBatch, _pending.Count);
            var batch = new List<QueueLeaseRef>(take);
            for (var i = 0; i < take; i++)
            {
                batch.Add(_pending.Dequeue());
            }
            return batch;
        }

        private void OnSlotDone()
        {
            List<QueueLeaseRef>? batch = null;
            QueueLeaseRef single = default;
            var sendSingle = false;
            TaskCompletionSource? done = null;
            lock (_gate)
            {
                if (_pending.Count > 0 && (_inFlight == 1 || _pending.Count >= ConsumeAckBatchThreshold || Volatile.Read(ref _closing) != 0))
                {
                    batch = DrainLocked(out sendSingle, out single);
                }
                else
                {
                    _inFlight--;
                    if (_inFlight == 0 && Volatile.Read(ref _closing) != 0)
                    {
                        done = _drained;
                    }
                }
            }
            if (sendSingle)
            {
                _ = SendSingleAsync(single);
            }
            else if (batch is not null)
            {
                _ = SendBatchAsync(batch);
            }
            else
            {
                done?.TrySetResult();
            }
        }

        private async Task SendSingleAsync(QueueLeaseRef item)
        {
            try
            {
                var outcome = await queue.SendDirectAckAsync(item.Id, item.Lease, CancellationToken.None).ConfigureAwait(false);
                ApplySingleAck(outcome, counters, onError);
            }
            catch (Exception ex)
            {
                onError?.Invoke(new TransportFailure($"Ack failed: {ex.Message}", OutcomeUnknown: true));
            }
            finally
            {
                OnSlotDone();
            }
        }

        private async Task SendBatchAsync(List<QueueLeaseRef> batch)
        {
            try
            {
                var outcome = await queue.AckBatchAsync(batch, CancellationToken.None).ConfigureAwait(false);
                ApplyBatchAck(outcome, batch.Count, counters, onError);
            }
            catch (Exception ex)
            {
                onError?.Invoke(new TransportFailure($"Ack batch failed: {ex.Message}", OutcomeUnknown: true));
            }
            finally
            {
                OnSlotDone();
            }
        }
    }

    private Task<QueueMutationOutcome> SendDirectAckAsync(string id, string lease, CancellationToken cancellationToken)
    {
        var buffer = new PooledBufferWriter(128);
        try
        {
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteString("id"u8, id);
                writer.WriteString("lease"u8, lease);
                writer.WriteEndObject();
            }
            return Transport.SendQueueJsonAsync(_ackUri, _ackPath, _dbKey, new PooledJsonContent(buffer), false, null, ParseMutationDelegate, cancellationToken);
        }
        catch
        {
            buffer.Dispose();
            throw;
        }
    }
}
