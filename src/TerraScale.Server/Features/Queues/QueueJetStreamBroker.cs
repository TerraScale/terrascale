using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using NATS.Net;
using TerraScale.Engine;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Queues;

public sealed partial class QueueJetStreamBroker : IHostedService, IAsyncDisposable, IDisposable
{
    public const string StreamName = "TS_QUEUES";

    private const string SubjectPrefix = "ts.q.";
    private const int OutboxBatchSize = SendQueueCommand.MaxCommitMessages;
    private const int MaxOutboxWorkers = 4;
    private const int MaxStalePullRounds = 32;
    private const int MaxHintQueue = 8192;
    private const int HandedOffFlushThreshold = 2048;
    private static readonly TimeSpan DuplicateWindow = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan BrokerOpTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan LeaseKeeperInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan RecoverySweepInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan MaxNextWaitSlice = TimeSpan.FromSeconds(5);

    private readonly DocumentEngine _engine;
    private readonly ServerConfig _config;
    private readonly SystemStore _systemStore;
    private readonly QueueAuthority _authority;
    private readonly TimeProvider _time;
    private readonly ILogger<QueueJetStreamBroker> _logger;
    private readonly INatsConnection? _nats;

    private readonly SemaphoreSlim _streamGate = new(1, 1);
    private readonly ConcurrentDictionary<(string DatabaseKey, string Queue), QueueChannelState> _channels = new();
    private readonly ConcurrentDictionary<InFlightKey, InFlightDelivery> _inFlight = new();
    private readonly Channel<(string DatabaseKey, string? Queue)> _outboxWake =
        Channel.CreateBounded<(string DatabaseKey, string? Queue)>(4096);
    private readonly Channel<bool> _scheduleChanged = Channel.CreateBounded<bool>(1);
    private readonly Lock _scheduleLock = new();
    private long _nextWakeMs = long.MaxValue;
    private readonly Dictionary<(string DatabaseKey, string? Queue), bool> _requested = [];
    private readonly Dictionary<(string DatabaseKey, string? Queue), long> _scheduledQueues = [];

    private INatsJSContext? _js;
    private volatile bool _streamReady;
    private CancellationTokenSource? _cts;
    private Task? _outboxLoop;
    private Task? _leaseLoop;
    private int _started;
    private int _disposed;

