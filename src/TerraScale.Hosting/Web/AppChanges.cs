using System.Threading.Channels;
using TerraScale.Engine;
using TerraScale.Engine.Replication;

namespace TerraScale.Hosting;

public sealed class AppChanges : IDisposable
{
    private const int MaxPerApp = 256;
    private const int MaxSubscribers = 4096;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, HashSet<AppSubscription>> _subscriptions = new(StringComparer.Ordinal);
    private readonly AsyncLocal<Guid> _submittingView = new();
    private readonly string _databaseKey;
    private readonly IDisposable _local;
    private readonly IDisposable _remote;
    private readonly IDisposable _restored;
    private int _count;
    private bool _disposed;

    public AppChanges(DocumentEngine engine, HostingDatabase database)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(database);
        _databaseKey = database.DatabaseKey;
        _local = engine.AddLocalCommitListener(OnCommitted);
        _remote = engine.AddRemoteApplyListener(OnCommitted);
        _restored = engine.AddDatabaseRestoredListener(OnRestored);
    }

    internal IDisposable BeginSubmission(Guid view)
    {
        var previous = _submittingView.Value;
        _submittingView.Value = view;
        return new Submission(_submittingView, previous);
    }

    private sealed class Submission(AsyncLocal<Guid> current, Guid previous) : IDisposable
    {
        public void Dispose() => current.Value = previous;
    }

    public AppSubscription? Subscribe(AppKey key, Guid view = default)
    {
        ArgumentNullException.ThrowIfNull(key);
        var id = key.Id;
        lock (_gate)
        {
            if (_disposed || _count >= MaxSubscribers)
            {
                return null;
            }

            if (!_subscriptions.TryGetValue(id, out var group))
            {
                group = [];
                _subscriptions.Add(id, group);
            }
            else if (group.Count >= MaxPerApp)
            {
                return null;
            }

            var subscription = new AppSubscription(this, id, view);
            group.Add(subscription);
            _count++;
            return subscription;
        }
    }

    public void Publish(AppKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        Publish(key.Id);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _local.Dispose();
            _remote.Dispose();
            _restored.Dispose();
            foreach (var group in _subscriptions.Values)
            {
                foreach (var subscription in group)
                {
                    subscription.Complete();
                }
            }

            _subscriptions.Clear();
            _count = 0;
        }
    }

    internal void Unsubscribe(AppSubscription subscription)
    {
        lock (_gate)
        {
            if (_subscriptions.TryGetValue(subscription.Id, out var group) && group.Remove(subscription))
            {
                _count--;
                if (group.Count == 0)
                {
                    _subscriptions.Remove(subscription.Id);
                }

                subscription.Complete();
            }
        }
    }

    private void OnCommitted(CommittedOpBatch batch)
    {
        if (!string.Equals(batch.DatabaseKey, _databaseKey, StringComparison.Ordinal))
        {
            PublishDatabase(batch.DatabaseKey);
            return;
        }

        for (var i = 0; i < batch.Entries.Count; i++)
        {
            var entry = batch.Entries[i];
            if (entry.Collection is HostingSchema.Apps or HostingSchema.State && entry.DocId is { } id)
            {
                if (entry.Collection == HostingSchema.State)
                {
                    var partitioned = id.Length > 65 && id[^65] == '_';
                    Publish(partitioned ? id[..^65] : id, partitioned ? id : null, _submittingView.Value, release: false);
                }
                else
                {
                    Publish(id);
                }
            }
        }
    }

    private void Publish(string id, string? stateId = null, Guid origin = default, bool release = true)
    {
        lock (_gate)
        {
            if (_subscriptions.TryGetValue(id, out var group))
            {
                Notify(group, stateId, origin, release);
            }
        }
    }

    private void OnRestored(DatabaseRestoredEvent restored)
    {
        if (!string.Equals(restored.DatabaseKey, _databaseKey, StringComparison.Ordinal))
        {
            PublishDatabase(restored.DatabaseKey);
            return;
        }

        lock (_gate)
        {
            foreach (var group in _subscriptions.Values)
            {
                Notify(group);
            }
        }
    }

    private void PublishDatabase(string databaseKey)
    {
        lock (_gate)
        {
            foreach (var group in _subscriptions.Values)
            {
                foreach (var subscription in group)
                {
                    if (!subscription.ReleaseOnly && (subscription.DatabaseKey is null || subscription.DatabaseKey == databaseKey))
                    {
                        subscription.Notify();
                    }
                }
            }
        }
    }

    private static void Notify(HashSet<AppSubscription> group, string? stateId = null, Guid origin = default, bool release = true)
    {
        foreach (var subscription in group)
        {
            if ((release || !subscription.ReleaseOnly)
                && (origin == Guid.Empty || subscription.View != origin)
                && (stateId is null || subscription.StateId is null || subscription.StateId == stateId))
            {
                subscription.Notify();
            }
        }
    }
}

public sealed class AppSubscription : IDisposable
{
    private readonly Channel<bool> _changes = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropWrite,
        SingleReader = true,
        SingleWriter = true,
        AllowSynchronousContinuations = false,
    });
    private AppChanges? _owner;
    private string? _stateId;
    private string? _databaseKey;
    private volatile bool _releaseOnly;

    internal bool ReleaseOnly
    {
        get => _releaseOnly;
        set => _releaseOnly = value;
    }

    internal string? DatabaseKey
    {
        get => Volatile.Read(ref _databaseKey);
        set => Volatile.Write(ref _databaseKey, value);
    }

    internal string? StateId
    {
        get => Volatile.Read(ref _stateId);
        set => Volatile.Write(ref _stateId, value);
    }

    internal AppSubscription(AppChanges owner, string id, Guid view)
    {
        Id = id;
        View = view;
        _owner = owner;
    }

    public ChannelReader<bool> Reader => _changes.Reader;

    internal string Id { get; }
    internal Guid View { get; }

    public void Dispose() => Volatile.Read(ref _owner)?.Unsubscribe(this);

    internal void Notify() => _changes.Writer.TryWrite(true);

    internal void Complete()
    {
        _changes.Writer.TryComplete();
        Volatile.Write(ref _owner, null);
    }
}
