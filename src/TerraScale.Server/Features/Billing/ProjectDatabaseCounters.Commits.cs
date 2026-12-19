using TerraScale.Engine;
using TerraScale.Engine.Replication;

namespace TerraScale.Server.Features.Billing;

public sealed partial class ProjectDatabaseCounters
{
    private void OnCommit(CommittedOpBatch batch, bool remote)
    {
        if (!string.Equals(batch.DatabaseKey, Db, StringComparison.Ordinal))
        {
            return;
        }

        if (batch.SeqsChangingOtherRows.Count > 0)
        {
            ClearAll();
            return;
        }

        if (!HasRelevantEntries(batch.Entries))
        {
            return;
        }

        if (remote)
        {
            ApplyRemoteInvalidations(batch.Entries);
            return;
        }

        ApplyLocalCommit(batch.Entries);
    }

    private static bool HasRelevantEntries(IReadOnlyList<OpLogEntry> entries)
    {
        for (var i = 0; i < entries.Count; i++)
        {
            var col = entries[i].Collection;
            if (string.Equals(col, DatabasesCol, StringComparison.Ordinal)
                || string.Equals(col, TenantsCol, StringComparison.Ordinal)
                || string.Equals(col, ProjectsCol, StringComparison.Ordinal)
                || string.Equals(col, UsersCol, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private void ApplyRemoteInvalidations(IReadOnlyList<OpLogEntry> entries)
    {
        HashSet<string>? invalidated = null;
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var col = entry.Collection;
            if (string.Equals(col, DatabasesCol, StringComparison.Ordinal)
                || string.Equals(col, TenantsCol, StringComparison.Ordinal))
            {
                if (OpLogProjectParser.IsBenignDdl(entry.Kind))
                {
                    continue;
                }

                if (!OpLogProjectParser.TryReadEntryProjectId(entry, ProjectsCol, out var projectId))
                {
                    ClearAll();
                    return;
                }

                (invalidated ??= new HashSet<string>(StringComparer.Ordinal)).Add(projectId);
            }
            else if (string.Equals(col, ProjectsCol, StringComparison.Ordinal))
            {
                if (OpLogProjectParser.IsBenignDdl(entry.Kind)
                    || entry.Kind is OpLogKinds.DocumentInsert or OpLogKinds.DocumentUpdate or OpLogKinds.DocumentUpsert)
                {
                    continue;
                }

                if (string.Equals(entry.Kind, OpLogKinds.DocumentDelete, StringComparison.Ordinal)
                    && entry.DocId is { Length: > 0 } projectId)
                {
                    (invalidated ??= new HashSet<string>(StringComparer.Ordinal)).Add(projectId);
                }
                else
                {
                    ClearAll();
                    return;
                }
            }
            else if (string.Equals(col, UsersCol, StringComparison.Ordinal)
                && entry.Kind is OpLogKinds.DocumentDelete or OpLogKinds.CollectionDrop or CommittedOpBatch.CollectionInvalidated)
            {
                ClearAll();
                return;
            }
        }

        if (invalidated is not null)
        {
            lock (_gate)
            {
                foreach (var projectId in invalidated)
                {
                    InvalidateProjectLocked(projectId);
                }
            }
        }
    }

    private void ApplyLocalCommit(IReadOnlyList<OpLogEntry> entries)
    {
        Dictionary<string, string>? batchTenantTypes = null;
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (string.Equals(entry.Collection, TenantsCol, StringComparison.Ordinal)
                && string.Equals(entry.Kind, OpLogKinds.DocumentInsert, StringComparison.Ordinal)
                && entry.DocId is { Length: > 0 } tid
                && OpLogProjectParser.TryReadTenantInsert(entry.Payload, out var tenantInfo))
            {
                (batchTenantTypes ??= new Dictionary<string, string>(StringComparer.Ordinal))[tid] = tenantInfo.Type;
            }
        }

        Dictionary<string, ProjectDelta>? deltas = null;
        HashSet<string>? invalidated = null;

        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var col = entry.Collection;
            if (string.Equals(col, TenantsCol, StringComparison.Ordinal))
            {
                if (OpLogProjectParser.IsBenignDdl(entry.Kind))
                {
                    continue;
                }

                if (string.Equals(entry.Kind, OpLogKinds.DocumentInsert, StringComparison.Ordinal))
                {
                    if (!OpLogProjectParser.TryReadTenantInsert(entry.Payload, out var info))
                    {
                        ClearAll();
                        return;
                    }

                    deltas ??= new Dictionary<string, ProjectDelta>(StringComparer.Ordinal);
                    deltas.TryGetValue(info.ProjectId, out var delta);
                    RecordSeq(ref delta, entry.Seq);
                    if (string.Equals(info.Type, PersonType, StringComparison.Ordinal))
                    {
                        delta.People++;
                    }
                    else
                    {
                        delta.NonPeople++;
                    }

                    deltas[info.ProjectId] = delta;
                }
                else if (entry.Kind is OpLogKinds.DocumentUpdate or OpLogKinds.DocumentUpsert or OpLogKinds.DocumentDelete)
                {
                    if (!OpLogProjectParser.TryReadEntryProjectId(entry, ProjectsCol, out var projectId))
                    {
                        ClearAll();
                        return;
                    }

                    (invalidated ??= new HashSet<string>(StringComparer.Ordinal)).Add(projectId);
                }
                else
                {
                    ClearAll();
                    return;
                }
            }
            else if (string.Equals(col, DatabasesCol, StringComparison.Ordinal))
            {
                if (OpLogProjectParser.IsBenignDdl(entry.Kind)
                    || string.Equals(entry.Kind, OpLogKinds.DocumentUpdate, StringComparison.Ordinal))
                {
                    continue;
                }

                if (string.Equals(entry.Kind, OpLogKinds.DocumentInsert, StringComparison.Ordinal))
                {
                    if (!OpLogProjectParser.TryReadDatabaseInsert(entry.Payload, out var info))
                    {
                        ClearAll();
                        return;
                    }

                    if (info.TenantKind == TenantIdKind.Invalid)
                    {
                        (invalidated ??= new HashSet<string>(StringComparer.Ordinal)).Add(info.ProjectId);
                        continue;
                    }

                    deltas ??= new Dictionary<string, ProjectDelta>(StringComparer.Ordinal);
                    deltas.TryGetValue(info.ProjectId, out var delta);
                    RecordSeq(ref delta, entry.Seq);
                    delta.Total++;
                    if (info.TenantKind == TenantIdKind.Absent)
                    {
                        delta.Standard++;
                    }
                    else
                    {
                        delta.Tenant++;
                        if (info.TenantId is { } tid && batchTenantTypes is not null && batchTenantTypes.TryGetValue(tid, out var createdType))
                        {
                            if (string.Equals(createdType, PersonType, StringComparison.Ordinal))
                            {
                                delta.KnownPersonal++;
                            }
                        }
                        else
                        {
                            delta.ExistingTenantDb++;
                        }
                    }

                    deltas[info.ProjectId] = delta;
                }
                else if (entry.Kind is OpLogKinds.DocumentUpsert or OpLogKinds.DocumentDelete)
                {
                    if (!OpLogProjectParser.TryReadEntryProjectId(entry, ProjectsCol, out var projectId))
                    {
                        ClearAll();
                        return;
                    }

                    (invalidated ??= new HashSet<string>(StringComparer.Ordinal)).Add(projectId);
                }
                else
                {
                    ClearAll();
                    return;
                }
            }
            else if (string.Equals(col, ProjectsCol, StringComparison.Ordinal))
            {
                if (OpLogProjectParser.IsBenignDdl(entry.Kind)
                    || entry.Kind is OpLogKinds.DocumentInsert or OpLogKinds.DocumentUpdate or OpLogKinds.DocumentUpsert)
                {
                    continue;
                }

                if (string.Equals(entry.Kind, OpLogKinds.DocumentDelete, StringComparison.Ordinal)
                    && entry.DocId is { Length: > 0 } projectId)
                {
                    (invalidated ??= new HashSet<string>(StringComparer.Ordinal)).Add(projectId);
                }
                else
                {
                    ClearAll();
                    return;
                }
            }
            else if (string.Equals(col, UsersCol, StringComparison.Ordinal)
                && entry.Kind is OpLogKinds.DocumentDelete or OpLogKinds.CollectionDrop or CommittedOpBatch.CollectionInvalidated)
            {
                ClearAll();
                return;
            }
        }

        if (invalidated is null && deltas is null)
        {
            return;
        }

        lock (_gate)
        {
            if (invalidated is not null)
            {
                foreach (var projectId in invalidated)
                {
                    InvalidateProjectLocked(projectId);
                }
            }

            if (deltas is not null)
            {
                foreach (var (projectId, delta) in deltas)
                {
                    if (invalidated is not null && invalidated.Contains(projectId))
                    {
                        continue;
                    }

                    ApplyProjectDeltaLocked(projectId, delta);
                }
            }
        }
    }

    private void ApplyProjectDeltaLocked(string projectId, in ProjectDelta delta)
    {
        if (_loading.TryGetValue(projectId, out var loading))
        {
            if (delta.MaxSeq > loading.LastMutatedSeq)
            {
                loading.LastMutatedSeq = delta.MaxSeq;
                _loading[projectId] = loading;
            }
        }

        if (!_cached.TryGetValue(projectId, out var current))
        {
            return;
        }

        if (delta.MaxSeq <= current.SnapshotSeq)
        {
            return;
        }

        if (delta.MinSeq <= current.SnapshotSeq)
        {
            InvalidateProjectLocked(projectId);
            return;
        }

        var nextTotal = current.Total + delta.Total;
        BreakdownState? nextBreakdown = null;
        if (current.Breakdown is { } b)
        {
            var nextStandard = b.Standard + delta.Standard;
            var nextTenant = b.Tenant + delta.Tenant;
            var nextPeople = b.People + delta.People;
            var nextNonPeople = b.NonPeople + delta.NonPeople;
            var nextPersonal = b.Personal;
            if (nextTenant == 0 || nextPeople == 0)
            {
                nextPersonal = 0L;
            }
            else if (nextNonPeople == 0)
            {
                nextPersonal = nextTenant;
            }
            else if (nextPersonal is { } p)
            {
                if (delta.ExistingTenantDb > 0)
                {
                    nextPersonal = null;
                }
                else
                {
                    nextPersonal = Math.Clamp(p + delta.KnownPersonal, 0L, nextTenant);
                }
            }

            nextBreakdown = new BreakdownState(nextStandard, nextTenant, nextPeople, nextNonPeople, nextPersonal);
        }

        _cached[projectId] = new CachedEntry(delta.MaxSeq, nextTotal, nextBreakdown);
    }

    private void InvalidateProjectLocked(string projectId)
    {
        _cached.TryRemove(projectId, out _);
        if (_loading.TryGetValue(projectId, out var loading))
        {
            loading.LastInvalidatedTick = ++_invalidationTick;
            _loading[projectId] = loading;
        }
    }

    private void ClearAll()
    {
        lock (_gate)
        {
            _globalEpoch++;
            _cached.Clear();
        }
    }

    private void OnDatabaseRestored(DatabaseRestoredEvent restored)
    {
        if (string.Equals(restored.DatabaseKey, Db, StringComparison.Ordinal))
        {
            ClearAll();
        }
    }

    private void OnDatabaseDeleted(TerraScale.Engine.DatabaseDeletedEvent deleted)
    {
        if (string.Equals(deleted.DatabaseKey, Db, StringComparison.Ordinal))
        {
            ClearAll();
        }
    }

    private static void RecordSeq(ref ProjectDelta delta, long seq)
    {
        if (delta.MinSeq == 0 || seq < delta.MinSeq)
        {
            delta.MinSeq = seq;
        }

        if (seq > delta.MaxSeq)
        {
            delta.MaxSeq = seq;
        }
    }
}
