using System.Text.Json;

namespace TerraScale.Sdk;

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

    public Task<ConsumeQueueOutcome> ConsumeAsync<T>(
        Func<T?, QueueDelivery, CancellationToken, ValueTask<QueueDecision>> handler,
        QueueConsumeOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handler);
        var typeInfo = TerraScaleCodecRegistry.ResolveWithCodec<T>(Transport.UserJsonOptions).TypeInfo;
        return ConsumeAsync((message, token) => handler(message.Body.Deserialize(typeInfo), message, token), options, cancellationToken);
    }

    public async Task<ConsumeQueueOutcome> ConsumeAsync(
        Func<QueueDelivery, CancellationToken, ValueTask<QueueDecision>> handler,
        QueueConsumeOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handler);
        options ??= new QueueConsumeOptions();
        if (options.Concurrency is < 1 or > MaxReceiveMessages)
        {
            return MessagingNames.Invalid($"Concurrency must be from 1 to {MaxReceiveMessages}.");
        }
        if (options.MaxMessages is < 1)
        {
            return MessagingNames.Invalid("MaxMessages must be positive.");
        }
        var limit = options.MaxMessages ?? long.MaxValue;
        var counters = new ConsumeCounters();
        var running = new List<Task>(options.Concurrency);
        var backoff = MinBackoff;
        ApiFailure? fatal = null;
        var timeProvider = Transport.TimeProvider;
        while (!cancellationToken.IsCancellationRequested && Interlocked.Read(ref counters.Received) < limit)
        {
            running.RemoveAll(static task => task.IsCompleted);
            if (running.Count >= options.Concurrency)
            {
                await Task.WhenAny(running).ConfigureAwait(false);
                continue;
            }
            var room = (int)Math.Min(options.Concurrency - running.Count, limit - Interlocked.Read(ref counters.Received));
            ReceiveQueueOutcome outcome;
            try
            {
                outcome = await ReceiveAsync(new QueueReceiveOptions(room, options.Wait, options.Visibility), cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            var (messages, failure) = Split(outcome);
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
            foreach (var message in messages ?? [])
            {
                Interlocked.Increment(ref counters.Received);
                running.Add(HandleAsync(handler, message, counters, options, cancellationToken));
            }
        }
        await Task.WhenAll(running).ConfigureAwait(false);
        return fatal is { } error ? error : counters.Snapshot();
    }

    private async Task HandleAsync(
        Func<QueueDelivery, CancellationToken, ValueTask<QueueDecision>> handler,
        QueueDelivery message,
        ConsumeCounters counters,
        QueueConsumeOptions options,
        CancellationToken cancellationToken)
    {
        using var extending = new CancellationTokenSource();
        var extender = options.AutoExtend ? ExtendWhileRunningAsync(message, options, extending.Token) : Task.CompletedTask;
        QueueDecision decision;
        Exception? thrown = null;
        try
        {
            decision = await handler(message, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            thrown = exception;
            decision = QueueDecisions.Ack;
        }
        finally
        {
            await extending.CancelAsync().ConfigureAwait(false);
            await extender.ConfigureAwait(false);
        }
        if (thrown is not null)
        {
            Interlocked.Increment(ref counters.Failed);
            options.OnHandlerError?.Invoke(message, thrown);
            var delay = options.RetryDelay?.Invoke(message, thrown) ?? DefaultRetryDelay(message.Attempt);
            Settled(await RetryAsync(message, delay > TimeSpan.Zero ? delay : null, CancellationToken.None).ConfigureAwait(false), counters, options, ref counters.Retried);
            return;
        }
        var settle = decision switch
        {
            QueueAck => AckAsync(message, CancellationToken.None),
            QueueRetry retry => RetryAsync(message, retry.Delay is { } d && d > TimeSpan.Zero ? d : null, CancellationToken.None),
        };
        var acknowledged = decision is QueueAck;
        var outcome = await settle.ConfigureAwait(false);
        if (acknowledged)
        {
            Settled(outcome, counters, options, ref counters.Acknowledged);
        }
        else
        {
            Settled(outcome, counters, options, ref counters.Retried);
        }
    }

    private async Task ExtendWhileRunningAsync(QueueDelivery message, QueueConsumeOptions options, CancellationToken cancellationToken)
    {
        var timeProvider = Transport.TimeProvider;
        var expiresAt = message.ExpiresAt;
        while (!cancellationToken.IsCancellationRequested)
        {
            var remaining = expiresAt - timeProvider.GetUtcNow();
            var delay = remaining / 2;
            if (delay < TimeSpan.FromMilliseconds(500))
            {
                delay = TimeSpan.FromMilliseconds(500);
            }
            try
            {
                await Task.Delay(delay, timeProvider, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            QueueMutationOutcome outcome;
            try
            {
                outcome = await ExtendAsync(message, options.Visibility, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            switch (outcome)
            {
                case QueueMutation mutation:
                    expiresAt = mutation.ExpiresAt ?? timeProvider.GetUtcNow() + delay * 2;
                    break;
                case ApiFailure failure when failure.Code == ApiErrorCodes.LeaseLost:
                    return;
                case ApiFailure failure:
                    if (!cancellationToken.IsCancellationRequested)
                    {
                        options.OnError?.Invoke(failure);
                    }
                    expiresAt = timeProvider.GetUtcNow() + TimeSpan.FromSeconds(2);
                    break;
            }
        }
    }

    private static void Settled(QueueMutationOutcome outcome, ConsumeCounters counters, QueueConsumeOptions options, ref long success)
    {
        switch (outcome)
        {
            case QueueMutation:
                Interlocked.Increment(ref success);
                break;
            case ApiFailure failure when failure.Code == ApiErrorCodes.LeaseLost:
                Interlocked.Increment(ref counters.LeaseLost);
                break;
            case ApiFailure failure:
                options.OnError?.Invoke(failure);
                break;
        }
    }

    private static (IReadOnlyList<QueueDelivery>? Messages, ApiFailure? Failure) Split(ReceiveQueueOutcome outcome) => outcome switch
    {
        QueueReceiveResponse response => (response.Messages, null),
        ApiFailure failure => (null, failure),
    };

    private static TimeSpan DefaultRetryDelay(int attempt)
    {
        var exponent = Math.Clamp(attempt - 1, 0, 16);
        var delay = TimeSpan.FromSeconds(Math.Pow(2, exponent));
        return delay > MaxRetryDelay ? MaxRetryDelay : delay;
    }
}
