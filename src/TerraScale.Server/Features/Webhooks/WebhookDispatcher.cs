using System.Threading.Channels;
using TerraScale.Engine;

namespace TerraScale.Server.Features.Webhooks;

public sealed partial class WebhookDispatcher : BackgroundService
{
    public const int MaxErrorLength = 1024;

    public const int MaxBatch = 256;

    public const int PingMaxAttempts = 1;

    public const int PruneBatch = 500;

    public const int MaxPruneBatchesPerPass = 20;

    public const int MaxPerWebhookConcurrency = 2;

    public const int BreakerThreshold = 5;

    public const int MaxConcurrentPings = 4;

    public const int MaxTrackedHooks = 10_000;

    public static readonly TimeSpan MaxBackoff = TimeSpan.FromDays(1);

    public static readonly TimeSpan PruneInterval = TimeSpan.FromHours(1);

    public static readonly TimeSpan RetryAfterCap = TimeSpan.FromHours(1);

    public static readonly TimeSpan TakeoverGrace = TimeSpan.FromMinutes(2);

    public static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(5);

    public static readonly TimeSpan BreakerBaseCooldown = TimeSpan.FromSeconds(30);

    public static readonly TimeSpan BreakerMaxCooldown = TimeSpan.FromMinutes(10);

    public static readonly TimeSpan PingMinInterval = TimeSpan.FromSeconds(2);

    public static readonly TimeSpan PingWaitTimeout = TimeSpan.FromSeconds(5);

    private static readonly int[] RetryScheduleSeconds = [60, 300, 900, 3600, 10800, 21600, 43200];

