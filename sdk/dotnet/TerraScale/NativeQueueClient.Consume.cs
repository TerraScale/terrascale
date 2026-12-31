using System.Diagnostics;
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
    private const int MaxConsumeConcurrency = 1000;
    private const int MaxAckInFlight = 10;
    private static readonly TimeSpan StopGrace = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan MinBackoff = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MinExtendDelay = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan ExtendRetryDelay = TimeSpan.FromSeconds(2);
    private static readonly long WakeCoalesceTicks = TimeSpan.FromMilliseconds(50).Ticks;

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
            item => handler(item.Body, new QueueDelivery(item.Id, default, item.Group, item.Attempt, item.EnqueuedAt, item.Lease, item.ExpiresAt) { Tenant = item.Tenant }, cancellationToken),
            static item => new QueueDelivery(item.Id, default, item.Group, item.Attempt, item.EnqueuedAt, item.Lease, item.ExpiresAt) { Tenant = item.Tenant },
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
        if (options.Concurrency is < 1 or > MaxConsumeConcurrency)
        {
            return MessagingNames.Invalid($"Concurrency must be from 1 to {MaxConsumeConcurrency}.");
        }
        if (options.Wait < TimeSpan.Zero || options.Wait > MaxWait)
        {
            return MessagingNames.Invalid("Wait must be from 0 to 30 seconds.");
        }
        if (VisibilityError(options.Visibility) is { } visibilityError)
        {
            return visibilityError;
        }
        if (options.MaxMessages is < 1)
        {
            return MessagingNames.Invalid("MaxMessages must be positive.");
        }
        if (options.Prefetch is < 0 or > MaxConsumeConcurrency)
        {
            return MessagingNames.Invalid($"Prefetch must be from 0 to {MaxConsumeConcurrency}.");
        }
        if (options.MaxAckBatch is < 1 or > MaxBatchMessages)
        {
            return MessagingNames.Invalid($"MaxAckBatch must be from 1 to {MaxBatchMessages}.");
        }

        var concurrency = options.Concurrency;
        var limit = options.MaxMessages ?? long.MaxValue;
        int receiveLimit;
        int baseCap;
        int ceiling;
        if (options.Prefetch is { } fixedPrefetch)
        {
            baseCap = Math.Max(1, concurrency + fixedPrefetch);
            ceiling = baseCap;
            receiveLimit = Math.Min(MaxReceiveMessages, Math.Max(1, fixedPrefetch == 0 ? concurrency : baseCap));
        }
        else
        {
            receiveLimit = MaxReceiveMessages;
            baseCap = concurrency + Math.Min(concurrency, MaxReceiveMessages);
            ceiling = Math.Max(baseCap, MaxConsumeAhead);
        }

        var counters = new ConsumeCounters();
        var timeProvider = Transport.TimeProvider;
        using var window = new AdaptiveWindow(concurrency, receiveLimit, baseCap, ceiling, limit);
        using var sweeper = options.AutoExtend ? new LeaseSweeper(this, options) : null;
        var acker = new AckBatcher(this, options.MaxAckBatch, counters, options.OnError);
        List<QueueLeaseRef> handback = [];
        using var receiveCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        var channel = Channel.CreateBounded<(TItem Item, HeldLease? Held)>(new BoundedChannelOptions(Math.Max(1, ceiling))
        {
            SingleWriter = false,
            SingleReader = concurrency == 1,
        });
        ApiFailure? fatal = null;
        var fatalSet = 0;

        var workers = new Task[concurrency];
        for (var w = 0; w < concurrency; w++)
        {
            workers[w] = RunWorkerAsync(channel.Reader);
        }

        var receivers = new Task[MaxConsumeReceivers];
        for (var r = 0; r < MaxConsumeReceivers; r++)
        {
            receivers[r] = RunReceiverAsync(r > 0, receiveCts.Token);
        }

        try
        {
            await Task.WhenAll(receivers).ConfigureAwait(false);
        }
        finally
        {
            await receiveCts.CancelAsync().ConfigureAwait(false);
            channel.Writer.TryComplete();
            await Task.WhenAll(workers).ConfigureAwait(false);
            if (sweeper is not null)
            {
                await sweeper.StopAsync().ConfigureAwait(false);
            }
            await Task.WhenAll(acker.DrainAsync(), HandBackAsync(handback)).ConfigureAwait(false);
        }
        return fatal is { } error ? error : counters.Snapshot();

        async Task RunReceiverAsync(bool extra, CancellationToken recvToken)
        {
            using var call = new CancellationTokenSource();
            using var ending = recvToken.Register(() =>
            {
                if (extra || window.HasBacklog) { call.CancelAfter(StopGrace); }
                else { call.Cancel(); }
            });
            var wait = extra ? TimeSpan.Zero : options.Wait;
            var backoff = MinBackoff;
            while (!recvToken.IsCancellationRequested && Interlocked.Read(ref counters.Received) < limit)
            {
                var reqLimit = 0;
                if (!extra || window.HasBacklog)
                {
                    reqLimit = window.ReserveSlots();
                }
                if (reqLimit <= 0)
                {
                    if (Interlocked.Read(ref counters.Received) >= limit)
                    {
                        return;
                    }
                    try
                    {
                        if (extra)
                        {
                            await window.WaitExtraAsync(recvToken).ConfigureAwait(false);
                        }
                        else
                        {
                            await window.WaitMainAsync(recvToken).ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    continue;
                }
                ReceiveListOutcome<TItem> outcome;
                try
                {
                    outcome = await receiveBatch(reqLimit, wait, options.Visibility, call.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    window.ReleaseUnused(reqLimit);
                    return;
                }
                var (messages, failure) = SplitList(outcome);
                if (failure is { } receiveFailure)
                {
                    window.ReleaseUnused(reqLimit);
                    if (recvToken.IsCancellationRequested)
                    {
                        return;
                    }
                    if (!IsTransientReceiveFailure(receiveFailure))
                    {
                        if (Interlocked.Exchange(ref fatalSet, 1) == 0)
                        {
                            fatal = receiveFailure;
                            await receiveCts.CancelAsync().ConfigureAwait(false);
                        }
                        return;
                    }
                    options.OnError?.Invoke(receiveFailure);
                    var delay = receiveFailure is RateLimited { RetryAfterSeconds: { } seconds } && TimeSpan.FromSeconds(seconds) > backoff
                        ? TimeSpan.FromSeconds(seconds)
                        : backoff;
                    backoff = backoff * 2 > MaxBackoff ? MaxBackoff : backoff * 2;
                    try
                    {
                        await Task.Delay(delay, timeProvider, recvToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    continue;
                }
                backoff = MinBackoff;
                var receivedCount = messages?.Count ?? 0;
                window.SetBacklog(receivedCount == reqLimit);
                if (receivedCount < reqLimit)
                {
                    window.ReleaseUnused(reqLimit - receivedCount);
                }
                if (receivedCount == 0 || messages is null)
                {
                    continue;
                }
                var nowTicks = sweeper is not null ? timeProvider.GetUtcNow().UtcTicks : 0L;
                for (var i = 0; i < receivedCount; i++)
                {
                    if (recvToken.IsCancellationRequested)
                    {
                        window.ReleaseUnused(receivedCount - i);
                        LeaveFrom(messages, i);
                        return;
                    }
                    var item = messages[i];
                    var (id, lease, expiresAt) = leaseOf(item);
                    var held = sweeper?.Track(id, lease, expiresAt, nowTicks);
                    var total = Interlocked.Increment(ref counters.Received);
                    if (!channel.Writer.TryWrite((item, held)))
                    {
                        await channel.Writer.WriteAsync((item, held), CancellationToken.None).ConfigureAwait(false);
                    }
                    if (total >= limit)
                    {
                        if (i + 1 < receivedCount)
                        {
                            window.ReleaseUnused(receivedCount - i - 1);
                            LeaveFrom(messages, i + 1);
                        }
                        await receiveCts.CancelAsync().ConfigureAwait(false);
                        return;
                    }
                }
            }
        }

        void LeaveFrom(IReadOnlyList<TItem> messages, int from)
        {
            lock (handback)
            {
                for (var i = from; i < messages.Count; i++)
                {
                    var (id, lease, _) = leaseOf(messages[i]);
                    handback.Add(new QueueLeaseRef(id, lease));
                }
            }
        }

        async Task RunWorkerAsync(ChannelReader<(TItem Item, HeldLease? Held)> reader)
        {
            while (await reader.WaitToReadAsync(CancellationToken.None).ConfigureAwait(false))
            {
                while (reader.TryRead(out var entry))
                {
                    if (cancellationToken.IsCancellationRequested || fatal is not null)
                    {
                        if (entry.Held is { } skipped)
                        {
                            sweeper?.Release(skipped);
                        }
                        window.DoneOne();
                        var (sid, slease, _) = leaseOf(entry.Item);
                        lock (handback) { handback.Add(new QueueLeaseRef(sid, slease)); }
                        continue;
                    }
                    if (entry.Held is { } check && Volatile.Read(ref check.Lost) != 0)
                    {
                        Interlocked.Increment(ref counters.LeaseLost);
                        window.DoneOne();
                        continue;
                    }
                    var started = ceiling > baseCap ? Stopwatch.GetTimestamp() : 0L;
                    try
                    {
                        ValueTask<QueueDecision> decisionTask;
                        try
                        {
                            decisionTask = invoke(entry.Item);
                        }
                        catch (Exception syncEx)
                        {
                            if (started != 0)
                            {
                                window.Observe(Stopwatch.GetTimestamp() - started);
                            }
                            await HandleThrownAsync(entry.Item, syncEx).ConfigureAwait(false);
                            continue;
                        }
                        if (decisionTask.IsCompletedSuccessfully)
                        {
                            if (started != 0)
                            {
                                window.Observe(Stopwatch.GetTimestamp() - started);
                            }
                            var fastDecision = decisionTask.Result;
                            if (fastDecision is QueueAck)
                            {
                                var (fid, flease, _) = leaseOf(entry.Item);
                                acker.Enqueue(fid, flease);
                            }
                            else if (fastDecision is QueueRetry fastRetry)
                            {
                                var (rid, rlease, _) = leaseOf(entry.Item);
                                var retryOutcome = await RetryAsync(rid, rlease, fastRetry.Delay is { } fd && fd > TimeSpan.Zero ? fd : null, null, CancellationToken.None).ConfigureAwait(false);
                                SettledRetry(retryOutcome, counters, options);
                            }
                        }
                        else
                        {
                            await HandleSlowAsync(entry.Item, decisionTask, started).ConfigureAwait(false);
                        }
                    }
                    finally
                    {
                        if (entry.Held is { } done)
                        {
                            sweeper?.Release(done);
                        }
                        window.DoneOne();
                    }
                }
            }
        }

        async Task HandleSlowAsync(TItem item, ValueTask<QueueDecision> pending, long started)
        {
            QueueDecision decision;
            try
            {
                decision = await pending.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (started != 0)
                {
                    window.Observe(Stopwatch.GetTimestamp() - started);
                }
                await HandleThrownAsync(item, ex).ConfigureAwait(false);
                return;
            }
            if (started != 0)
            {
                window.Observe(Stopwatch.GetTimestamp() - started);
            }
            var (id, lease, _) = leaseOf(item);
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

        async Task HandleThrownAsync(TItem item, Exception thrown)
        {
            Interlocked.Increment(ref counters.Failed);
            var (id, lease, _) = leaseOf(item);
            var delivery = deliveryOf(item);
            options.OnHandlerError?.Invoke(delivery, thrown);
            var delay = options.RetryDelay?.Invoke(delivery, thrown) ?? DefaultRetryDelay(attemptOf(item));
            var errorText = FormatErrorText(thrown);
            var outcome = await RetryAsync(id, lease, delay > TimeSpan.Zero ? delay : null, errorText, CancellationToken.None).ConfigureAwait(false);
            SettledRetry(outcome, counters, options);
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

    private static bool IsTransientReceiveFailure(ApiFailure failure) =>
        failure.IsRetryable
        || failure is ServiceUnavailable or TransportFailure or RequestTimedOut
        || failure is ServerFailure { StatusCode: 502 or 503 or 504 };

    private static long NextExtend(DateTimeOffset expiresAt, TimeProvider time) =>
        NextExtendFromNow(expiresAt.UtcTicks, time.GetUtcNow().UtcTicks);

    private static long NextExtendFromNow(long expiresAtTicks, long nowTicks)
    {
        var remaining = expiresAtTicks - nowTicks;
        var delay = remaining / 2;
        if (delay < MinExtendDelay.Ticks)
        {
            delay = MinExtendDelay.Ticks;
        }
        return nowTicks + delay;
    }

    private static TimeSpan DefaultRetryDelay(int attempt)
    {
        var exponent = Math.Clamp(attempt - 1, 0, 16);
        var delay = TimeSpan.FromSeconds(Math.Pow(2, exponent));
        return delay > MaxRetryDelay ? MaxRetryDelay : delay;
    }
}
