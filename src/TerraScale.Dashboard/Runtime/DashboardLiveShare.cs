using System.Globalization;
using System.Security.Cryptography;

namespace TerraScale.Dashboard.Runtime;

public readonly record struct DashboardLiveLimitReached(int MaxStreams);

public readonly union DashboardLiveShareOutcome(DashboardLiveLease, DashboardLiveLimitReached);

public sealed class DashboardLiveShare(IDashboardLiveSource source, TimeProvider timeProvider)
{
    public const int MaxStreamsPerUser = 16;

    public static readonly TimeSpan Handoff = TimeSpan.FromSeconds(10);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, UserShare> _users = new(StringComparer.Ordinal);
    private readonly string _instance = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));

    public DashboardLiveShareOutcome Acquire(string userId, string? projectId, Action<DashboardLiveEvent> onEvent)
    {
        ArgumentException.ThrowIfNullOrEmpty(userId);
        ArgumentNullException.ThrowIfNull(onEvent);
        var key = projectId is { Length: > 0 } ? projectId : string.Empty;
        List<SharedTopic> evicted = [];
        DashboardLiveLease lease;
        lock (_gate)
        {
            if (!_users.TryGetValue(userId, out var user))
            {
                user = new UserShare(userId);
                _users[userId] = user;
            }

            if (user.Streams >= MaxStreamsPerUser)
            {
                return new DashboardLiveLimitReached(MaxStreamsPerUser);
            }

            if (!user.Topics.TryGetValue(key, out var topic))
            {
                if (user.Topics.Count >= MaxStreamsPerUser)
                {
                    foreach (var (lingeringKey, lingering) in user.Topics.Where(static pair => pair.Value.Refs == 0).ToArray())
                    {
                        user.Topics.Remove(lingeringKey);
                        evicted.Add(lingering);
                    }
                }

                topic = new SharedTopic(user, key, timeProvider.GetTimestamp(), timeProvider);
                topic.Subscription = source.Subscribe(key.Length > 0 ? key : null, userId, topic.Dispatch);
                user.Topics[key] = topic;
            }

            lease = new DashboardLiveLease(this, topic, onEvent);
            topic.Attach(lease);
            user.Streams++;
        }

        foreach (var lingering in evicted)
        {
            lingering.Close();
        }

        return lease;
    }

    public string RenderMark() =>
        string.Create(CultureInfo.InvariantCulture, $"{_instance}.{timeProvider.GetTimestamp()}");

    public bool RenderedSince(string? mark, DashboardLiveLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        if (mark is not { Length: > 0 } || mark.Split('.') is not [var instance, var stamp]
            || !string.Equals(instance, _instance, StringComparison.Ordinal)
            || !long.TryParse(stamp, NumberStyles.None, CultureInfo.InvariantCulture, out var renderedAt))
        {
            return false;
        }

        var age = timeProvider.GetElapsedTime(renderedAt);
        return age >= TimeSpan.Zero && age <= Handoff && lease.Topic.QuietSince(renderedAt);
    }

    internal void Release(DashboardLiveLease lease)
    {
        var topic = lease.Topic;
        lock (_gate)
        {
            topic.Detach(lease);
            topic.Owner.Streams--;
            if (topic.Refs == 0)
            {
                topic.Linger = timeProvider.CreateTimer(_ => Expire(topic), null, Handoff, Timeout.InfiniteTimeSpan);
            }
        }
    }

    private void Expire(SharedTopic topic)
    {
        lock (_gate)
        {
            if (topic.Refs > 0)
            {
                return;
            }

            var user = topic.Owner;
            if (user.Topics.TryGetValue(topic.Key, out var current) && ReferenceEquals(current, topic))
            {
                user.Topics.Remove(topic.Key);
            }

            if (user.Topics.Count == 0 && user.Streams == 0 && _users.TryGetValue(user.UserId, out var mapped) && ReferenceEquals(mapped, user))
            {
                _users.Remove(user.UserId);
            }
        }

        topic.Close();
    }

    internal sealed class UserShare(string userId)
    {
        public string UserId { get; } = userId;

        public Dictionary<string, SharedTopic> Topics { get; } = new(StringComparer.Ordinal);

        public int Streams { get; set; }
    }

    internal sealed class SharedTopic(UserShare owner, string key, long createdAt, TimeProvider timeProvider)
    {
        private DashboardLiveLease[] _listeners = [];
        private long _lastEventAt;
        private int _closed;

        public UserShare Owner { get; } = owner;

        public string Key { get; } = key;

        public IDisposable? Subscription { get; set; }

        public ITimer? Linger { get; set; }

        public int Refs => _listeners.Length;

        public void Attach(DashboardLiveLease lease)
        {
            Linger?.Dispose();
            Linger = null;
            Volatile.Write(ref _listeners, [.. _listeners, lease]);
        }

        public void Detach(DashboardLiveLease lease) =>
            Volatile.Write(ref _listeners, [.. _listeners.Where(existing => !ReferenceEquals(existing, lease))]);

        public bool QuietSince(long timestamp) => createdAt <= timestamp && Volatile.Read(ref _lastEventAt) < timestamp;

        public void Dispatch(DashboardLiveEvent live)
        {
            Volatile.Write(ref _lastEventAt, timeProvider.GetTimestamp());
            foreach (var listener in Volatile.Read(ref _listeners))
            {
                listener.Deliver(live);
            }
        }

        public void Close()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0)
            {
                return;
            }

            Linger?.Dispose();
            Subscription?.Dispose();
        }
    }
}

public sealed class DashboardLiveLease : IDisposable
{
    private readonly DashboardLiveShare _owner;
    private readonly Action<DashboardLiveEvent> _onEvent;
    private int _released;

    internal DashboardLiveLease(DashboardLiveShare owner, DashboardLiveShare.SharedTopic topic, Action<DashboardLiveEvent> onEvent)
    {
        _owner = owner;
        _onEvent = onEvent;
        Topic = topic;
    }

    internal DashboardLiveShare.SharedTopic Topic { get; }

    internal void Deliver(DashboardLiveEvent live)
    {
        if (Volatile.Read(ref _released) == 0)
        {
            _onEvent(live);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _released, 1) == 0)
        {
            _owner.Release(this);
        }
    }
}
