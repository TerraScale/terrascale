using System.Text.Json;
using System.Threading.Channels;

namespace TerraScale;

public sealed record QueueAck;

public sealed record QueueRetry(TimeSpan? Delay = null);

public readonly union QueueDecision(QueueAck, QueueRetry);

public static class QueueDecisions
{
    private static readonly QueueAck AckValue = new();

    public static QueueDecision Ack => AckValue;

    public static QueueDecision Retry(TimeSpan? delay = null) => new QueueRetry(delay);
}

public sealed record QueueConsumeOptions
{
    public int Concurrency { get; init; } = 1;

    public TimeSpan Wait { get; init; } = TimeSpan.FromSeconds(20);

    public TimeSpan? Visibility { get; init; }

    public bool AutoExtend { get; init; } = true;

    public long? MaxMessages { get; init; }

    public int? Prefetch { get; init; }

    public int MaxAckBatch { get; init; } = NativeQueueClient.MaxBatchMessages;

    public Func<QueueDelivery, Exception, TimeSpan>? RetryDelay { get; init; }

    public Action<ApiFailure>? OnError { get; init; }

    public Action<QueueDelivery, Exception>? OnHandlerError { get; init; }
}

public sealed record QueueConsumeSummary(long Received, long Acknowledged, long Retried, long Failed, long LeaseLost);

public readonly union ConsumeQueueOutcome(QueueConsumeSummary, ApiFailure) : ISdkOutcome<ConsumeQueueOutcome>
{
    static ConsumeQueueOutcome ISdkOutcome<ConsumeQueueOutcome>.FromFailure(ApiFailure failure) => failure;
}

public sealed partial class NativeQueueClient
{
    private static readonly TimeSpan MinBackoff = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MinExtendDelay = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan ExtendRetryDelay = TimeSpan.FromSeconds(2);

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

