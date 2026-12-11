using System.Threading.Channels;
using TerraScale.Engine;

namespace TerraScale.Server.Features.Webhooks;

public sealed partial class WebhookDispatcher : BackgroundService
{
    public const int MaxErrorLength = 1024;

    public const int PingMaxAttempts = 1;

    public const int PruneBatch = 500;

    public const int MaxPruneBatchesPerPass = 20;

    public const int MaxPerWebhookConcurrency = 8;

    public const int MaxPerProjectConcurrency = 16;

    public const int BreakerThreshold = 5;

    public const int MaxConcurrentPings = 4;

    public const int MaxTrackedHooks = 10_000;

    public static readonly TimeSpan MaxBackoff = TimeSpan.FromDays(1);

    public static readonly TimeSpan PruneInterval = TimeSpan.FromHours(1);

    public static readonly TimeSpan RetryAfterCap = TimeSpan.FromHours(1);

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
    private readonly WebhookTakeover _takeover;
    private readonly TimeProvider _time;
    private readonly ILogger<WebhookDispatcher> _logger;
    private readonly HttpClient _client;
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
    private readonly Dictionary<string, int> _inFlightPerProject = new(StringComparer.Ordinal);
    private readonly Dictionary<string, BreakerState> _breakers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _lastPing = new(StringComparer.Ordinal);
    private readonly HashSet<Task> _dispatches = [];
    private readonly Channel<bool> _reconcileWakeup = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true,
    });
    private int _deliveryFlights;
    private DateTimeOffset _nextPruneAt = DateTimeOffset.MinValue;
    private DateTimeOffset _nextTakeoverAt = DateTimeOffset.MinValue;
    private DateTimeOffset _nextOriginScanAt = DateTimeOffset.MinValue;

    public WebhookDispatcher(
        WebhookStore store,
        WebhookSigner signer,
        WebhookSsrfGuard guard,
        WebhookConfig config,
        DocumentEngine engine,
        WebhookTakeover takeover,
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
        _takeover = takeover;
        _time = time;
        _logger = logger;
        _client = new HttpClient(guard.CreateHandler(), disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public string NodeId => _engine.NodeId;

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
            var pruned = await _store.PruneDeliveriesAsync(NodeId, cutoff, PruneBatch, cancellationToken);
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
            _pingGate.Dispose();
            _deliveryCancellation.Dispose();
        }

        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        LogStarted(_logger, _engine.NodeId, _config.MaxConcurrency, _config.AllowLoopback);
        var reconcile = Task.Run(() => ReconcileLoopAsync(stoppingToken), CancellationToken.None);
        var stamp = Task.Run(() => StampLoopAsync(stoppingToken), CancellationToken.None);
        var settle = Task.Run(() => SettleLoopAsync(stoppingToken), CancellationToken.None);
        await PumpLoopAsync(stoppingToken);
        await Task.WhenAll(reconcile, stamp, settle);
    }

    private async Task PumpLoopAsync(CancellationToken stoppingToken)
    {
        Task<bool>? wake = null;
        _takeover.Begin();
        var startedAt = _time.GetUtcNow();
        if (_nextPruneAt == DateTimeOffset.MinValue)
        {
            _nextPruneAt = startedAt + PruneInterval;
        }

        if (_nextTakeoverAt == DateTimeOffset.MinValue)
        {
            _nextTakeoverAt = startedAt + TakeoverInterval;
        }

        if (_nextOriginScanAt == DateTimeOffset.MinValue)
        {
            _nextOriginScanAt = startedAt + OriginScanInterval;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                _takeover.Beat();
                await PumpAsync(stoppingToken);
                if (!_wakeup.Reader.TryPeek(out _))
                {
                    await PruneIfDueAsync(stoppingToken);
                    await TakeOverIfDueAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                LogPumpFailed(_logger, ex);
            }

            if (wake is null && _wakeup.Reader.TryRead(out _))
            {
                while (_wakeup.Reader.TryRead(out _))
                {
                }

                continue;
            }

            wake ??= _wakeup.Reader.WaitToReadAsync(stoppingToken).AsTask();
            if (!wake.IsCompleted)
            {
                var wait = WaitFor(_time.GetUtcNow());
                if (wait <= TimeSpan.Zero)
                {
                    continue;
                }

                using var delayCancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                var delay = Task.Delay(wait, _time, delayCancellation.Token);
                var completed = await Task.WhenAny(wake, delay);
                await delayCancellation.CancelAsync();
                if (!ReferenceEquals(completed, wake))
                {
                    continue;
                }
            }

            wake = null;
            while (_wakeup.Reader.TryRead(out _))
            {
            }
        }
    }

    private TimeSpan WaitFor(DateTimeOffset now) =>
        NextScheduledAfter(now) is { } next && next - now < _config.PollInterval ? next - now : _config.PollInterval;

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

    private bool IsBreakerOpen(string webhookId, DateTimeOffset now) =>
        _breakers.TryGetValue(webhookId, out var state) && state.OpenUntil > now;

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

    [LoggerMessage(EventId = 7709, Level = LogLevel.Information, Message = "Webhook reconcile scheduled {Hooks} hooks with open deliveries in {ElapsedMs} ms")]
    private static partial void LogReconciled(ILogger logger, int hooks, long elapsedMs);

    [LoggerMessage(EventId = 7708, Level = LogLevel.Warning, Message = "Took over {Count} open webhook deliveries from node {Origin}, which has recorded no delivery since {SilentSince}")]
    private static partial void LogAdopted(ILogger logger, int count, string origin, DateTimeOffset silentSince);

    [LoggerMessage(EventId = 7711, Level = LogLevel.Error, Message = "Webhook stamp loop failed")]
    private static partial void LogStampLoopFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 7712, Level = LogLevel.Error, Message = "Webhook settle loop failed")]
    private static partial void LogSettleLoopFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 7713, Level = LogLevel.Error, Message = "Webhook reconcile loop failed")]
    private static partial void LogReconcileLoopFailed(ILogger logger, Exception exception);

    [LoggerMessage(EventId = 7710, Level = LogLevel.Information, Message = "Stamped {Count} webhook deliveries queued by an older build with this node's lease in {ElapsedMs} ms")]
    private static partial void LogStamped(ILogger logger, int count, long elapsedMs);
}
