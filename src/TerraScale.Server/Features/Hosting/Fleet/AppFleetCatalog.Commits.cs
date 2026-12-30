using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Hosting;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Fleet;

internal sealed partial class AppFleetCatalog
{
    private async ValueTask HydrateAllAsync(long startGen, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _fullScans);
        var loadedProjects = await LoadAllProjectsAsync(cancellationToken).ConfigureAwait(false);
        var loadedClaims = await LoadAllClaimsAsync(cancellationToken).ConfigureAwait(false);
        var loadedRoutes = await LoadAllDomainRoutesAsync(cancellationToken).ConfigureAwait(false);
        var loadedApps = await LoadAllAppsAsync(cancellationToken).ConfigureAwait(false);

        lock (_stateLock)
        {
            _projectNames.Clear();
            foreach (var (id, name) in loadedProjects)
            {
                _projectNames[id] = name;
            }

            _domainClaims.Clear();
            foreach (var (id, claim) in loadedClaims)
            {
                _domainClaims[id] = claim;
            }

            _domainRoutes.Clear();
            foreach (var (id, route) in loadedRoutes)
            {
                _domainRoutes[id] = route;
            }

            _apps.Clear();
            foreach (var (id, app) in loadedApps)
            {
                _apps[id] = app;
            }

            _hydrated = true;
            _fullReloadNeeded = _commitGeneration != startGen;
            _domainsDirty = false;
            _dirtyApps.Clear();
            _dirtyProjects.Clear();
            _snapshotDirty = true;
        }
    }

    private async ValueTask RefreshAppsAsync(string[] appIds, CancellationToken cancellationToken)
    {
        for (var i = 0; i < appIds.Length; i++)
        {
            var docId = appIds[i];
            Interlocked.Increment(ref _targetedReads);
            var loaded = await _engine.GetDocumentAsync(_databaseKey, HostingSchema.Apps, docId, cancellationToken: cancellationToken).ConfigureAwait(false);
            lock (_stateLock)
            {
                switch (loaded)
                {
                    case StoredDocument doc:
                        if (TryParseStoredApp(doc) is { } parsed)
                        {
                            _apps[docId] = parsed;
                        }
                        else
                        {
                            _apps.Remove(docId);
                        }

                        _dirtyApps.Remove(docId);
                        _snapshotDirty = true;
                        break;
                    case DocumentNotFound:
                    case CollectionNotFound:
                        _apps.Remove(docId);
                        _dirtyApps.Remove(docId);
                        _snapshotDirty = true;
                        break;
                    case EngineValidationFailure:
                    case StorageFailure:
                        break;
                }
            }
        }
    }

    private async ValueTask RefreshProjectsAsync(string[] projectIds, CancellationToken cancellationToken)
    {
        for (var i = 0; i < projectIds.Length; i++)
        {
            var projectId = projectIds[i];
            Interlocked.Increment(ref _targetedReads);
            var loaded = await _engine.GetDocumentAsync(_databaseKey, SystemStore.ProjectsCol, projectId, cancellationToken: cancellationToken).ConfigureAwait(false);
            lock (_stateLock)
            {
                switch (loaded)
                {
                    case StoredDocument doc:
                        _projectNames[projectId] = ReadStringField(doc, "name") ?? string.Empty;
                        _dirtyProjects.Remove(projectId);
                        _snapshotDirty = true;
                        break;
                    case DocumentNotFound:
                    case CollectionNotFound:
                        _projectNames.Remove(projectId);
                        RemoveProjectAppsLocked(projectId);
                        _dirtyProjects.Remove(projectId);
                        _snapshotDirty = true;
                        break;
                    case EngineValidationFailure:
                    case StorageFailure:
                        break;
                }
            }
        }
    }

    private async ValueTask RefreshDomainsAsync(CancellationToken cancellationToken)
    {
        var loadedClaims = await LoadAllClaimsAsync(cancellationToken).ConfigureAwait(false);
        var loadedRoutes = await LoadAllDomainRoutesAsync(cancellationToken).ConfigureAwait(false);
        lock (_stateLock)
        {
            _domainClaims.Clear();
            foreach (var (id, claim) in loadedClaims)
            {
                _domainClaims[id] = claim;
            }

            _domainRoutes.Clear();
            foreach (var (id, route) in loadedRoutes)
            {
                _domainRoutes[id] = route;
            }

            _domainsDirty = false;
            _snapshotDirty = true;
        }
    }

    private void OnCommitted(CommittedOpBatch batch)
    {
        if (!string.Equals(batch.DatabaseKey, _databaseKey, StringComparison.Ordinal))
        {
            return;
        }

        lock (_stateLock)
        {
            _commitGeneration++;
            if (!_hydrated)
            {
                return;
            }

            for (var i = 0; i < batch.Entries.Count; i++)
            {
                var entry = batch.Entries[i];
                if (string.Equals(entry.Collection, CommittedOpBatch.CollectionInvalidated, StringComparison.Ordinal)
                    || batch.SeqsChangingOtherRows.Contains(entry.Seq))
                {
                    _fullReloadNeeded = true;
                    _snapshotDirty = true;
                    return;
                }

                if (string.Equals(entry.Collection, HostingSchema.Apps, StringComparison.Ordinal))
                {
                    ApplyAppCommitLocked(entry);
                }
                else if (string.Equals(entry.Collection, SystemStore.ProjectsCol, StringComparison.Ordinal))
                {
                    ApplyProjectCommitLocked(entry);
                }
                else if (string.Equals(entry.Collection, AppDomainStore.Routes, StringComparison.Ordinal))
                {
                    ApplyDomainRouteCommitLocked(entry);
                }
                else if (string.Equals(entry.Collection, AppDomainStore.Claims, StringComparison.Ordinal))
                {
                    ApplyDomainClaimCommitLocked(entry);
                }
            }
        }
    }

    private void OnRestored(DatabaseRestoredEvent restored)
    {
        if (!string.Equals(restored.DatabaseKey, _databaseKey, StringComparison.Ordinal))
        {
            return;
        }

        lock (_stateLock)
        {
            _commitGeneration++;
            _fullReloadNeeded = true;
            _snapshotDirty = true;
        }
    }

    private void ApplyAppCommitLocked(OpLogEntry entry)
    {
        if (string.IsNullOrEmpty(entry.DocId))
        {
            _fullReloadNeeded = true;
            _snapshotDirty = true;
            return;
        }

        if (string.Equals(entry.Kind, OpLogKinds.DocumentDelete, StringComparison.Ordinal))
        {
            _apps.Remove(entry.DocId);
            _dirtyApps.Remove(entry.DocId);
            _snapshotDirty = true;
            return;
        }

        if (entry.Kind is OpLogKinds.DocumentInsert or OpLogKinds.DocumentUpdate or OpLogKinds.DocumentUpsert)
        {
            if (TryParseCommitApp(entry.DocId, entry.Payload, entry.CreatedAt) is { } parsed)
            {
                _apps[entry.DocId] = parsed;
                _dirtyApps.Remove(entry.DocId);
            }
            else
            {
                _dirtyApps.Add(entry.DocId);
            }

            _snapshotDirty = true;
        }
    }

    private void ApplyProjectCommitLocked(OpLogEntry entry)
    {
        if (string.IsNullOrEmpty(entry.DocId))
        {
            _fullReloadNeeded = true;
            _snapshotDirty = true;
            return;
        }

        if (string.Equals(entry.Kind, OpLogKinds.DocumentDelete, StringComparison.Ordinal))
        {
            _projectNames.Remove(entry.DocId);
            RemoveProjectAppsLocked(entry.DocId);
            _dirtyProjects.Remove(entry.DocId);
            _domainsDirty = true;
            _snapshotDirty = true;
            return;
        }

        if (entry.Kind is OpLogKinds.DocumentInsert or OpLogKinds.DocumentUpdate or OpLogKinds.DocumentUpsert)
        {
            if (TryParseCommitProjectName(entry.Payload, out var name))
            {
                _projectNames[entry.DocId] = name;
                _dirtyProjects.Remove(entry.DocId);
            }
            else
            {
                _dirtyProjects.Add(entry.DocId);
            }

            _snapshotDirty = true;
        }
    }

    private void ApplyDomainRouteCommitLocked(OpLogEntry entry)
    {
        if (string.IsNullOrEmpty(entry.DocId))
        {
            _domainsDirty = true;
            _snapshotDirty = true;
            return;
        }

        if (string.Equals(entry.Kind, OpLogKinds.DocumentDelete, StringComparison.Ordinal))
        {
            _domainRoutes.Remove(entry.DocId);
            _snapshotDirty = true;
            return;
        }

        if (entry.Kind is OpLogKinds.DocumentInsert or OpLogKinds.DocumentUpdate or OpLogKinds.DocumentUpsert)
        {
            if (TryParseCommitDomainRoute(entry.Payload) is { } parsed)
            {
                _domainRoutes[entry.DocId] = parsed;
            }
            else
            {
                _domainsDirty = true;
            }

            _snapshotDirty = true;
        }
    }

    private void ApplyDomainClaimCommitLocked(OpLogEntry entry)
    {
        if (string.IsNullOrEmpty(entry.DocId))
        {
            _domainsDirty = true;
            _snapshotDirty = true;
            return;
        }

        if (string.Equals(entry.Kind, OpLogKinds.DocumentDelete, StringComparison.Ordinal))
        {
            _domainClaims.Remove(entry.DocId);
            _snapshotDirty = true;
            return;
        }

        if (entry.Kind is OpLogKinds.DocumentInsert or OpLogKinds.DocumentUpdate or OpLogKinds.DocumentUpsert)
        {
            if (TryParseCommitDomainClaim(entry.Payload) is { } parsed)
            {
                _domainClaims[entry.DocId] = parsed;
            }
            else
            {
                _domainsDirty = true;
            }

            _snapshotDirty = true;
        }
    }

    private void RemoveProjectAppsLocked(string projectId)
    {
        List<string>? toRemove = null;
        foreach (var (id, app) in _apps)
        {
            if (string.Equals(app.ProjectId, projectId, StringComparison.Ordinal))
            {
                toRemove ??= [];
                toRemove.Add(id);
            }
        }

        if (toRemove is not null)
        {
            for (var i = 0; i < toRemove.Count; i++)
            {
                _apps.Remove(toRemove[i]);
                _dirtyApps.Remove(toRemove[i]);
            }
        }
    }

    private async ValueTask<Dictionary<string, RawAppEntry>> LoadAllAppsAsync(CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, RawAppEntry>(StringComparer.Ordinal);
        string? cursor = null;
        do
        {
            var request = new QueryRequest(Where: null, Sort: [new SortSpec("id")], Limit: QueryPageSize, Cursor: cursor, IncludeTotal: false);
            var outcome = await _engine.QueryAsync(_databaseKey, HostingSchema.Apps, request, cancellationToken).ConfigureAwait(false);
            if (outcome is not QueryResponse page)
            {
                break;
            }

            for (var i = 0; i < page.Items.Count; i++)
            {
                var doc = page.Items[i];
                if (TryParseStoredApp(doc) is { } parsed)
                {
                    result[doc.Id] = parsed;
                }
            }

            cursor = page.Items.Count == QueryPageSize ? page.NextCursor : null;
        }
        while (cursor is not null && !cancellationToken.IsCancellationRequested);

        return result;
    }

    private async ValueTask<Dictionary<string, string>> LoadAllProjectsAsync(CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        string? cursor = null;
        do
        {
            var request = new QueryRequest(Where: null, Sort: [new SortSpec("id")], Limit: QueryPageSize, Cursor: cursor, IncludeTotal: false);
            var outcome = await _engine.QueryAsync(_databaseKey, SystemStore.ProjectsCol, request, cancellationToken).ConfigureAwait(false);
            if (outcome is not QueryResponse page)
            {
                break;
            }

            for (var i = 0; i < page.Items.Count; i++)
            {
                var doc = page.Items[i];
                result[doc.Id] = ReadStringField(doc, "name") ?? string.Empty;
            }

            cursor = page.Items.Count == QueryPageSize ? page.NextCursor : null;
        }
        while (cursor is not null && !cancellationToken.IsCancellationRequested);

        return result;
    }

    private async ValueTask<Dictionary<string, DomainClaimEntry>> LoadAllClaimsAsync(CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, DomainClaimEntry>(StringComparer.Ordinal);
        string? cursor = null;
        do
        {
            var request = new QueryRequest(Where: null, Sort: [new SortSpec("id")], Limit: QueryPageSize, Cursor: cursor, IncludeTotal: false);
            var outcome = await _engine.QueryAsync(_databaseKey, AppDomainStore.Claims, request, cancellationToken).ConfigureAwait(false);
            if (outcome is not QueryResponse page)
            {
                break;
            }

            for (var i = 0; i < page.Items.Count; i++)
            {
                var doc = page.Items[i];
                if (TryParseStoredDomainClaim(doc) is { } claim)
                {
                    result[doc.Id] = claim;
                }
            }

            cursor = page.Items.Count == QueryPageSize ? page.NextCursor : null;
        }
        while (cursor is not null && !cancellationToken.IsCancellationRequested);

        return result;
    }

    private async ValueTask<Dictionary<string, DomainRouteEntry>> LoadAllDomainRoutesAsync(CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, DomainRouteEntry>(StringComparer.Ordinal);
        string? cursor = null;
        do
        {
            var request = new QueryRequest(Where: null, Sort: [new SortSpec("id")], Limit: QueryPageSize, Cursor: cursor, IncludeTotal: false);
            var outcome = await _engine.QueryAsync(_databaseKey, AppDomainStore.Routes, request, cancellationToken).ConfigureAwait(false);
            if (outcome is not QueryResponse page)
            {
                break;
            }

            for (var i = 0; i < page.Items.Count; i++)
            {
                var doc = page.Items[i];
                if (TryParseStoredDomainRoute(doc) is { } route)
                {
                    result[doc.Id] = route;
                }
            }

            cursor = page.Items.Count == QueryPageSize ? page.NextCursor : null;
        }
        while (cursor is not null && !cancellationToken.IsCancellationRequested);

        return result;
    }
}
