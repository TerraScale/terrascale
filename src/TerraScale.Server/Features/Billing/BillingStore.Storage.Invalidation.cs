using TerraScale.Engine.Replication;
using TerraScale.Hosting;
using TerraScale.Server.Features.Backups;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public sealed partial class BillingStore
{
    private sealed partial class BillingStorageCache
    {
        private void OnCommit(CommittedOpBatch batch)
        {
            if (!PlatformStorage.IsIdentityStore(batch.DatabaseKey))
            {
                var batchBytes = EstimateBatchBytes(batch);
                RecordTenantCommittedBytes(batchBytes);
                if (TryResolveOwnerByDbKey(batch.DatabaseKey, out var ownerId))
                {
                    _ownerStorage.Invalidate(ownerId);
                    if (_storageQuota.TryGetValue(ownerId, out var cached)
                        && cached.Outcome is QuotaAvailable
                        && cached.ExpiresAt > _timeProvider.GetUtcNow()
                        && cached.TryConsume(batchBytes))
                    {
                        return;
                    }

                    EvictStorageQuotaEntry(ownerId);
                }

                return;
            }

            var clearPlans = false;
            var clearEffective = false;
            var clearStorage = false;
            var bumpStorageEpoch = false;
            HashSet<string>? dirtyOwners = null;
            if (batch.SeqsChangingOtherRows.Count > 0)
            {
                clearPlans = true;
                clearEffective = true;
                clearStorage = true;
            }
            else
            {
                for (var i = 0; i < batch.Entries.Count; i++)
                {
                    var entry = batch.Entries[i];
                    var collection = entry.Collection;
                    if (string.Equals(collection, PlansCol, StringComparison.Ordinal))
                    {
                        clearPlans = true;
                        clearEffective = true;
                    }
                    else if (string.Equals(collection, RequestBudgets, StringComparison.Ordinal))
                    {
                        ClearRequestQuotas();
                    }
                    else if (string.Equals(collection, StorageBudgets, StringComparison.Ordinal))
                    {
                        ClearStorageQuotas();
                    }
                    else if (string.Equals(collection, SubscriptionsCol, StringComparison.Ordinal)
                        || string.Equals(collection, BillingEventsCol, StringComparison.Ordinal))
                    {
                        clearEffective = true;
                    }
                    else if (string.Equals(collection, ProjectsCol, StringComparison.Ordinal))
                    {
                        if (!clearStorage)
                        {
                            ClassifyProjectStorageEntry(entry, ref clearStorage, ref bumpStorageEpoch, ref dirtyOwners);
                        }
                    }
                    else if (string.Equals(collection, DatabasesCol, StringComparison.Ordinal)
                        || string.Equals(collection, BackupStore.BackupsCollection, StringComparison.Ordinal)
                        || string.Equals(collection, TieredStorageStore.Collection, StringComparison.Ordinal)
                        || string.Equals(collection, HostingSchema.Releases, StringComparison.Ordinal)
                        || string.Equals(collection, HostingSchema.Payments, StringComparison.Ordinal)
                        || string.Equals(collection, HostingSchema.State, StringComparison.Ordinal))
                    {
                        if (!clearStorage)
                        {
                            ClassifyProjectScopedStorageEntry(entry, ref clearStorage, ref bumpStorageEpoch, ref dirtyOwners);
                        }
                    }
                    else if (string.Equals(collection, UsersCol, StringComparison.Ordinal)
                        && entry.Kind is OpLogKinds.DocumentDelete or OpLogKinds.CollectionDrop or CommittedOpBatch.CollectionInvalidated)
                    {
                        clearEffective = true;
                        clearStorage = true;
                    }
                }
            }

            if (clearEffective)
            {
                ClearBilling(clearPlans);
                ClearRequestQuotas();
                ClearStorageQuotas();
            }

            if (clearStorage)
            {
                _ownerStorage.Clear();
                ClearProjectOwners();
                ClearStorageQuotas();
            }
            else if (dirtyOwners is not null)
            {
                foreach (var dirtyOwner in dirtyOwners)
                {
                    _ownerStorage.Invalidate(dirtyOwner);
                    InvalidateStorageQuota(dirtyOwner);
                }
            }
            else if (bumpStorageEpoch)
            {
                _ownerStorage.Invalidate(string.Empty);
                InvalidateStorageQuota(string.Empty);
            }
        }

        private void ClassifyProjectStorageEntry(
            OpLogEntry entry,
            ref bool clearStorage,
            ref bool bumpStorageEpoch,
            ref HashSet<string>? dirtyOwners)
        {
            if (OpLogProjectParser.IsBenignDdl(entry.Kind))
            {
                return;
            }

            if (entry.Kind is OpLogKinds.DocumentInsert or OpLogKinds.DocumentUpdate or OpLogKinds.DocumentUpsert)
            {
                if (entry.DocId is { Length: > 0 } projectId && PlatformIdentity.IsPlatformProject(projectId))
                {
                    return;
                }

                if (OpLogProjectParser.TryReadDataString(entry.Payload, "owner_id", out var ownerId))
                {
                    (dirtyOwners ??= new HashSet<string>(StringComparer.Ordinal)).Add(ownerId);
                }
                else
                {
                    clearStorage = true;
                }

                return;
            }

            if (string.Equals(entry.Kind, OpLogKinds.DocumentDelete, StringComparison.Ordinal)
                && entry.DocId is { Length: > 0 } deletedId)
            {
                if (PlatformIdentity.IsPlatformProject(deletedId))
                {
                    return;
                }

                var foundOwner = false;
                if (_ownerByProjectId.TryRemove(deletedId, out var cachedOwner))
                {
                    _underscoreProjectOwners.TryRemove(deletedId, out _);
                    (dirtyOwners ??= new HashSet<string>(StringComparer.Ordinal)).Add(cachedOwner);
                    foundOwner = true;
                }
                else
                {
                    _underscoreProjectOwners.TryRemove(deletedId, out _);
                }

                if (OpLogProjectParser.TryReadDeleteRef(entry.Payload, "owner_id", out var refOwner))
                {
                    (dirtyOwners ??= new HashSet<string>(StringComparer.Ordinal)).Add(refOwner);
                    foundOwner = true;
                }

                if (!foundOwner)
                {
                    bumpStorageEpoch = true;
                }

                return;
            }

            clearStorage = true;
        }

        private void ClassifyProjectScopedStorageEntry(
            OpLogEntry entry,
            ref bool clearStorage,
            ref bool bumpStorageEpoch,
            ref HashSet<string>? dirtyOwners)
        {
            if (OpLogProjectParser.IsBenignDdl(entry.Kind))
            {
                return;
            }

            if (!OpLogProjectParser.TryReadEntryProjectId(entry, ProjectsCol, out var projectId))
            {
                clearStorage = true;
                return;
            }

            if (PlatformIdentity.IsPlatformProject(projectId))
            {
                return;
            }

            if (_ownerByProjectId.TryGetValue(projectId, out var ownerId))
            {
                (dirtyOwners ??= new HashSet<string>(StringComparer.Ordinal)).Add(ownerId);
            }
            else
            {
                bumpStorageEpoch = true;
            }
        }
    }
}