    private readonly WebhookStore _store;
    private readonly WebhookSigner _signer;
    private readonly WebhookSsrfGuard _guard;
    private readonly WebhookConfig _config;
    private readonly DocumentEngine _engine;
    private readonly TimeProvider _time;
    private readonly ILogger<WebhookDispatcher> _logger;
    private readonly HttpClient _client;
    private readonly SemaphoreSlim _concurrency;
    private readonly SemaphoreSlim _pingGate = new(MaxConcurrentPings, MaxConcurrentPings);
    private readonly CancellationTokenSource _deliveryCancellation = new();
    private readonly Channel<bool> _wakeup = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true,
    });
    private readonly Lock _inFlightGate = new();
    private readonly HashSet<string> _inFlight = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _inFlightPerHook = new(StringComparer.Ordinal);
    private readonly Dictionary<string, BreakerState> _breakers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _lastPing = new(StringComparer.Ordinal);
    private readonly HashSet<Task> _dispatches = [];
    private DateTimeOffset _nextPruneAt = DateTimeOffset.MinValue;

    public WebhookDispatcher(
        WebhookStore store,
        WebhookSigner signer,
        WebhookSsrfGuard guard,
        WebhookConfig config,
        DocumentEngine engine,
        TimeProvider time,
        ILogger<WebhookDispatcher> logger)
    {
        ArgumentNullException.ThrowIfNull(guard);
        ArgumentNullException.ThrowIfNull(config);
        _store = store;
        _signer = signer;
        _guard = guard;
        _config = config;
        _engine = engine;
        _time = time;
        _logger = logger;
        _client = new HttpClient(guard.CreateHandler(), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        _concurrency = new SemaphoreSlim(config.MaxConcurrency, config.MaxConcurrency);
    }

    public string NodeId => _engine.NodeId;

    public TimeSpan LeaseDuration => _config.Timeout + _config.Timeout + TimeSpan.FromSeconds(30);

    public int InFlightCount
    {
        get
        {
            lock (_inFlightGate)
            {
                return _inFlight.Count;
            }
        }
    }

    public int OpenBreakerCount
    {
        get
        {
            var now = _time.GetUtcNow();
            lock (_inFlightGate)
            {
                return _breakers.Values.Count(state => state.OpenUntil > now);
            }
        }
    }

    public int PendingDispatchCount
    {
        get
        {
            lock (_inFlightGate)
            {
                return _dispatches.Count;
            }
        }
    }

    public void Nudge() => _wakeup.Writer.TryWrite(true);

    public TimeSpan BackoffFor(int attempt)
    {
        var index = Math.Clamp(attempt - 1, 0, RetryScheduleSeconds.Length - 1);
        var scale = _config.BaseRetryDelay.TotalSeconds / WebhookConfig.DefaultBaseRetrySeconds;
        var jitter = 0.8 + (Random.Shared.NextDouble() * 0.4);
        var seconds = RetryScheduleSeconds[index] * scale * jitter;
        return seconds >= MaxBackoff.TotalSeconds ? MaxBackoff : TimeSpan.FromSeconds(Math.Max(1, seconds));
    }

    public async ValueTask<WebhookTestOutcome> SendTestPingAsync(string projectId, string webhookId, CancellationToken cancellationToken)
    {
        var hook = await _store.GetWebhookAsync(webhookId, cancellationToken);
        return hook switch
        {
            WebhookRecord record when string.Equals(record.ProjectId, projectId, StringComparison.Ordinal) => await PingLimitedAsync(record, cancellationToken),
            WebhookRecord => new WebhookNotFound($"Webhook '{webhookId}' not found."),
            WebhookNotFound missing => missing,
            WebhookStorageFailure failure => failure,
        };
    }

    public async ValueTask<WebhookPruneOutcome> PruneExpiredDeliveriesAsync(CancellationToken cancellationToken)
    {
        var cutoff = _time.GetUtcNow() - _config.DeliveryRetention;
        var total = 0;
        for (var batch = 0; batch < MaxPruneBatchesPerPass; batch++)
        {
            var pruned = await _store.PruneDeliveriesAsync(cutoff, PruneBatch, cancellationToken);
            var removed = pruned switch
            {
                int count => count,
                WebhookStorageFailure => -1,
            };
            if (removed < 0)
            {
                return pruned;
            }

            total += removed;
            if (removed < PruneBatch)
            {
                break;
            }
        }

        if (total > 0)
        {
            LogPruned(_logger, total, _config.DeliveryRetentionDays);
        }

        return total;
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        Task[] pending;
        lock (_inFlightGate)
        {
            pending = [.. _dispatches];
        }

        if (pending.Length == 0)
        {
            return;
        }

        using var budget = new CancellationTokenSource(DrainTimeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, budget.Token);
        try
        {
            await Task.WhenAll(pending).WaitAsync(linked.Token);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            LogStopTimedOut(_logger, PendingDispatchCount);
            await _deliveryCancellation.CancelAsync();
        }
    }

    public override void Dispose()
    {
        bool idle;
        lock (_inFlightGate)
        {
            idle = _dispatches.Count == 0;
        }

        _deliveryCancellation.Cancel();
        _client.Dispose();
        if (idle)
        {
            _concurrency.Dispose();
            _pingGate.Dispose();
            _deliveryCancellation.Dispose();
        }

        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        LogStarted(_logger, _engine.NodeId, _config.MaxConcurrency, _config.AllowLoopback);
        Task<bool>? wake = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PumpAsync(stoppingToken);
                await PruneIfDueAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogPumpFailed(_logger, ex);
            }

            wake ??= _wakeup.Reader.WaitToReadAsync(stoppingToken).AsTask();
            using var delayCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            var delay = Task.Delay(_config.PollInterval, _time, delayCancellation.Token);
            var completed = await Task.WhenAny(wake, delay);
            if (ReferenceEquals(completed, wake))
            {
                wake = null;
                while (_wakeup.Reader.TryRead(out _))
                {
                }
            }

            await delayCancellation.CancelAsync();
        }
    }

    private async Task PumpAsync(CancellationToken stoppingToken)
    {
        var now = _time.GetUtcNow();
        var due = await _store.ListDueDeliveriesAsync(now, MaxBatch, stoppingToken);
        var deliveries = due switch
        {
            IReadOnlyList<WebhookDeliveryRecord> list => list,
            WebhookStorageFailure failure => LogStorageFailure(failure),
        };
        foreach (var delivery in FairOrder(deliveries, now))
        {
            if (IsBreakerOpen(delivery.WebhookId, now) || !TryBeginFlight(delivery.Id, delivery.WebhookId))
            {
                continue;
            }

            try
            {
                await _concurrency.WaitAsync(stoppingToken);
            }
            catch
            {
                EndFlight(delivery.Id, delivery.WebhookId);
                throw;
            }

            var token = _deliveryCancellation.Token;
            Track(Task.Run(() => RunAsync(delivery, token), CancellationToken.None));
        }
    }

    private List<WebhookDeliveryRecord> FairOrder(IReadOnlyList<WebhookDeliveryRecord> deliveries, DateTimeOffset now)
    {
        var queues = new Dictionary<string, Queue<WebhookDeliveryRecord>>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var delivery in deliveries)
        {
            if (!CanTake(delivery, now))
            {
                continue;
            }

            if (!queues.TryGetValue(delivery.WebhookId, out var queue))
            {
                queue = new Queue<WebhookDeliveryRecord>();
                queues[delivery.WebhookId] = queue;
                order.Add(delivery.WebhookId);
            }

            queue.Enqueue(delivery);
        }

        var fair = new List<WebhookDeliveryRecord>(deliveries.Count);
        var remaining = true;
        while (remaining)
        {
            remaining = false;
            foreach (var hookId in order)
            {
                if (queues[hookId].TryDequeue(out var next))
                {
                    fair.Add(next);
                    remaining = true;
                }
            }
        }

        return fair;
    }

    private bool CanTake(WebhookDeliveryRecord delivery, DateTimeOffset now)
    {
        if (!WebhookDeliveryStatus.IsOpen(delivery.Status) || delivery.NextAttemptAt is { } next && next > now)
        {
            return false;
        }

        var self = _engine.NodeId;
        if (delivery.LeaseOwner is { Length: > 0 } owner && !string.Equals(owner, self, StringComparison.Ordinal)
            && delivery.LeaseUntil is { } leaseUntil && leaseUntil > now)
        {
            return false;
        }

        return string.Equals(delivery.OriginNode, self, StringComparison.Ordinal)
            || (delivery.NextAttemptAt ?? delivery.CreatedAt) <= now - TakeoverGrace;
    }

    private async Task PruneIfDueAsync(CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow();
        if (now < _nextPruneAt)
        {
            return;
        }

        var pruned = await PruneExpiredDeliveriesAsync(cancellationToken);
        var (removed, failure) = pruned switch
        {
            int count => (count, (string?)null),
            WebhookStorageFailure storage => (0, storage.Message),
        };
        _nextPruneAt = removed >= PruneBatch * MaxPruneBatchesPerPass ? now : now + PruneInterval;
        if (failure is not null)
        {
            LogStorageFailed(_logger, failure);
        }
    }

    private void Track(Task dispatch)
    {
        lock (_inFlightGate)
        {
            _dispatches.Add(dispatch);
        }

        _ = dispatch.ContinueWith(
            static (completed, state) => ((WebhookDispatcher)state!).Untrack(completed),
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void Untrack(Task dispatch)
    {
        lock (_inFlightGate)
        {
            _dispatches.Remove(dispatch);
        }
    }

    private WebhookDeliveryRecord[] LogStorageFailure(WebhookStorageFailure failure)
    {
        LogStorageFailed(_logger, failure.Message);
        return [];
    }

    private bool TryBeginFlight(string deliveryId, string webhookId)
    {
        lock (_inFlightGate)
        {
            var current = _inFlightPerHook.GetValueOrDefault(webhookId);
            if (current >= MaxPerWebhookConcurrency || !_inFlight.Add(deliveryId))
            {
                return false;
            }

            _inFlightPerHook[webhookId] = current + 1;
            return true;
        }
    }

    private void EndFlight(string deliveryId, string webhookId)
    {
        lock (_inFlightGate)
        {
            _inFlight.Remove(deliveryId);
            var current = _inFlightPerHook.GetValueOrDefault(webhookId);
            if (current <= 1)
            {
                _inFlightPerHook.Remove(webhookId);
            }
            else
            {
                _inFlightPerHook[webhookId] = current - 1;
            }
        }
    }

    private bool IsBreakerOpen(string webhookId, DateTimeOffset now)
    {
        lock (_inFlightGate)
        {
            return _breakers.TryGetValue(webhookId, out var state) && state.OpenUntil > now;
        }
    }

    private void RecordBreaker(string webhookId, bool healthy)
    {
        lock (_inFlightGate)
        {
            if (healthy)
            {
                _breakers.Remove(webhookId);
                return;
            }

            if (_breakers.Count >= MaxTrackedHooks && !_breakers.ContainsKey(webhookId))
            {
                _breakers.Clear();
            }

            var failures = _breakers.TryGetValue(webhookId, out var state) ? state.ConsecutiveFailures + 1 : 1;
            var openUntil = DateTimeOffset.MinValue;
            if (failures >= BreakerThreshold)
            {
                var exponent = Math.Min(failures - BreakerThreshold, 5);
                var cooldown = TimeSpan.FromTicks(Math.Min(BreakerMaxCooldown.Ticks, BreakerBaseCooldown.Ticks * (1L << exponent)));
                openUntil = _time.GetUtcNow() + cooldown;
                LogBreakerOpened(_logger, webhookId, failures, cooldown.TotalSeconds);
            }

            _breakers[webhookId] = new BreakerState(failures, openUntil);
        }
    }

    private readonly record struct BreakerState(int ConsecutiveFailures, DateTimeOffset OpenUntil);

    [LoggerMessage(EventId = 7700, Level = LogLevel.Information, Message = "Webhook dispatcher started on node {NodeId} with concurrency {Concurrency} (loopback allowed: {AllowLoopback})")]
    private static partial void LogStarted(ILogger logger, string nodeId, int concurrency, bool allowLoopback);

    [LoggerMessage(EventId = 7701, Level = LogLevel.Error, Message = "Webhook dispatcher poll failed")]
    private static partial void LogPumpFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 7702, Level = LogLevel.Warning, Message = "Webhook delivery storage failure: {Detail}")]
    private static partial void LogStorageFailed(ILogger logger, string detail);

    [LoggerMessage(EventId = 7703, Level = LogLevel.Error, Message = "Webhook delivery {DeliveryId} dispatch failed")]
    private static partial void LogDispatchFailed(ILogger logger, Exception exception, string deliveryId);

    [LoggerMessage(EventId = 7704, Level = LogLevel.Information, Message = "Webhook delivery {DeliveryId} ({EventType}) attempt {Attempt} -> {Status} (HTTP {StatusCode})")]
    private static partial void LogAttempt(ILogger logger, string deliveryId, string eventType, int attempt, string status, int statusCode);

    [LoggerMessage(EventId = 7705, Level = LogLevel.Information, Message = "Pruned {Count} terminal webhook deliveries older than {RetentionDays} days")]
    private static partial void LogPruned(ILogger logger, int count, int retentionDays);

    [LoggerMessage(EventId = 7706, Level = LogLevel.Warning, Message = "Webhook dispatcher stopped with {Pending} deliveries still in flight")]
    private static partial void LogStopTimedOut(ILogger logger, int pending);

    [LoggerMessage(EventId = 7707, Level = LogLevel.Warning, Message = "Webhook {WebhookId} circuit opened after {Failures} consecutive failures for {CooldownSeconds}s")]
    private static partial void LogBreakerOpened(ILogger logger, string webhookId, int failures, double cooldownSeconds);
}
