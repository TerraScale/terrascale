using System.Text.Json;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Rooms;

public sealed class AppRooms : IAppRooms, IDisposable
{
    private readonly RoomOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly RoomMetrics _metrics;
    private readonly Lock _gate = new();
    private readonly Dictionary<AppKey, AppEntry> _apps = new();
    private readonly Lock _rateGate = new();
    private readonly Dictionary<AppKey, RateWindow> _rates = new();
    private AppRoomRelay? _relay;
    private Action<AppKey, string, bool>? _interestChanged;
    private int _disposed;

    public AppRooms(TimeProvider timeProvider, RoomOptions? options = null, RoomMetrics? metrics = null)
    {
        ArgumentNullException.ThrowIfNull(timeProvider);
        _timeProvider = timeProvider;
        _options = options ?? new RoomOptions();
        _metrics = metrics ?? new RoomMetrics();
    }

    public RoomOptions Options => _options;
    public RoomMetrics Metrics => _metrics;

    internal void AttachRelay(AppRoomRelay? relay) => Volatile.Write(ref _relay, relay);

    internal void WhenInterestChanges(Action<AppKey, string, bool>? callback) =>
        Volatile.Write(ref _interestChanged, callback);

    public int RoomCount(AppKey key)
    {
        lock (_gate)
        {
            return _apps.TryGetValue(key, out var app) ? app.Rooms.Count : 0;
        }
    }

    public int ListenerCount(AppKey key, string room)
    {
        lock (_gate)
        {
            return _apps.TryGetValue(key, out var app) && app.Rooms.TryGetValue(room, out var entry)
                ? entry.Subscriptions.Count
                : 0;
        }
    }

    public IReadOnlyList<RoomTopic> GetActiveRooms()
    {
        lock (_gate)
        {
            if (_apps.Count == 0)
            {
                return [];
            }

            var topics = new List<RoomTopic>();
            foreach (var (key, app) in _apps)
            {
                foreach (var room in app.Rooms.Keys)
                {
                    topics.Add(new RoomTopic(key, room));
                }
            }

            return topics;
        }
    }

    public IDisposable Join(AppKey key, string room, IAppRoomListener listener) =>
        TryJoin(key, room, listener) switch
        {
            RoomJoined joined => joined.Subscription,
            RoomJoinRejected => NoopDisposable.Instance,
        };

    public RoomJoinOutcome TryJoin(AppKey key, string room, IAppRoomListener listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        if (Volatile.Read(ref _disposed) != 0)
        {
            _metrics.LocalJoinRejected();
            return new RoomJoinRejected(RoomRejectReason.Disposed, "The room registry is closed.");
        }

        if (!RoomValidation.IsValidAppKey(key))
        {
            _metrics.LocalJoinRejected();
            return new RoomJoinRejected(RoomRejectReason.InvalidApp, "The application key is invalid.");
        }

        if (!RoomValidation.IsValidRoomName(room))
        {
            _metrics.LocalJoinRejected();
            return new RoomJoinRejected(RoomRejectReason.InvalidRoom, "The room name is invalid.");
        }

        Subscription subscription;
        var becameActive = false;
        lock (_gate)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                _metrics.LocalJoinRejected();
                return new RoomJoinRejected(RoomRejectReason.Disposed, "The room registry is closed.");
            }

            if (!_apps.TryGetValue(key, out var app))
            {
                if (_options.MaxRoomsPerApp <= 0)
                {
                    _metrics.LocalJoinRejected();
                    return new RoomJoinRejected(RoomRejectReason.RoomLimitReached, "The room limit for this application has been reached.");
                }

                app = new AppEntry();
                _apps[key] = app;
            }

            if (!app.Rooms.TryGetValue(room, out var entry))
            {
                if (app.Rooms.Count >= _options.MaxRoomsPerApp)
                {
                    if (app.Rooms.Count == 0)
                    {
                        _apps.Remove(key);
                    }

                    _metrics.LocalJoinRejected();
                    return new RoomJoinRejected(RoomRejectReason.RoomLimitReached, "The room limit for this application has been reached.");
                }

                entry = new RoomEntry();
                app.Rooms[room] = entry;
                becameActive = true;
            }

            if (entry.Subscriptions.Count >= _options.MaxListenersPerRoom)
            {
                _metrics.LocalJoinRejected();
                return new RoomJoinRejected(RoomRejectReason.ListenerLimitReached, "The listener limit for this room has been reached.");
            }

