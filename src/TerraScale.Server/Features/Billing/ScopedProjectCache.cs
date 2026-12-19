using System.Collections.Concurrent;

namespace TerraScale.Server.Features.Billing;

internal readonly record struct ScopedLoadTicket(long GlobalEpoch, long StartSeq, IReadOnlyList<string> ProjectIds);

internal sealed class ScopedProjectCache<TValue>(int maxProjects)
{
    private const int MaxRegionsPerProject = 32;

    private struct LoadingState
    {
        public int Active;
        public long LastInvalidatedSeq;
    }

    private sealed class RegionalKeyComparer : IEqualityComparer<(string ProjectId, string RegionKey)>
    {
        public static readonly RegionalKeyComparer Instance = new();

        public bool Equals((string ProjectId, string RegionKey) x, (string ProjectId, string RegionKey) y) =>
            string.Equals(x.ProjectId, y.ProjectId, StringComparison.Ordinal)
            && string.Equals(x.RegionKey, y.RegionKey, StringComparison.Ordinal);

        public int GetHashCode((string ProjectId, string RegionKey) obj) =>
            HashCode.Combine(
                StringComparer.Ordinal.GetHashCode(obj.ProjectId),
                StringComparer.Ordinal.GetHashCode(obj.RegionKey));
    }

    private readonly Lock _gate = new();
    private readonly ConcurrentDictionary<string, TValue> _defaultEntries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string ProjectId, string RegionKey), TValue> _regionalEntries = new(RegionalKeyComparer.Instance);
    private readonly Dictionary<string, HashSet<string>> _projectRegions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LoadingState> _loading = new(StringComparer.Ordinal);
    private long _globalEpoch;
    private long _invalidationSeq;

    public bool TryGet(string projectId, string regionKey, out TValue value)
    {
        if (regionKey.Length == 0)
        {
            return _defaultEntries.TryGetValue(projectId, out value!);
        }

        return _regionalEntries.TryGetValue((projectId, regionKey), out value!);
    }

    public ScopedLoadTicket BeginLoad(IReadOnlyList<string> projectIds)
    {
        lock (_gate)
        {
            var epoch = _globalEpoch;
            var startSeq = _invalidationSeq;
            for (var i = 0; i < projectIds.Count; i++)
            {
                var id = projectIds[i];
                _loading.TryGetValue(id, out var state);
                state.Active++;
                _loading[id] = state;
            }

            return new ScopedLoadTicket(epoch, startSeq, projectIds);
        }
    }

    public void CompleteLoad(ScopedLoadTicket ticket, string regionKey, Func<string, TValue> valueFor)
    {
        lock (_gate)
        {
            var projectIds = ticket.ProjectIds;
            var globalValid = _globalEpoch == ticket.GlobalEpoch;
            for (var i = 0; i < projectIds.Count; i++)
            {
                var id = projectIds[i];
                var invalidated = ReleaseLoadingLocked(id) > ticket.StartSeq;
                if (!globalValid || invalidated)
                {
                    continue;
                }

                StoreLocked(id, regionKey, valueFor(id));
            }
        }
    }

    public void CompleteLoad(ScopedLoadTicket ticket, string regionKey, IReadOnlyDictionary<string, TValue> values)
    {
        lock (_gate)
        {
            var projectIds = ticket.ProjectIds;
            var globalValid = _globalEpoch == ticket.GlobalEpoch;
            for (var i = 0; i < projectIds.Count; i++)
            {
                var id = projectIds[i];
                var invalidated = ReleaseLoadingLocked(id) > ticket.StartSeq;
                if (!globalValid || invalidated || !values.TryGetValue(id, out var value))
                {
                    continue;
                }

                StoreLocked(id, regionKey, value);
            }
        }
    }

    public void AbortLoad(ScopedLoadTicket ticket)
    {
        lock (_gate)
        {
            var projectIds = ticket.ProjectIds;
            for (var i = 0; i < projectIds.Count; i++)
            {
                _ = ReleaseLoadingLocked(projectIds[i]);
            }
        }
    }

    public void InvalidateProject(string projectId)
    {
        lock (_gate)
        {
            RemoveProjectLocked(projectId);
            if (_loading.TryGetValue(projectId, out var state))
            {
                state.LastInvalidatedSeq = ++_invalidationSeq;
                _loading[projectId] = state;
            }
        }
    }

    public void InvalidateProjects(IReadOnlyCollection<string> projectIds)
    {
        if (projectIds.Count == 0)
        {
            return;
        }

        lock (_gate)
        {
            foreach (var projectId in projectIds)
            {
                RemoveProjectLocked(projectId);
                if (_loading.TryGetValue(projectId, out var state))
                {
                    state.LastInvalidatedSeq = ++_invalidationSeq;
                    _loading[projectId] = state;
                }
            }
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            ClearLocked();
        }
    }

    private void ClearLocked()
    {
        _globalEpoch++;
        _defaultEntries.Clear();
        _regionalEntries.Clear();
        _projectRegions.Clear();
    }

    private void RemoveProjectLocked(string projectId)
    {
        _defaultEntries.TryRemove(projectId, out _);
        if (_projectRegions.Remove(projectId, out var regions))
        {
            foreach (var region in regions)
            {
                _regionalEntries.TryRemove((projectId, region), out _);
            }
        }
    }

    private long ReleaseLoadingLocked(string projectId)
    {
        if (!_loading.TryGetValue(projectId, out var state))
        {
            return long.MaxValue;
        }

        var lastSeq = state.LastInvalidatedSeq;
        state.Active--;
        if (state.Active <= 0)
        {
            _loading.Remove(projectId);
        }
        else
        {
            _loading[projectId] = state;
        }

        return lastSeq;
    }

    private void StoreLocked(string projectId, string regionKey, TValue value)
    {
        if (regionKey.Length == 0)
        {
            if (_defaultEntries.Count >= maxProjects && !_defaultEntries.ContainsKey(projectId))
            {
                ClearLocked();
            }

            _defaultEntries[projectId] = value;
            return;
        }

        if (!_projectRegions.TryGetValue(projectId, out var regions))
        {
            if (_projectRegions.Count >= maxProjects)
            {
                ClearLocked();
            }

            regions = new HashSet<string>(StringComparer.Ordinal);
            _projectRegions[projectId] = regions;
        }
        else if (regions.Count >= MaxRegionsPerProject && !regions.Contains(regionKey))
        {
            foreach (var existingRegion in regions)
            {
                _regionalEntries.TryRemove((projectId, existingRegion), out _);
            }

            regions.Clear();
        }

        regions.Add(regionKey);
        _regionalEntries[(projectId, regionKey)] = value;
    }
}
