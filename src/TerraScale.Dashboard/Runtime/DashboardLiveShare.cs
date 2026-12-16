using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;

namespace TerraScale.Dashboard.Runtime;

public readonly record struct DashboardLiveLimitReached(int MaxStreams);

public readonly record struct DashboardLiveUnavailable(string Reason);

public readonly union DashboardLiveShareOutcome(DashboardLiveLease, DashboardLiveLimitReached, DashboardLiveUnavailable);

public sealed partial class DashboardLiveShare(IDashboardLiveSource source, TimeProvider timeProvider, ILogger<DashboardLiveShare> logger)
{
    public const int MaxStreamsPerUser = 16;

    public static readonly TimeSpan Handoff = TimeSpan.FromSeconds(10);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, UserShare> _users = new(StringComparer.Ordinal);
    private readonly string _instance = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));

    public DashboardLiveShareOutcome Acquire(string userId, string? projectId, bool includeProjectDocuments, Action<DashboardLiveEvent> onEvent)
    {
        ArgumentException.ThrowIfNullOrEmpty(userId);
        ArgumentNullException.ThrowIfNull(onEvent);
        var topicKey = new TopicKey(projectId, includeProjectDocuments);
        List<SharedTopic> evicted = [];
        DashboardLiveShareOutcome outcome;
        lock (_gate)
        {
            var user = _users.TryGetValue(userId, out var existing) ? existing : new UserShare(userId);
            if (user.Streams >= MaxStreamsPerUser)
            {
                return new DashboardLiveLimitReached(MaxStreamsPerUser);
            }

            outcome = user.Topics.TryGetValue(topicKey.Value, out var shared)
                ? Lease(user, shared, onEvent)
                : Open(user, topicKey) switch
                {
                    SharedTopic opened => Lease(user, Track(user, opened, evicted), onEvent),
                    DashboardLiveUnavailable unavailable => unavailable,
                };
        }

        foreach (var lingering in evicted)
        {
            lingering.Close();
        }

        return outcome;
    }

    private DashboardLiveLease Lease(UserShare user, SharedTopic topic, Action<DashboardLiveEvent> onEvent)
    {
        var lease = new DashboardLiveLease(this, topic, onEvent);
        topic.Attach(lease);
        user.Streams++;
        _users[user.UserId] = user;
        return lease;
    }

    private static SharedTopic Track(UserShare user, SharedTopic topic, List<SharedTopic> evicted)
    {
        if (user.Topics.Count >= MaxStreamsPerUser)
        {
            foreach (var (lingeringKey, lingering) in user.Topics.Where(static pair => pair.Value.Refs == 0).ToArray())
            {
                user.Topics.Remove(lingeringKey);
                evicted.Add(lingering);
            }
        }

        user.Topics[topic.Key] = topic;
        return topic;
    }

    private TopicOutcome Open(UserShare user, TopicKey topicKey)
    {
        var topic = new SharedTopic(user, topicKey.Value, timeProvider.GetTimestamp(), timeProvider);
        DashboardLiveSubscribeOutcome subscribed;
        try
        {
            subscribed = source.Subscribe(
                topicKey.ProjectId,
                user.UserId,
                includeProjectDocuments: topicKey.IncludeProjectDocuments,
                onEvent: topic.Dispatch);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LogSubscribeFailed(logger, ex);
            return new DashboardLiveUnavailable("the live event source failed to open");
        }

        return subscribed switch
        {
            IDisposable subscription => topic.Bind(subscription),
            DashboardLiveRefused refused => new DashboardLiveUnavailable(refused.Reason),
        };
    }

    [LoggerMessage(EventId = 7311, Level = LogLevel.Error, Message = "Dashboard live source failed to subscribe; the stream renders once without live updates")]
    private static partial void LogSubscribeFailed(ILogger logger, Exception exception);

    private readonly union TopicOutcome(SharedTopic, DashboardLiveUnavailable);

    private readonly struct TopicKey
    {
        public TopicKey(string? projectId, bool includeProjectDocuments)
        {
            ProjectId = projectId is { Length: > 0 } ? projectId : null;
            IncludeProjectDocuments = includeProjectDocuments;
            Value = $"{ProjectId}\u001f{(includeProjectDocuments ? 'd' : 'w')}";
        }

        public string? ProjectId { get; }

        public bool IncludeProjectDocuments { get; }

        public string Value { get; }
    }

    public string RenderMark() =>
        string.Create(CultureInfo.InvariantCulture, $"{_instance}.{timeProvider.GetTimestamp()}");

    public string? Prime(string userId, string? projectId, bool includeProjectDocuments)
    {
        ArgumentException.ThrowIfNullOrEmpty(userId);
        var topicKey = new TopicKey(projectId, includeProjectDocuments);
        List<SharedTopic> evicted = [];
        var primed = false;
        lock (_gate)
        {
            var user = _users.TryGetValue(userId, out var existing) ? existing : new UserShare(userId);
            if (user.Topics.ContainsKey(topicKey.Value))
            {
                primed = true;
            }
            else if (user.Streams < MaxStreamsPerUser)
            {
                var opened = Open(user, topicKey);
                if (opened is SharedTopic topic)
                {
                    Track(user, topic, evicted);
                    _users[user.UserId] = user;
                    StartLinger(topic);
                    primed = true;
                }
            }
        }

        foreach (var lingering in evicted)
        {
            lingering.Close();
        }

        return primed ? RenderMark() : null;
    }

    public bool RenderedSince(string? mark, DashboardLiveLease lease)
    {
        ArgumentNullException.ThrowIfNull(lease);
        return RenderedRecently(mark, Handoff, out var renderedAt) && lease.Topic.QuietSince(renderedAt);
    }

    internal bool RenderedRecently(string? mark, TimeSpan interval, out long renderedAt)
    {
        renderedAt = 0;
        if (mark is not { Length: > 0 } || mark.Split('.') is not [var instance, var stamp]
            || !string.Equals(instance, _instance, StringComparison.Ordinal)
            || !long.TryParse(stamp, NumberStyles.None, CultureInfo.InvariantCulture, out renderedAt))
        {
            return false;
        }

        var age = timeProvider.GetElapsedTime(renderedAt);
        return age >= TimeSpan.Zero && age <= interval;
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
                StartLinger(topic);
            }
        }
    }

    private void StartLinger(SharedTopic topic) =>
        topic.Linger = timeProvider.CreateTimer(_ => Expire(topic), null, Handoff, Timeout.InfiniteTimeSpan);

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

        public IDisposable? Subscription { get; private set; }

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

        public SharedTopic Bind(IDisposable subscription)
        {
            Subscription = subscription;
            return this;
        }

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