    public QueueJetStreamBroker(
        DocumentEngine engine,
        ServerConfig config,
        SystemStore systemStore,
        QueueAuthority authority,
        TimeProvider time,
        ILogger<QueueJetStreamBroker> logger,
        INatsConnection? nats = null)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(systemStore);
        ArgumentNullException.ThrowIfNull(authority);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);
        _engine = engine;
        _config = config;
        _systemStore = systemStore;
        _authority = authority;
        _time = time;
        _logger = logger;
        _nats = nats;
    }

    public bool IsEnabled => _nats is not null;

    internal bool HasKnownWork(string databaseKey, string queue)
    {
        if (!_channels.TryGetValue((databaseKey, queue), out var channel))
        {
            return false;
        }
        return channel.LastHasReadyBrokerRows
            || Volatile.Read(ref channel.FlushedVersion) < Volatile.Read(ref channel.DirtyVersion)
            || channel.HasPendingHints;
    }

    internal static string DatabaseToken(string databaseKey) => HashHex16(databaseKey);

    internal static string QueueToken(string queue) => HashHex16(queue);

    internal static TimeSpan ComputeAckWait(int visibilitySeconds) =>
        TimeSpan.FromSeconds(Math.Clamp(visibilitySeconds, 1, 30));

    private static string HashHex16(string value)
    {
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(Encoding.UTF8.GetBytes(value), digest);
        return Convert.ToHexStringLower(digest[..16]);
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        EnsureStarted();
        return Task.CompletedTask;
    }

    public void EnsureStarted()
    {
        if (!IsEnabled || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }
        if (Interlocked.CompareExchange(ref _started, 1, 0) != 0)
        {
            return;
        }
        var cts = new CancellationTokenSource();
        _cts = cts;
        _outboxLoop = Task.Run(() => RunOutboxAndRecoveryLoopAsync(cts.Token), CancellationToken.None);
        _leaseLoop = Task.Run(() => RunLeaseKeeperLoopAsync(cts.Token), CancellationToken.None);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        var cts = _cts;
        if (cts is null)
        {
            return;
        }
        await cts.CancelAsync().ConfigureAwait(false);
        _outboxWake.Writer.TryComplete();
        var tasks = new List<Task>(2);
        if (_outboxLoop is { } outbox) { tasks.Add(outbox); }
        if (_leaseLoop is { } lease) { tasks.Add(lease); }
        if (tasks.Count > 0)
        {
            try
            {
                await Task.WhenAll(tasks).WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }
        await FlushAllPendingHandedOffAsync(cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(3), _time);
        await StopAsync(stopCts.Token).ConfigureAwait(false);
        _cts?.Dispose();
        _streamGate.Dispose();
        foreach (var channel in _channels.Values)
        {
            channel.Dispose();
        }
        _channels.Clear();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _cts?.Cancel();
        _outboxWake.Writer.TryComplete();
        _cts?.Dispose();
        _streamGate.Dispose();
        foreach (var channel in _channels.Values)
        {
            channel.Dispose();
        }
        _channels.Clear();
    }

    public async ValueTask OnConfiguredAsync(string databaseKey, string queue, int visibilitySeconds, CancellationToken cancellationToken)
    {
        if (!IsEnabled)
        {
            return;
        }
        EnsureStarted();
        var channel = GetOrAddChannel(databaseKey, queue);
        channel.LastVisibilitySeconds = visibilitySeconds;
        channel.QueueExists = true;
        NotifyOutbox(databaseKey, queue);
        try
        {
            using var timeout = CreateBrokerTimeout(cancellationToken);
            _ = await EnsureConsumerAsync(channel, visibilitySeconds, forceUpdate: true, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsTransientBrokerException(ex, cancellationToken))
        {
            LogBrokerWarning(_logger, "configure_sync", ex.GetType().Name);
        }
    }

    public void OnDatabaseDeleted(string databaseKey)
    {
        if (!IsEnabled)
        {
            return;
        }
        foreach (var key in _inFlight.Keys)
        {
            if (string.Equals(key.DatabaseKey, databaseKey, StringComparison.Ordinal))
            {
                _inFlight.TryRemove(key, out _);
            }
        }
        List<QueueChannelState> removed = [];
        foreach (var pair in _channels)
        {
            if (string.Equals(pair.Key.DatabaseKey, databaseKey, StringComparison.Ordinal)
                && _channels.TryRemove(pair.Key, out var state))
            {
                removed.Add(state);
            }
        }
        lock (_scheduleLock)
        {
            foreach (var key in _scheduledQueues.Keys.Where(k => string.Equals(k.DatabaseKey, databaseKey, StringComparison.Ordinal)).ToArray())
            {
                _scheduledQueues.Remove(key);
            }
        }
        if (Volatile.Read(ref _disposed) == 0)
        {
            _ = Task.Run(() => CleanupDeletedDatabaseAsync(databaseKey, removed), CancellationToken.None);
        }
        else
        {
            foreach (var state in removed) { state.Dispose(); }
        }
    }

    public void OnDatabaseRestored(string databaseKey)
    {
        if (!IsEnabled)
        {
            return;
        }
        EnsureStarted();
        foreach (var key in _inFlight.Keys)
        {
            if (string.Equals(key.DatabaseKey, databaseKey, StringComparison.Ordinal))
            {
                _inFlight.TryRemove(key, out _);
            }
        }
        foreach (var pair in _channels)
        {
            if (string.Equals(pair.Key.DatabaseKey, databaseKey, StringComparison.Ordinal))
            {
                pair.Value.ResetForRestore();
                NotifyOutbox(pair.Key.DatabaseKey, pair.Key.Queue);
            }
        }
        RequestFlush(databaseKey, null);
    }

    private async Task CleanupDeletedDatabaseAsync(string databaseKey, List<QueueChannelState> removed)
    {
        try
        {
            if (_nats is null || _nats.ConnectionState == NatsConnectionState.Reconnecting)
            {
                return;
            }
            using var timeout = new CancellationTokenSource(BrokerOpTimeout, _time);
            var js = await EnsureStreamAsync(timeout.Token).ConfigureAwait(false);
            foreach (var state in removed)
            {
                try
                {
                    await js.DeleteConsumerAsync(StreamName, state.ConsumerName, timeout.Token).ConfigureAwait(false);
                }
                catch (NatsJSApiException ex) when (ex.Error.Code == 404)
                {
                }
            }
            var filter = $"{SubjectPrefix}{DatabaseToken(databaseKey)}.>";
            await js.PurgeStreamAsync(StreamName, new StreamPurgeRequest { Filter = filter }, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogBrokerWarning(_logger, "delete_cleanup", ex.GetType().Name);
        }
        finally
        {
            foreach (var state in removed)
            {
                state.Dispose();
            }
        }
    }

    private QueueChannelState GetOrAddChannel(string databaseKey, string queue) =>
        _channels.GetOrAdd((databaseKey, queue), static key => new QueueChannelState(
            DatabaseToken(key.DatabaseKey), QueueToken(key.Queue)));

    private async ValueTask<INatsJSContext> EnsureStreamAsync(CancellationToken cancellationToken)
    {
        if (_nats is null)
        {
            throw new InvalidOperationException("JetStream broker is not enabled.");
        }
        if (_streamReady && _js is { } existing)
        {
            return existing;
        }
        await _streamGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_streamReady && _js is { } ready)
            {
                return ready;
            }
            var js = _js ??= _nats.CreateJetStreamContext();
            try
            {
                var stream = await js.GetStreamAsync(StreamName, cancellationToken: cancellationToken).ConfigureAwait(false);
                var config = stream.Info.Config;
                if (config.NumReplicas != _authority.Replicas || config.Storage != StreamConfigStorage.File
                    || config.Retention != StreamConfigRetention.Workqueue
                    || config.Subjects is null || !config.Subjects.Contains($"{SubjectPrefix}>"))
                {
                    throw new IOException("Queue stream placement or retention does not match the configured broker.");
                }
                _streamReady = true;
                return js;
            }
            catch (NatsJSApiException ex) when (ex.Error.Code == 404)
            {
            }

            var streamConfig = new StreamConfig(StreamName, [$"{SubjectPrefix}>"])
            {
                Retention = StreamConfigRetention.Workqueue,
                Storage = StreamConfigStorage.File,
                NumReplicas = _authority.Replicas,
                DuplicateWindow = DuplicateWindow,
                Discard = StreamConfigDiscard.Old,
            };
            _ = await js.CreateStreamAsync(streamConfig, cancellationToken).ConfigureAwait(false);
            _streamReady = true;
            return js;
        }
        finally
        {
            _streamGate.Release();
        }
    }

    private async ValueTask<INatsJSConsumer> EnsureConsumerAsync(
        QueueChannelState channel,
        int visibilitySeconds,
        bool forceUpdate,
        CancellationToken cancellationToken)
    {
        var ackWait = ComputeAckWait(visibilitySeconds);
        if (!forceUpdate && channel.Consumer is { } cached && channel.AckWait == ackWait)
        {
            return cached;
        }

        await channel.ConsumerGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!forceUpdate && channel.Consumer is { } cachedLocked && channel.AckWait == ackWait)
            {
                return cachedLocked;
            }
            var js = await EnsureStreamAsync(cancellationToken).ConfigureAwait(false);
            var consumerConfig = new ConsumerConfig(channel.ConsumerName)
            {
                DurableName = channel.ConsumerName,
                FilterSubject = channel.Subject,
                AckPolicy = ConsumerConfigAckPolicy.Explicit,
                DeliverPolicy = ConsumerConfigDeliverPolicy.All,
                ReplayPolicy = ConsumerConfigReplayPolicy.Instant,
                AckWait = ackWait,
                MaxDeliver = -1,
                MaxAckPending = 10_000,
                NumReplicas = _authority.Replicas,
            };
            var consumer = await js.CreateOrUpdateConsumerAsync(StreamName, consumerConfig, cancellationToken).ConfigureAwait(false);
            channel.Consumer = consumer;
            channel.AckWait = ackWait;
            return consumer;
        }
        finally
        {
            channel.ConsumerGate.Release();
        }
    }

    private BrokerTimeoutScope CreateBrokerTimeout(CancellationToken cancellationToken) =>
        new(BrokerOpTimeout, _time, cancellationToken);

    private sealed class BrokerTimeoutScope : IDisposable
    {
        private readonly CancellationTokenSource _timeout;
        private readonly CancellationTokenSource _linked;

        public BrokerTimeoutScope(TimeSpan duration, TimeProvider time, CancellationToken cancellationToken)
        {
            _timeout = new CancellationTokenSource(duration, time);
            _linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _timeout.Token);
        }

        public CancellationToken Token => _linked.Token;

        public void Dispose()
        {
            _linked.Dispose();
            _timeout.Dispose();
        }
    }

    private static bool IsTransientBrokerException(Exception ex, CancellationToken callerToken) =>
        ex is NatsException or TimeoutException or IOException
        || (ex is OperationCanceledException && !callerToken.IsCancellationRequested);

    private static QueueFailure BrokerUnavailable() =>
        new(503, "queue_broker_unavailable", "The queue broker is temporarily unavailable. Retry shortly.");

    private readonly record struct BrokerEnvelope(string Id, long DispatchGen);

    private readonly record struct InFlightKey(string DatabaseKey, string Queue, string Id, string Lease);

    private sealed class InFlightDelivery(BrokerMessage message, long expiresAtMs, TimeSpan ackWait, long nowMs)
    {
        private readonly long _heartbeatIntervalMs = Math.Max(250L, (long)(ackWait.TotalMilliseconds / 2.0));
        private long _expiresAtMs = expiresAtMs;
        private long _nextHeartbeatMs = nowMs + Math.Max(250L, (long)(ackWait.TotalMilliseconds / 2.0));

        public BrokerMessage Message { get; } = message;

        public long ExpiresAtMs => Volatile.Read(ref _expiresAtMs);

        public long NextHeartbeatMs => Volatile.Read(ref _nextHeartbeatMs);

        public void Extend(long newExpiresAtMs, long nowMs)
        {
            Volatile.Write(ref _expiresAtMs, newExpiresAtMs);
            Volatile.Write(ref _nextHeartbeatMs, nowMs + _heartbeatIntervalMs);
        }

        public void ScheduleNextHeartbeat(long nowMs) =>
            Volatile.Write(ref _nextHeartbeatMs, nowMs + _heartbeatIntervalMs);
    }

    private sealed class QueueChannelState(string databaseToken, string queueToken) : IDisposable
    {
        private readonly Lock _wakeLock = new();
        private readonly Lock _stateLock = new();
        private readonly Queue<QueueOutboxItem> _hints = new();
        private readonly Dictionary<(string Id, long DispatchGen), QueueOutboxAck> _pendingHandedOff = [];
        private readonly string _messagePrefix = $"tsq:{databaseToken}:{queueToken}:";
        private TaskCompletionSource? _wakeTcs;
        private bool _needsDbScan = true;
        private volatile int _hintCount;
        private volatile int _pendingHandedOffCount;

        public string Subject { get; } = $"{SubjectPrefix}{databaseToken}.{queueToken}";
        public string ConsumerName { get; } = $"q_{databaseToken}_{queueToken}";
        public string NextSubject { get; } = $"$JS.API.CONSUMER.MSG.NEXT.{StreamName}.q_{databaseToken}_{queueToken}";
        public string MessageIdFor(QueueOutboxItem item) => $"{_messagePrefix}{item.Id}:{item.DispatchGen}";
        public SemaphoreSlim OutboxGate { get; } = new(1, 1);
        public SemaphoreSlim ConsumerGate { get; } = new(1, 1);
        public SemaphoreSlim PullGate { get; } = new(1, 1);
        public INatsSub<byte[]>? DeliverSub;
        public INatsJSConsumer? Consumer;
        public INatsJSConsumer? Publishing;
        public int Receivers;
        public TimeSpan AckWait;
        public long DirtyVersion;
        public long FlushedVersion;
        public long NextScheduledDueMs;
        public int LastVisibilitySeconds = 30;
        public bool QueueExists;
        public volatile bool Initialized;
        public volatile bool LastHasReadyBrokerRows;
        public bool HasPendingHints => _hintCount > 0;
        public int PendingHandedOffCount => _pendingHandedOffCount;

        public void EnqueueHints(IReadOnlyList<QueueOutboxItem>? hints)
        {
            lock (_stateLock)
            {
                if (hints is { Count: > 0 } && Initialized && !_needsDbScan && _hints.Count + hints.Count <= MaxHintQueue)
                {
                    for (var i = 0; i < hints.Count; i++)
                    {
                        _hints.Enqueue(hints[i]);
                    }
                    _hintCount = _hints.Count;
                    return;
                }
                _needsDbScan = true;
                if (_hints.Count > 0)
                {
                    _hints.Clear();
                    _hintCount = 0;
                }
            }
        }

        public void MarkNeedsDbScan()
        {
            lock (_stateLock)
            {
                _needsDbScan = true;
                if (_hints.Count > 0)
                {
                    _hints.Clear();
                    _hintCount = 0;
                }
            }
        }

        public void ResetForRestore()
        {
            Initialized = false;
            lock (_stateLock)
            {
                _needsDbScan = true;
                _hints.Clear();
                _hintCount = 0;
                _pendingHandedOff.Clear();
                _pendingHandedOffCount = 0;
            }
        }

        public bool TryTakeHints(int maxCount, out List<QueueOutboxItem>? items, out bool hasMore)
        {
            lock (_stateLock)
            {
                if (!Initialized || _needsDbScan)
                {
                    items = null;
                    hasMore = false;
                    return false;
                }
                if (_hints.Count == 0)
                {
                    items = null;
                    hasMore = false;
                    return true;
                }
                var take = Math.Min(maxCount, _hints.Count);
                items = new List<QueueOutboxItem>(take);
                for (var i = 0; i < take; i++)
                {
                    items.Add(_hints.Dequeue());
                }
                _hintCount = _hints.Count;
                hasMore = _hints.Count > 0;
                return true;
            }
        }

        public void MarkDbScanCleanIfUnchanged(long scannedDirtyVersion)
        {
            lock (_stateLock)
            {
                if (Volatile.Read(ref DirtyVersion) == scannedDirtyVersion && _hints.Count == 0)
                {
                    _needsDbScan = false;
                }
            }
        }

        public void RecordHandedOff(List<QueueOutboxAck> acks)
        {
            if (acks.Count == 0) { return; }
            lock (_stateLock)
            {
                for (var i = 0; i < acks.Count; i++)
                {
                    var ack = acks[i];
                    _pendingHandedOff[(ack.Id, ack.DispatchGen)] = ack;
                }
                _pendingHandedOffCount = _pendingHandedOff.Count;
            }
        }

        public void CancelHandedOff(string id, long dispatchGen)
        {
            if (_pendingHandedOffCount == 0) { return; }
            lock (_stateLock)
            {
                if (_pendingHandedOff.Remove((id, dispatchGen)))
                {
                    _pendingHandedOffCount = _pendingHandedOff.Count;
                }
            }
        }

        public List<QueueOutboxAck>? TakePendingHandedOff()
        {
            if (_pendingHandedOffCount == 0) { return null; }
            lock (_stateLock)
            {
                if (_pendingHandedOff.Count == 0) { return null; }
                var list = new List<QueueOutboxAck>(_pendingHandedOff.Count);
                foreach (var ack in _pendingHandedOff.Values)
                {
                    list.Add(ack);
                }
                _pendingHandedOff.Clear();
                _pendingHandedOffCount = 0;
                return list;
            }
        }

        public void RestorePendingHandedOff(List<QueueOutboxAck> acks)
        {
            if (acks.Count == 0) { return; }
            lock (_stateLock)
            {
                for (var i = 0; i < acks.Count; i++)
                {
                    var ack = acks[i];
                    _pendingHandedOff.TryAdd((ack.Id, ack.DispatchGen), ack);
                }
                _pendingHandedOffCount = _pendingHandedOff.Count;
            }
        }

        public Task WakeTask
        {
            get
            {
                lock (_wakeLock)
                {
                    return (_wakeTcs ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
                }
            }
        }

        public void PulseWake()
        {
            TaskCompletionSource? previous;
            lock (_wakeLock)
            {
                previous = _wakeTcs;
                _wakeTcs = null;
            }
            previous?.TrySetResult();
        }

        public async ValueTask ResetDeliverSubAsync()
        {
            var sub = Interlocked.Exchange(ref DeliverSub, null);
            if (sub is not null)
            {
                try
                {
                    await sub.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                }
            }
        }

        public void Dispose()
        {
            var sub = Interlocked.Exchange(ref DeliverSub, null);
            if (sub is not null)
            {
                _ = DisposeSubQuietlyAsync(sub);
            }
            OutboxGate.Dispose();
            ConsumerGate.Dispose();
            PullGate.Dispose();
            PulseWake();
        }

        private static async Task DisposeSubQuietlyAsync(INatsSub<byte[]> sub)
        {
            try
            {
                await sub.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
            }
        }
    }

    [LoggerMessage(7410, LogLevel.Warning, "Queue JetStream broker {Operation} failed ({ErrorKind})")]
    private static partial void LogBrokerWarning(ILogger logger, string operation, string errorKind);

    [LoggerMessage(7411, LogLevel.Warning, "Queue JetStream recovery sweep failed ({ErrorKind})")]
    private static partial void LogRecoveryFailed(ILogger logger, string errorKind);

    [LoggerMessage(7412, LogLevel.Information, "Queue JetStream recovered {Requeued} orphaned message(s) for queue {Queue}")]
    private static partial void LogOrphansRecovered(ILogger logger, int requeued, string queue);
}
