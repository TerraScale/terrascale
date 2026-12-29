using TerraScale.Engine.Query;
using TerraScale.Server.Features.Hosting.Data;
using TerraScale.Server.Features.Realtime;

namespace TerraScale.Server.Features.Hosting.Edge.Live;

public sealed partial class AppLiveWatchHub
{
    private sealed class RecentRing(int capacity)
    {
        private readonly Dictionary<OwnerKey, string> _owners = new();
        private readonly Queue<OwnerKey> _ownerOrder = new();

        public readonly RecentCommit[] Items = new RecentCommit[capacity];
        public int Start;
        public int Count;
        public long EvictedThroughTicks = long.MinValue;

        public void Add(RecentCommit commit)
        {
            if (Count < Items.Length)
            {
                Items[(Start + Count) % Items.Length] = commit;
                Count++;
                return;
            }

            EvictedThroughTicks = Items[Start].TimestampTicks;
            Items[Start] = commit;
            Start = (Start + 1) % Items.Length;
        }

        public void RememberTenantFields(string docId, ReadOnlyMemory<byte> payloadUtf8)
        {
            if (ReadTenantFieldValue(payloadUtf8, "tenant_id") is { Length: > 0 } tenantId)
            {
                RememberOwner(docId, "tenant_id", tenantId);
            }
        }

        public void RememberOwner(string docId, string field, string tenantId)
        {
            var key = new OwnerKey(docId, field);
            if (_owners.ContainsKey(key))
            {
                _owners[key] = tenantId;
                return;
            }

            while (_owners.Count >= MaxCachedDocOwners && _ownerOrder.TryDequeue(out var oldest))
            {
                _owners.Remove(oldest);
            }

            _owners[key] = tenantId;
            _ownerOrder.Enqueue(key);
        }

        public bool TryGetOwner(string docId, string field, out string tenantId) =>
            _owners.TryGetValue(new OwnerKey(docId, field), out tenantId!);
    }

