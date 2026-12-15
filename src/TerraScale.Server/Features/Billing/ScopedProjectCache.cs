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

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Dictionary<string, TValue>> _entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LoadingState> _loading = new(StringComparer.Ordinal);
    private long _globalEpoch;
    private long _invalidationSeq;

    public bool TryGet(string projectId, string regionKey, out TValue value)
    {
        lock (_gate)
        {
            if (_entries.TryGetValue(projectId, out var regions) && regions.TryGetValue(regionKey, out value!))
            {
                return true;
            }
        }

        value = default!;
        return false;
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
            _entries.Remove(projectId);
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
                _entries.Remove(projectId);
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
            _globalEpoch++;
            _entries.Clear();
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
        if (!_entries.TryGetValue(projectId, out var regions))
        {
            if (_entries.Count >= maxProjects)
            {
                _entries.Clear();
                _globalEpoch++;
            }

            regions = new Dictionary<string, TValue>(StringComparer.Ordinal);
            _entries[projectId] = regions;
        }
        else if (regions.Count >= MaxRegionsPerProject && !regions.ContainsKey(regionKey))
        {
            regions.Clear();
        }

        regions[regionKey] = value;
    }
}
