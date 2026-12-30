using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Background;

internal sealed record BackgroundAppEntry(
    BackgroundAppSnapshot Snapshot,
    IReadOnlyList<BackgroundQueueTarget> Queues);

internal sealed class BackgroundAppRegistry
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, BackgroundAppEntry> _activeApps = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _generations = new(StringComparer.Ordinal);
    private readonly HashSet<MissingExportKey> _reportedMissing = [];
    private readonly HashSet<MissingExportKey> _pausedMissing = [];
    private Dictionary<string, BackgroundQueueTarget[]> _queuesByEngineKey = new(StringComparer.Ordinal);
    private BackgroundQueueTarget[] _allQueues = [];
    private int _queueCount;

    private readonly record struct MissingExportKey(string AppId, string Version, string Export);

    public event Action<AppKey, BackgroundAppSnapshot?, BackgroundAppSnapshot?>? AppChanged;

    public int ActiveAppCount
    {
        get
        {
            lock (_gate)
            {
                return _activeApps.Count;
            }
        }
    }

    public int QueueCount => Volatile.Read(ref _queueCount);

    public BackgroundQueueTarget[] AllQueues => Volatile.Read(ref _allQueues);

    public bool TryGetQueuesForDatabase(string engineKey, out BackgroundQueueTarget[] targets) =>
        Volatile.Read(ref _queuesByEngineKey).TryGetValue(engineKey, out targets!);

    public bool HasAnyQueueDatabase => Volatile.Read(ref _queuesByEngineKey).Count > 0;

    public BackgroundAppSnapshot? GetApp(string appId)
    {
        lock (_gate)
        {
            return _activeApps.TryGetValue(appId, out var entry) ? entry.Snapshot : null;
        }
    }

    public IReadOnlyList<BackgroundAppSnapshot> GetAllApps()
    {
        lock (_gate)
        {
            if (_activeApps.Count == 0)
            {
                return [];
            }

            var result = new BackgroundAppSnapshot[_activeApps.Count];
            var i = 0;
            foreach (var entry in _activeApps.Values)
            {
                result[i++] = entry.Snapshot;
            }

            return result;
        }
    }

    public long NextGeneration(string appId)
    {
        lock (_gate)
        {
            var next = _generations.GetValueOrDefault(appId) + 1;
            _generations[appId] = next;
            return next;
        }
    }

    public bool ApplySnapshot(long generation, BackgroundAppSnapshot snapshot, IReadOnlyList<BackgroundQueueTarget> queues)
    {
        var hasTriggers = snapshot.Manifest.Crons.Count > 0 || queues.Count > 0;
        BackgroundAppSnapshot? previous;
        BackgroundAppSnapshot? current;

        lock (_gate)
        {
            if (_generations.TryGetValue(snapshot.Key.Id, out var currentGen) && generation < currentGen)
            {
                return false;
            }

            _generations[snapshot.Key.Id] = generation;
            previous = _activeApps.TryGetValue(snapshot.Key.Id, out var existing) ? existing.Snapshot : null;

            if (previous is not null && !string.Equals(previous.Version, snapshot.Version, StringComparison.Ordinal))
            {
                ClearMissingLocked(snapshot.Key.Id);
            }

            if (hasTriggers)
            {
                _activeApps[snapshot.Key.Id] = new BackgroundAppEntry(snapshot, queues);
                current = snapshot;
            }
            else
            {
                _activeApps.Remove(snapshot.Key.Id);
                ClearMissingLocked(snapshot.Key.Id);
                current = null;
            }

            RebuildQueueIndexLocked();
        }

        AppChanged?.Invoke(snapshot.Key, previous, current);
        return true;
    }

    public bool Remove(long generation, AppKey key)
    {
        BackgroundAppSnapshot? previous;
        lock (_gate)
        {
            if (_generations.TryGetValue(key.Id, out var currentGen) && generation < currentGen)
            {
                return false;
            }

            _generations[key.Id] = generation;
            ClearMissingLocked(key.Id);
            if (!_activeApps.Remove(key.Id, out var existing))
            {
                return false;
            }

            previous = existing.Snapshot;
            RebuildQueueIndexLocked();
        }

        AppChanged?.Invoke(key, previous, null);
        return true;
    }

    public void ReplaceAll(IReadOnlyList<(BackgroundAppSnapshot Snapshot, IReadOnlyList<BackgroundQueueTarget> Queues)> items)
    {
        var changes = new List<(AppKey Key, BackgroundAppSnapshot? Prev, BackgroundAppSnapshot? Next)>();
        lock (_gate)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < items.Count; i++)
            {
                var (snapshot, queues) = items[i];
                if (snapshot.Manifest.Crons.Count == 0 && queues.Count == 0)
                {
                    continue;
                }

                seen.Add(snapshot.Key.Id);
                var prev = _activeApps.TryGetValue(snapshot.Key.Id, out var existing) ? existing.Snapshot : null;
                if (prev is not null && !string.Equals(prev.Version, snapshot.Version, StringComparison.Ordinal))
                {
                    ClearMissingLocked(snapshot.Key.Id);
                }

                _activeApps[snapshot.Key.Id] = new BackgroundAppEntry(snapshot, queues);
                _generations[snapshot.Key.Id] = _generations.GetValueOrDefault(snapshot.Key.Id) + 1;
                changes.Add((snapshot.Key, prev, snapshot));
            }

            var removed = new List<BackgroundAppSnapshot>();
            foreach (var (appId, entry) in _activeApps)
            {
                if (!seen.Contains(appId))
                {
                    removed.Add(entry.Snapshot);
                }
            }

            for (var i = 0; i < removed.Count; i++)
            {
                var snap = removed[i];
                _activeApps.Remove(snap.Key.Id);
                ClearMissingLocked(snap.Key.Id);
                _generations[snap.Key.Id] = _generations.GetValueOrDefault(snap.Key.Id) + 1;
                changes.Add((snap.Key, snap, null));
            }

            RebuildQueueIndexLocked();
        }

        for (var i = 0; i < changes.Count; i++)
        {
            var (key, prev, next) = changes[i];
            AppChanged?.Invoke(key, prev, next);
        }
    }

    public bool TryMarkMissingExportReported(string appId, string version, string exportName, bool pauseTrigger)
    {
        var key = new MissingExportKey(appId, version, exportName);
        lock (_gate)
        {
            if (pauseTrigger)
            {
                _pausedMissing.Add(key);
            }

            return _reportedMissing.Add(key);
        }
    }

    public bool IsExportPaused(string appId, string version, string exportName)
    {
        var key = new MissingExportKey(appId, version, exportName);
        lock (_gate)
        {
            return _pausedMissing.Contains(key);
        }
    }

    private void ClearMissingLocked(string appId)
    {
        _reportedMissing.RemoveWhere(k => string.Equals(k.AppId, appId, StringComparison.Ordinal));
        _pausedMissing.RemoveWhere(k => string.Equals(k.AppId, appId, StringComparison.Ordinal));
    }

    private void RebuildQueueIndexLocked()
    {
        var map = new Dictionary<string, List<BackgroundQueueTarget>>(StringComparer.Ordinal);
        var all = new List<BackgroundQueueTarget>();

        foreach (var entry in _activeApps.Values)
        {
            for (var i = 0; i < entry.Queues.Count; i++)
            {
                var target = entry.Queues[i];
                all.Add(target);
                if (!map.TryGetValue(target.EngineKey, out var list))
                {
                    list = [];
                    map[target.EngineKey] = list;
                }

                list.Add(target);
            }
        }

        var frozen = new Dictionary<string, BackgroundQueueTarget[]>(map.Count, StringComparer.Ordinal);
        foreach (var (engineKey, list) in map)
        {
            frozen[engineKey] = [.. list];
        }

        Volatile.Write(ref _queuesByEngineKey, frozen);
        Volatile.Write(ref _allQueues, [.. all]);
        Volatile.Write(ref _queueCount, all.Count);
    }
}