    private sealed class WatchRegistration(
        AppLiveWatchHub owner,
        WatchTopic topic,
        string bindingName,
        string collection,
        FilterNode? where,
        AppRowScope? rowScope,
        IAppLiveWatchReceiver receiver) : IDisposable
    {
        private int _disposed;

        public WatchTopic Topic => topic;
        public string BindingName => bindingName;
        public string Collection => collection;
        public FilterNode? Where => where;
        public AppRowScope? RowScope => rowScope;
        public IAppLiveWatchReceiver Receiver => receiver;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.Detach(this);
            }
        }
    }

    private sealed class WatchTopic : IDisposable
    {
        private readonly AppLiveWatchHub _owner;
        private readonly Lock _lock = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly Dictionary<OwnerKey, string> _docOwners = new();
        private readonly Queue<OwnerKey> _docOwnerOrder = new();
        private WatchRegistration[] _registrations = [];
        private RealtimeSubscription? _subscription;
        private int _disposed;

        public WatchTopic(AppLiveWatchHub owner, TopicKey key, RealtimeSubscription subscription)
        {
            _owner = owner;
            Key = key;
            _subscription = subscription;
        }

        public TopicKey Key { get; }

        public void Start() => _ = Task.Run(DrainAsync);

        public void Add(WatchRegistration registration)
        {
            lock (_lock)
            {
                _registrations = [.. _registrations, registration];
            }
        }

        public int Remove(WatchRegistration registration)
        {
            lock (_lock)
            {
                var index = Array.IndexOf(_registrations, registration);
                if (index < 0)
                {
                    return _registrations.Length;
                }

                var next = new WatchRegistration[_registrations.Length - 1];
                Array.Copy(_registrations, 0, next, 0, index);
                Array.Copy(_registrations, index + 1, next, index, _registrations.Length - index - 1);
                _registrations = next;
                return next.Length;
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _cts.Cancel();
            Interlocked.Exchange(ref _subscription, null)?.Dispose();
            _cts.Dispose();
        }

        private async Task DrainAsync()
        {
            var ct = _cts.Token;
            while (!ct.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
            {
                var sub = Volatile.Read(ref _subscription);
                if (sub is null)
                {
                    return;
                }

                try
                {
                    while (!ct.IsCancellationRequested && await sub.WaitForChangesAsync(ct).ConfigureAwait(false))
                    {
                        while (sub.TryReadChange(out var payload))
                        {
                            DispatchChange(payload);
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    LogWatchDrainFailed(_owner._logger, Key.Collection, ex.GetType().Name);
                }

                if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0 || _owner._changeStreamHub.IsStopping)
                {
                    return;
                }

                var shouldResubscribe = sub.Overflowed
                    || sub.Termination is { EventType: RealtimeEventTypes.Overflow };
                Interlocked.CompareExchange(ref _subscription, null, sub);
                sub.Dispose();

                if (!shouldResubscribe)
                {
                    return;
                }

                DispatchOpaque();
                var reattached = _owner._changeStreamHub.SubscribeCollection(Key.EngineKey, Key.Collection, RealtimeSubscriberIdentity.DashboardFeed);
                switch (reattached)
                {
                    case RealtimeSubscription next:
                        if (Volatile.Read(ref _disposed) != 0 || ct.IsCancellationRequested)
                        {
                            next.Dispose();
                            return;
                        }

                        Volatile.Write(ref _subscription, next);
                        DispatchOpaque();
                        break;
                    case RealtimeCapacityExceeded:
                        try
                        {
                            await Task.Delay(TimeSpan.FromMilliseconds(250), _owner._timeProvider, ct).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            return;
                        }

                        break;
                }
            }
        }

        private void DispatchChange(RealtimeChangePayload payload)
        {
            WatchRegistration[] snapshot;
            lock (_lock)
            {
                snapshot = _registrations;
            }

            var isDelete = string.Equals(payload.EventType, RealtimeEventTypes.Delete, StringComparison.Ordinal);
            HashSet<string>? recordedFields = null;

            for (var i = 0; i < snapshot.Length; i++)
            {
                var reg = snapshot[i];
                if (reg.RowScope is { } rowScope)
                {
                    if (!isDelete)
                    {
                        if ((recordedFields ??= new HashSet<string>(StringComparer.Ordinal)).Add(rowScope.TenantField))
                        {
                            if (ReadTenantFieldValue(payload.SerializedUtf8, rowScope.TenantField) is { Length: > 0 } ownerTenant)
                            {
                                RememberDocOwner(payload.DocumentId, rowScope.TenantField, ownerTenant);
                            }
                        }

                        if (!AppRowScoping.MatchesTenantPayload(rowScope, payload.SerializedUtf8))
                        {
                            continue;
                        }
                    }
                    else
                    {
                        if (TryGetDocOwner(payload.DocumentId, rowScope.TenantField, out var ownerTenant))
                        {
                            if (!string.Equals(ownerTenant, rowScope.TenantId, StringComparison.Ordinal))
                            {
                                continue;
                            }
                        }
                        else
                        {
                            reg.Receiver.OnWatchOpaque(reg.BindingName, reg.Collection);
                            continue;
                        }
                    }
                }

                if (AppLiveFilter.MatchesChange(reg.Where, payload.EventType, payload.SerializedUtf8))
                {
                    reg.Receiver.OnWatchChange(reg.BindingName, reg.Collection, payload.DocumentId, payload.EventType);
                }
            }
        }

        private void RememberDocOwner(string docId, string tenantField, string tenantId)
        {
            var key = new OwnerKey(docId, tenantField);
            lock (_lock)
            {
                if (_docOwners.ContainsKey(key))
                {
                    _docOwners[key] = tenantId;
                    return;
                }

                while (_docOwners.Count >= MaxCachedDocOwners && _docOwnerOrder.TryDequeue(out var oldest))
                {
                    _docOwners.Remove(oldest);
                }

                _docOwners[key] = tenantId;
                _docOwnerOrder.Enqueue(key);
            }
        }

        private bool TryGetDocOwner(string docId, string tenantField, out string tenantId)
        {
            lock (_lock)
            {
                return _docOwners.TryGetValue(new OwnerKey(docId, tenantField), out tenantId!);
            }
        }

        private void DispatchOpaque()
        {
            WatchRegistration[] snapshot;
            lock (_lock)
            {
                snapshot = _registrations;
            }

            for (var i = 0; i < snapshot.Length; i++)
            {
                var reg = snapshot[i];
                reg.Receiver.OnWatchOpaque(reg.BindingName, reg.Collection);
            }
        }
    }

    [LoggerMessage(EventId = 8710, Level = LogLevel.Warning, Message = "Hosted app live watch drain failed for collection {Collection}: {ErrorType}")]
    private static partial void LogWatchDrainFailed(ILogger logger, string collection, string errorType);
}