        public HeldLease Track(string id, string lease, DateTimeOffset expiresAt)
        {
            var next = NextExtend(expiresAt, _time);
            var entry = new HeldLease(id, lease, expiresAt) { NextExtendTicks = next };
            var wake = false;
            lock (_gate)
            {
                _active.Add(entry);
                if (next < _scheduledTicks)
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
                        Volatile.Write(ref entry.NextExtendTicks, NextExtend(next, _time));
                        break;
                    case ApiFailure failure when failure.Code == ApiErrorCodes.LeaseLost:
                        Volatile.Write(ref entry.Lost, 1);
                        Release(entry);
                        break;
                    case ApiFailure failure:
                        _onError?.Invoke(failure);
                        Volatile.Write(ref entry.NextExtendTicks, (_time.GetUtcNow() + ExtendRetryDelay).UtcTicks);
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
    }

    private sealed class AckBatcher(NativeQueueClient queue, int maxBatch, ConsumeCounters counters, Action<ApiFailure>? onError) : IDisposable
    {
        private readonly Lock _gate = new();
        private readonly List<QueueLeaseRef> _pending = new(maxBatch);
        private readonly SemaphoreSlim _signal = new(0, 1);
        private int _signaled;
        private int _closing;
        private Task? _loop;

        public void Start() => _loop = FlushLoopAsync();

        private void Signal()
        {
            if (Interlocked.Exchange(ref _signaled, 1) == 0)
            {
                _signal.Release();
            }
        }

        public void Enqueue(string id, string lease)
        {
            lock (_gate)
            {
                _pending.Add(new QueueLeaseRef(id, lease));
            }
            Signal();
        }

        public async Task DrainAsync()
        {
            Volatile.Write(ref _closing, 1);
            Signal();
            if (_loop is not null)
            {
                await _loop.ConfigureAwait(false);
            }
        }

        public void Dispose() => _signal.Dispose();

        private async Task FlushLoopAsync()
        {
            var batch = new List<QueueLeaseRef>(maxBatch);
            while (true)
            {
                batch.Clear();
                lock (_gate)
                {
                    var take = Math.Min(maxBatch, _pending.Count);
                    if (take > 0)
                    {
                        for (var i = 0; i < take; i++)
                        {
                            batch.Add(_pending[i]);
                        }
                        _pending.RemoveRange(0, take);
                    }
                }
                if (batch.Count == 0)
                {
                    Volatile.Write(ref _signaled, 0);
                    lock (_gate)
                    {
                        if (_pending.Count > 0)
                        {
                            continue;
                        }
                        if (Volatile.Read(ref _closing) != 0)
                        {
                            return;
                        }
                    }
                    await _signal.WaitAsync().ConfigureAwait(false);
                    continue;
                }
                if (batch.Count == 1)
                {
                    var item = batch[0];
                    var single = await queue.AckAsync(item.Id, item.Lease, CancellationToken.None).ConfigureAwait(false);
                    ApplySingleAck(single, counters, onError);
                }
                else
                {
                    var resp = await queue.AckBatchAsync(batch, CancellationToken.None).ConfigureAwait(false);
                    ApplyBatchAck(resp, batch.Count, counters, onError);
                }
            }
        }
    }

    public Task<ConsumeQueueOutcome> ConsumeAsync<T>(
        Func<T?, QueueDelivery, CancellationToken, ValueTask<QueueDecision>> handler,
        QueueConsumeOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var typeInfo = TerraScaleCodecRegistry.ResolveWithCodec<T>(Transport.UserJsonOptions).TypeInfo;
        return ConsumeCoreAsync(
            options,
            (room, wait, vis, ct) => ReceiveTypedListAsync(room, wait, vis, typeInfo, ct),
            static item => (item.Id, item.Lease, item.ExpiresAt),
            item => handler(item.Body, new QueueDelivery(item.Id, default, item.Group, item.Attempt, item.EnqueuedAt, item.Lease, item.ExpiresAt), cancellationToken),
            static item => new QueueDelivery(item.Id, default, item.Group, item.Attempt, item.EnqueuedAt, item.Lease, item.ExpiresAt),
            static item => item.Attempt,
            cancellationToken);
    }

    public Task<ConsumeQueueOutcome> ConsumeAsync(
        Func<QueueDelivery, CancellationToken, ValueTask<QueueDecision>> handler,
        QueueConsumeOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return ConsumeCoreAsync(
            options,
            async (room, wait, vis, ct) =>
            {
                var outcome = await ReceiveAsync(new QueueReceiveOptions(room, wait, vis), ct).ConfigureAwait(false);
                return ToListOutcome(outcome);
            },
            static item => (item.Id, item.Lease, item.ExpiresAt),
            item => handler(item, cancellationToken),
            static item => item,
            static item => item.Attempt,
            cancellationToken);
    }

    private async Task<ConsumeQueueOutcome> ConsumeCoreAsync<TItem>(
        QueueConsumeOptions? options,
        Func<int, TimeSpan?, TimeSpan?, CancellationToken, Task<ReceiveListOutcome<TItem>>> receiveBatch,
        Func<TItem, (string Id, string Lease, DateTimeOffset ExpiresAt)> leaseOf,
        Func<TItem, ValueTask<QueueDecision>> invoke,
        Func<TItem, QueueDelivery> deliveryOf,
        Func<TItem, int> attemptOf,
        CancellationToken cancellationToken)
    {
        options ??= new QueueConsumeOptions();
        if (_invalidName is { } invalidName)
        {
            return invalidName;
        }
        if (options.Concurrency is < 1 or > MaxReceiveMessages)
        {
            return MessagingNames.Invalid($"Concurrency must be from 1 to {MaxReceiveMessages}.");
        }
        if (options.MaxMessages is < 1)
        {
            return MessagingNames.Invalid("MaxMessages must be positive.");
        }
        if (options.Prefetch is < 0 or > MaxReceiveMessages)
        {
            return MessagingNames.Invalid($"Prefetch must be from 0 to {MaxReceiveMessages}.");
        }
        if (options.MaxAckBatch is < 1 or > MaxBatchMessages)
        {
            return MessagingNames.Invalid($"MaxAckBatch must be from 1 to {MaxBatchMessages}.");
        }

        var concurrency = options.Concurrency;
        var limit = options.MaxMessages ?? long.MaxValue;
        var prefetch = options.Prefetch ?? (limit == 1 ? 0 : Math.Min(MaxReceiveMessages, concurrency));
        var targetBuffer = concurrency + prefetch;
        var counters = new ConsumeCounters();
        var timeProvider = Transport.TimeProvider;
        using var sweeper = options.AutoExtend ? new LeaseSweeper(this, options) : null;
        using var acker = new AckBatcher(this, options.MaxAckBatch, counters, options.OnError);
        acker.Start();

        var channel = Channel.CreateBounded<(TItem Item, HeldLease? Held)>(new BoundedChannelOptions(Math.Max(1, targetBuffer))
        {
            SingleWriter = true,
            SingleReader = concurrency == 1,
        });
        var inFlight = 0;
        var queued = 0;
        var slotReleased = new SemaphoreSlim(0, 1);
        var slotSignaled = 0;
        ApiFailure? fatal = null;

        void SignalSlot()
        {
            if (Interlocked.Exchange(ref slotSignaled, 1) == 0)
            {
                slotReleased.Release();
            }
        }

        var workers = new Task[concurrency];
        for (var w = 0; w < concurrency; w++)
        {
            workers[w] = RunWorkerAsync(channel.Reader);
        }

        var backoff = MinBackoff;
        try
        {
            while (!cancellationToken.IsCancellationRequested && Interlocked.Read(ref counters.Received) < limit)
            {
                var heldCount = Volatile.Read(ref inFlight) + Volatile.Read(ref queued);
                var room = (int)Math.Min(MaxReceiveMessages, Math.Min(targetBuffer - heldCount, limit - Interlocked.Read(ref counters.Received)));
                if (room <= 0)
                {
                    Volatile.Write(ref slotSignaled, 0);
                    heldCount = Volatile.Read(ref inFlight) + Volatile.Read(ref queued);
                    if (Math.Min(MaxReceiveMessages, Math.Min(targetBuffer - heldCount, limit - Interlocked.Read(ref counters.Received))) > 0)
                    {
                        continue;
                    }
                    try
                    {
                        await slotReleased.WaitAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    continue;
                }
                ReceiveListOutcome<TItem> outcome;
                try
                {
                    outcome = await receiveBatch(room, options.Wait, options.Visibility, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                var (messages, failure) = SplitList(outcome);
                if (failure is { } receiveFailure)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        break;
                    }
                    if (!receiveFailure.IsRetryable)
                    {
                        fatal = receiveFailure;
                        break;
                    }
                    options.OnError?.Invoke(receiveFailure);
                    var wait = receiveFailure is RateLimited { RetryAfterSeconds: { } seconds } && TimeSpan.FromSeconds(seconds) > backoff
                        ? TimeSpan.FromSeconds(seconds)
                        : backoff;
                    backoff = backoff * 2 > MaxBackoff ? MaxBackoff : backoff * 2;
                    try
                    {
                        await Task.Delay(wait, timeProvider, cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    continue;
                }
                backoff = MinBackoff;
                if (messages is null || messages.Count == 0)
                {
                    continue;
                }
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }
                for (var i = 0; i < messages.Count; i++)
                {
                    var item = messages[i];
                    var (id, lease, expiresAt) = leaseOf(item);
                    var held = sweeper?.Track(id, lease, expiresAt);
                    Interlocked.Increment(ref counters.Received);
                    Interlocked.Increment(ref queued);
                    if (!channel.Writer.TryWrite((item, held)))
                    {
                        await channel.Writer.WriteAsync((item, held), CancellationToken.None).ConfigureAwait(false);
                    }
                }
            }
        }
        finally
        {
            channel.Writer.TryComplete();
            await Task.WhenAll(workers).ConfigureAwait(false);
            if (sweeper is not null)
            {
                await sweeper.StopAsync().ConfigureAwait(false);
            }
            await acker.DrainAsync().ConfigureAwait(false);
            slotReleased.Dispose();
        }
        return fatal is { } error ? error : counters.Snapshot();

        async Task RunWorkerAsync(ChannelReader<(TItem Item, HeldLease? Held)> reader)
        {
            while (await reader.WaitToReadAsync(CancellationToken.None).ConfigureAwait(false))
            {
                while (reader.TryRead(out var entry))
                {
                    Interlocked.Decrement(ref queued);
                    if (cancellationToken.IsCancellationRequested || fatal is not null)
                    {
                        if (entry.Held is { } skipped)
                        {
                            sweeper?.Release(skipped);
                        }
                        continue;
                    }
                    if (entry.Held is { } check && Volatile.Read(ref check.Lost) != 0)
                    {
                        Interlocked.Increment(ref counters.LeaseLost);
                        SignalSlot();
                        continue;
                    }
                    Interlocked.Increment(ref inFlight);
                    try
                    {
                        await HandleOneAsync(entry.Item, entry.Held).ConfigureAwait(false);
                    }
                    finally
                    {
                        if (entry.Held is { } done)
                        {
                            sweeper?.Release(done);
                        }
                        Interlocked.Decrement(ref inFlight);
                        SignalSlot();
                    }
                }
            }
        }

        async Task HandleOneAsync(TItem item, HeldLease? held)
        {
            QueueDecision decision;
            Exception? thrown = null;
            try
            {
                decision = await invoke(item).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                thrown = ex;
                decision = QueueDecisions.Ack;
            }
            var (id, lease, _) = leaseOf(item);
            if (thrown is not null)
            {
                Interlocked.Increment(ref counters.Failed);
                var delivery = deliveryOf(item);
                options.OnHandlerError?.Invoke(delivery, thrown);
                var delay = options.RetryDelay?.Invoke(delivery, thrown) ?? DefaultRetryDelay(attemptOf(item));
                var errorText = FormatErrorText(thrown);
                var outcome = await RetryAsync(id, lease, delay > TimeSpan.Zero ? delay : null, errorText, CancellationToken.None).ConfigureAwait(false);
                SettledRetry(outcome, counters, options);
                return;
            }
            switch (decision)
            {
                case QueueAck:
                    acker.Enqueue(id, lease);
                    break;
                case QueueRetry retry:
                    var retryOutcome = await RetryAsync(id, lease, retry.Delay is { } d && d > TimeSpan.Zero ? d : null, null, CancellationToken.None).ConfigureAwait(false);
                    SettledRetry(retryOutcome, counters, options);
                    break;
            }
        }
    }

    private readonly union ReceiveListOutcome<TItem>(IReadOnlyList<TItem>, ApiFailure);

    private static ReceiveListOutcome<QueueDelivery> ToListOutcome(ReceiveQueueOutcome outcome) => outcome switch
    {
        QueueReceiveResponse r => (ReceiveListOutcome<QueueDelivery>)r.Messages,
        ApiFailure f => f,
    };

    private async Task<ReceiveListOutcome<TypedQueueItem<T>>> ReceiveTypedListAsync<T>(
        int limit,
        TimeSpan? wait,
        TimeSpan? visibility,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo,
        CancellationToken ct)
    {
        var outcome = await ReceiveTypedAsync(limit, wait, visibility, typeInfo, ct).ConfigureAwait(false);
        return outcome switch
        {
            List<TypedQueueItem<T>> items => items,
            ApiFailure f => f,
        };
    }

    private static (IReadOnlyList<TItem>? Messages, ApiFailure? Failure) SplitList<TItem>(ReceiveListOutcome<TItem> outcome) => outcome switch
    {
        IReadOnlyList<TItem> messages => (messages, null),
        ApiFailure failure => (null, failure),
    };

    private static void ApplySingleAck(QueueMutationOutcome outcome, ConsumeCounters counters, Action<ApiFailure>? onError)
    {
        switch (outcome)
        {
            case QueueMutation:
                Interlocked.Increment(ref counters.Acknowledged);
                break;
            case ApiFailure failure when failure.Code == ApiErrorCodes.LeaseLost:
                Interlocked.Increment(ref counters.LeaseLost);
                break;
            case ApiFailure failure:
                onError?.Invoke(failure);
                break;
        }
    }

    private static void ApplyBatchAck(QueueAckBatchOutcome outcome, int batchCount, ConsumeCounters counters, Action<ApiFailure>? onError)
    {
        switch (outcome)
        {
            case QueueAckBatchResponse resp:
                Interlocked.Add(ref counters.Acknowledged, resp.Acknowledged);
                if (resp.Lost.Count > 0)
                {
                    Interlocked.Add(ref counters.LeaseLost, resp.Lost.Count);
                }
                break;
            case ApiFailure failure when failure.Code == ApiErrorCodes.LeaseLost:
                Interlocked.Add(ref counters.LeaseLost, batchCount);
                break;
            case ApiFailure failure:
                onError?.Invoke(failure);
                break;
        }
    }

    private static void SettledRetry(QueueMutationOutcome outcome, ConsumeCounters counters, QueueConsumeOptions options)
    {
        switch (outcome)
        {
            case QueueMutation:
                Interlocked.Increment(ref counters.Retried);
                break;
            case ApiFailure failure when failure.Code == ApiErrorCodes.LeaseLost:
                Interlocked.Increment(ref counters.LeaseLost);
                break;
            case ApiFailure failure:
                options.OnError?.Invoke(failure);
                break;
        }
    }

    private static string FormatErrorText(Exception ex)
    {
        var raw = string.IsNullOrEmpty(ex.Message) ? ex.GetType().Name : ex.Message;
        return raw.Length > MaxErrorLength ? raw[..MaxErrorLength] : raw;
    }

    private static long NextExtend(DateTimeOffset expiresAt, TimeProvider time)
    {
        var remaining = expiresAt - time.GetUtcNow();
        var delay = remaining / 2;
        if (delay < MinExtendDelay)
        {
            delay = MinExtendDelay;
        }
        return (time.GetUtcNow() + delay).UtcTicks;
    }

    private static TimeSpan DefaultRetryDelay(int attempt)
    {
        var exponent = Math.Clamp(attempt - 1, 0, 16);
        var delay = TimeSpan.FromSeconds(Math.Pow(2, exponent));
        return delay > MaxRetryDelay ? MaxRetryDelay : delay;
    }
}