            subscription = new Subscription(this, key, room, listener, _options.ListenerQueueCapacity, _metrics);
            subscription.Index = entry.Subscriptions.Count;
            entry.Subscriptions.Add(subscription);
            Volatile.Write(ref entry.Snapshot, null);
        }

        if (becameActive)
        {
            Volatile.Read(ref _interestChanged)?.Invoke(key, room, true);
        }

        return new RoomJoined(subscription);
    }

    public void Publish(AppKey key, AppRoomMessage message, IAppRoomListener? except = null)
    {
        _ = TryPublish(key, message, except);
    }

    public RoomPublishOutcome TryPublish(AppKey key, AppRoomMessage message, IAppRoomListener? except = null)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (Volatile.Read(ref _disposed) != 0)
        {
            return new RoomPublishRejected(RoomRejectReason.Disposed, "The room registry is closed.");
        }

        if (ValidateMessage(key, message) is { } rejected)
        {
            _metrics.LocalDroppedByLimit();
            return rejected;
        }

        if (!TryConsumeRateLimit(key))
        {
            _metrics.LocalDroppedByRate();
            return new RoomPublishRejected(RoomRejectReason.RateLimited, "The message rate limit for this application has been reached.");
        }

        var safeMessage = CloneMessage(message);
        var delivered = DispatchLocal(key, safeMessage, except, isRemote: false);
        _metrics.LocalPublished();
        Volatile.Read(ref _relay)?.EnqueuePublish(key, safeMessage);
        return new RoomPublished(delivered);
    }

    internal int DeliverRemote(AppKey key, AppRoomMessage message)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return 0;
        }

        if (ValidateMessage(key, message) is not null)
        {
            _metrics.RemoteRejectedInvalid();
            return 0;
        }

        var safeMessage = CloneMessage(message);
        return DispatchLocal(key, safeMessage, except: null, isRemote: true);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        List<Subscription> active = [];
        lock (_gate)
        {
            foreach (var app in _apps.Values)
            {
                foreach (var room in app.Rooms.Values)
                {
                    active.AddRange(room.Subscriptions);
                }
            }

            _apps.Clear();
        }

        for (var i = 0; i < active.Count; i++)
        {
            active[i].Cancel();
        }

        lock (_rateGate)
        {
            _rates.Clear();
        }
    }

    private RoomPublishRejected? ValidateMessage(AppKey key, AppRoomMessage message)
    {
        if (!RoomValidation.IsValidAppKey(key))
        {
            return new RoomPublishRejected(RoomRejectReason.InvalidApp, "The application key is invalid.");
        }

        if (!RoomValidation.IsValidRoomName(message.Room))
        {
            return new RoomPublishRejected(RoomRejectReason.InvalidRoom, "The room name is invalid.");
        }

        if (!RoomValidation.IsValidEventName(message.Name, _options.MaxEventNameLength))
        {
            return new RoomPublishRejected(RoomRejectReason.InvalidEvent, "The event name is invalid.");
        }

        var maxBytes = Math.Min(_options.MaxMessageBytes, AppPlatformLimits.MaxSocketMessageBytes);
        if (RoomValidation.MeasureMessageBytes(message.Data, message.Body, maxBytes) > maxBytes)
        {
            return new RoomPublishRejected(RoomRejectReason.MessageTooLarge, "The message exceeds the maximum allowed size.");
        }

        return null;
    }

    private bool TryConsumeRateLimit(AppKey key)
    {
        var limit = _options.MaxMessagesPerSecondPerApp;
        if (limit <= 0)
        {
            return false;
        }

        var now = _timeProvider.GetTimestamp();
        var windowTicks = _timeProvider.TimestampFrequency;
        lock (_rateGate)
        {
            if (!_rates.TryGetValue(key, out var window))
            {
                if (_rates.Count >= _options.MaxRateLimitApps)
                {
                    PruneExpiredRateWindows(now);
                    if (_rates.Count >= _options.MaxRateLimitApps)
                    {
                        return false;
                    }
                }

                _rates[key] = new RateWindow(now + windowTicks, 1);
                return true;
            }

            if (now >= window.ExpiresAt)
            {
                _rates[key] = new RateWindow(now + windowTicks, 1);
                return true;
            }

            if (window.Count >= limit)
            {
                return false;
            }

            _rates[key] = window with { Count = window.Count + 1 };
            return true;
        }
    }

    private void PruneExpiredRateWindows(long now)
    {
        List<AppKey>? expired = null;
        foreach (var (key, window) in _rates)
        {
            if (now >= window.ExpiresAt)
            {
                expired ??= [];
                expired.Add(key);
            }
        }

        if (expired is null)
        {
            return;
        }

        for (var i = 0; i < expired.Count; i++)
        {
            _rates.Remove(expired[i]);
        }
    }

    private int DispatchLocal(AppKey key, AppRoomMessage message, IAppRoomListener? except, bool isRemote)
    {
        Subscription[]? snapshot;
        lock (_gate)
        {
            if (!_apps.TryGetValue(key, out var app) || !app.Rooms.TryGetValue(message.Room, out var entry))
            {
                return 0;
            }

            snapshot = Volatile.Read(ref entry.Snapshot);
            if (snapshot is null)
            {
                snapshot = entry.Subscriptions.ToArray();
                Volatile.Write(ref entry.Snapshot, snapshot);
            }
        }

        var dispatched = 0;
        for (var i = 0; i < snapshot.Length; i++)
        {
            var sub = snapshot[i];
            if (except is not null && ReferenceEquals(sub.Listener, except))
            {
                continue;
            }

            if (sub.Enqueue(message))
            {
                dispatched++;
                if (isRemote)
                {
                    _metrics.RemoteDelivered();
                }
                else
                {
                    _metrics.LocalDelivered();
                }
            }
        }

        return dispatched;
    }

    private void RemoveSubscription(Subscription subscription)
    {
        var becameEmpty = false;
        lock (_gate)
        {
            if (!_apps.TryGetValue(subscription.Key, out var app)
                || !app.Rooms.TryGetValue(subscription.Room, out var entry))
            {
                return;
            }

            var index = subscription.Index;
            if (index < 0 || index >= entry.Subscriptions.Count || !ReferenceEquals(entry.Subscriptions[index], subscription))
            {
                return;
            }

            var lastIndex = entry.Subscriptions.Count - 1;
            if (index != lastIndex)
            {
                var moved = entry.Subscriptions[lastIndex];
                entry.Subscriptions[index] = moved;
                moved.Index = index;
            }

            entry.Subscriptions.RemoveAt(lastIndex);
            subscription.Index = -1;
            Volatile.Write(ref entry.Snapshot, null);

            if (entry.Subscriptions.Count == 0)
            {
                app.Rooms.Remove(subscription.Room);
                becameEmpty = true;
                if (app.Rooms.Count == 0)
                {
                    _apps.Remove(subscription.Key);
                }
            }
        }

        if (becameEmpty)
        {
            Volatile.Read(ref _interestChanged)?.Invoke(subscription.Key, subscription.Room, false);
        }
    }

    private static AppRoomMessage CloneMessage(AppRoomMessage message)
    {
        var data = message.Data.ValueKind == JsonValueKind.Undefined ? default : message.Data.Clone();
        var body = message.Body.IsEmpty ? ReadOnlyMemory<byte>.Empty : message.Body.ToArray();
        return new AppRoomMessage(message.Room, message.Name, data, body, message.Binary);
    }

    private readonly record struct RateWindow(long ExpiresAt, int Count);

    private sealed class AppEntry
    {
        public Dictionary<string, RoomEntry> Rooms { get; } = new(StringComparer.Ordinal);
    }

    private sealed class RoomEntry
    {
        public List<Subscription> Subscriptions { get; } = [];
        public Subscription[]? Snapshot;
    }

    private sealed class NoopDisposable : IDisposable
    {
        public static readonly NoopDisposable Instance = new();
        public void Dispose() { }
    }

    private sealed class Subscription(
        AppRooms owner,
        AppKey key,
        string room,
        IAppRoomListener listener,
        int capacity,
        RoomMetrics metrics) : IDisposable, IThreadPoolWorkItem
    {
        private readonly Lock _queueGate = new();
        private readonly Queue<AppRoomMessage> _queue = new(Math.Min(capacity, 8));
        private int _scheduled;
        private int _disposed;

        public AppKey Key { get; } = key;
        public string Room { get; } = room;
        public IAppRoomListener Listener { get; } = listener;
        public int Index { get; set; } = -1;

        public bool Enqueue(AppRoomMessage message)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return false;
            }

            var shouldSchedule = false;
            lock (_queueGate)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return false;
                }

                if (_queue.Count >= capacity)
                {
                    _queue.Dequeue();
                    metrics.LocalListenerDroppedOldest();
                }

                _queue.Enqueue(message);
                if (_scheduled == 0)
                {
                    _scheduled = 1;
                    shouldSchedule = true;
                }
            }

            if (shouldSchedule)
            {
                ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
            }

            return true;
        }

        public void Execute()
        {
            while (true)
            {
                AppRoomMessage next;
                lock (_queueGate)
                {
                    if (Volatile.Read(ref _disposed) != 0 || _queue.Count == 0)
                    {
                        _queue.Clear();
                        _scheduled = 0;
                        return;
                    }

                    next = _queue.Dequeue();
                }

                try
                {
                    Listener.Receive(next);
                }
                catch
                {
                    metrics.LocalListenerErrors();
                }
            }
        }

        public void Cancel()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            lock (_queueGate)
            {
                _queue.Clear();
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            lock (_queueGate)
            {
                _queue.Clear();
            }

            owner.RemoveSubscription(this);
        }
    }
}
