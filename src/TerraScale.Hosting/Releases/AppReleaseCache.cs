using System.Collections.Concurrent;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Replication;

namespace TerraScale.Hosting;

public sealed class AppReleaseCache : IDisposable
{
    private readonly AppReleaseStore _store;
    private readonly string _databaseKey;
    private readonly IDisposable _local;
    private readonly IDisposable _remote;
    private readonly IDisposable _restored;
    private readonly Lock _listenerLock = new();
    private readonly ConcurrentDictionary<string, CacheSlot> _entries = new(StringComparer.Ordinal);
    private Action<AppReleaseChanged>[] _listeners = [];
    private int _disposed;

    public AppReleaseCache(AppReleaseStore store, DocumentEngine engine, HostingDatabase database)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentNullException.ThrowIfNull(database);
        _store = store;
        _databaseKey = database.DatabaseKey;
        _local = engine.AddLocalCommitListener(OnCommitted);
        _remote = engine.AddRemoteApplyListener(OnCommitted);
        _restored = engine.AddDatabaseRestoredListener(OnRestored);
    }

    public IDisposable Subscribe(Action<AppReleaseChanged> listener)
    {
        ArgumentNullException.ThrowIfNull(listener);
        lock (_listenerLock)
        {
            _listeners = [.. _listeners, listener];
        }
        return new Subscription(this, listener);
    }

    public bool TryGetCached(AppKey key, out AppReleaseLookupEntry? entry)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (_entries.TryGetValue(key.Id, out var slot) && slot.Entry is { } current)
        {
            entry = current;
            return true;
        }
        entry = null;
        return false;
    }

    public async ValueTask<AppReleaseLookupResult> GetCurrentAsync(AppKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        var slot = _entries.GetOrAdd(key.Id, static _ => new CacheSlot());
        if (Volatile.Read(ref slot.Entry) is { } cached)
        {
            return cached;
        }

        var generation = Volatile.Read(ref slot.Generation);
        var loaded = await _store.GetAsync(key, cancellationToken).ConfigureAwait(false);
        return loaded switch
        {
            AppReleaseAppRecord record => StoreAndReturn(slot, generation, new AppReleaseLookupEntry(key, record.Releases[0], record.UpdatedAt)),
            HostingError error => error,
        };
    }

    public void Invalidate(AppKey key, string version = "")
    {
        ArgumentNullException.ThrowIfNull(key);
        DropEntry(key.Id);
        RaiseChanged(new AppReleaseChanged(key, version));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _local.Dispose();
        _remote.Dispose();
        _restored.Dispose();
        _entries.Clear();
    }

    private static AppReleaseLookupEntry StoreAndReturn(CacheSlot slot, long observedGeneration, AppReleaseLookupEntry entry)
    {
        lock (slot.Gate)
        {
            if (slot.Generation == observedGeneration)
            {
                slot.Entry = entry;
            }
        }
        return entry;
    }

    private void DropEntry(string appId)
    {
        if (_entries.TryGetValue(appId, out var slot))
        {
            lock (slot.Gate)
            {
                slot.Generation++;
                slot.Entry = null;
            }
        }
    }

    private void DropAll()
    {
        foreach (var slot in _entries.Values)
        {
            lock (slot.Gate)
            {
                slot.Generation++;
                slot.Entry = null;
            }
        }
    }

    private void OnCommitted(CommittedOpBatch batch)
    {
        if (!string.Equals(batch.DatabaseKey, _databaseKey, StringComparison.Ordinal))
        {
            return;
        }

        for (var i = 0; i < batch.Entries.Count; i++)
        {
            var entry = batch.Entries[i];
            if (string.Equals(entry.Collection, CommittedOpBatch.CollectionInvalidated, StringComparison.Ordinal))
            {
                DropAll();
                continue;
            }

            if (!string.Equals(entry.Collection, HostingSchema.Apps, StringComparison.Ordinal))
            {
                continue;
            }

            if (string.IsNullOrEmpty(entry.DocId))
            {
                DropAll();
                continue;
            }

            DropEntry(entry.DocId);
            if (TryParseAppKey(entry.DocId) is { } key)
            {
                var version = entry.Kind == OpLogKinds.DocumentDelete ? string.Empty : TryReadActiveVersion(entry.Payload);
                RaiseChanged(new AppReleaseChanged(key, version));
            }
        }
    }

    private void OnRestored(DatabaseRestoredEvent restored)
    {
        if (string.Equals(restored.DatabaseKey, _databaseKey, StringComparison.Ordinal))
        {
            DropAll();
        }
    }

    private void RaiseChanged(AppReleaseChanged change)
    {
        var listeners = Volatile.Read(ref _listeners);
        for (var i = 0; i < listeners.Length; i++)
        {
            try
            {
                listeners[i](change);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
            }
        }
    }

    private void Unsubscribe(Action<AppReleaseChanged> listener)
    {
        lock (_listenerLock)
        {
            var index = Array.IndexOf(_listeners, listener);
            if (index < 0)
            {
                return;
            }

            var next = new Action<AppReleaseChanged>[_listeners.Length - 1];
            Array.Copy(_listeners, 0, next, 0, index);
            Array.Copy(_listeners, index + 1, next, index, _listeners.Length - index - 1);
            _listeners = next;
        }
    }

    private static AppKey? TryParseAppKey(string docId)
    {
        var separator = docId.IndexOf('_');
        if (separator <= 0 || separator >= docId.Length - 1)
        {
            return null;
        }

        var projectId = docId[..separator];
        var name = docId[(separator + 1)..];
        return AppOrigins.IsValidProjectId(projectId) && AppOrigins.IsValidName(name)
            ? new AppKey(projectId, name)
            : null;
    }

    private static string TryReadActiveVersion(string? payload)
    {
        if (string.IsNullOrEmpty(payload))
        {
            return string.Empty;
        }

        try
        {
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return string.Empty;
            }

            if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object)
            {
                root = data;
            }

            if (!root.TryGetProperty("releases", out var releases) || releases.ValueKind != JsonValueKind.Array || releases.GetArrayLength() == 0)
            {
                return string.Empty;
            }

            var first = releases[0];
            return first.ValueKind == JsonValueKind.Object
                && first.TryGetProperty("version", out var version)
                && version.ValueKind == JsonValueKind.String
                && version.GetString() is { } text
                && AppOrigins.IsValidVersion(text)
                    ? text
                    : string.Empty;
        }
        catch (JsonException)
        {
            return string.Empty;
        }
    }

    private sealed class CacheSlot
    {
        public readonly Lock Gate = new();
        public long Generation;
        public AppReleaseLookupEntry? Entry;
    }

    private sealed class Subscription(AppReleaseCache owner, Action<AppReleaseChanged> listener) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.Unsubscribe(listener);
            }
        }
    }
}
