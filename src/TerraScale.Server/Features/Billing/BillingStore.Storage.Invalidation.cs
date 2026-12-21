using System.Text.Json;
using TerraScale.Engine;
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
        private readonly record struct BillingEventFields(
            bool HasNumericEventCreated,
            string? UserId,
            string? CustomerId,
            string? SubscriptionId);

        private readonly record struct SubscriptionDocFields(
            string? UserId,
            string? CustomerId,
            string? SubscriptionId);

        private void OnDatabaseRestored(DatabaseRestoredEvent restored)
        {
            if (PlatformStorage.IsIdentityStore(restored.DatabaseKey))
            {
                ClearAll();
                return;
            }

            if (TryExtractProjectIdFromDbKey(restored.DatabaseKey, out var restoredProjectId))
            {
                InvalidateProjectStorageQuota(restoredProjectId);
            }

            if (TryResolveOwnerByDbKey(restored.DatabaseKey, out var ownerId))
            {
                InvalidateOwnerStorage(ownerId);
                InvalidateStorageQuota(ownerId);
                return;
            }

            ClearOwnerStorage();
            ClearStorageQuotas();
        }

        private void OnDatabaseDeleted(TerraScale.Engine.DatabaseDeletedEvent deleted)
        {
            if (PlatformStorage.IsIdentityStore(deleted.DatabaseKey))
            {
                ClearAll();
                return;
            }

            if (TryExtractProjectIdFromDbKey(deleted.DatabaseKey, out var deletedProjectId))
            {
                InvalidateProjectStorageQuota(deletedProjectId);
            }

            if (TryResolveOwnerByDbKey(deleted.DatabaseKey, out var ownerId))
            {
                InvalidateOwnerStorage(ownerId);
                InvalidateStorageQuota(ownerId);
                return;
            }

            ClearOwnerStorage();
            ClearStorageQuotas();
        }

        private void ClearAll()
        {
            ClearPlans();
            ClearProjectPlanOverridesOnly();
            ClearAccounts();
            ClearKnownEvents();
            BumpUnextractedEpoch();
            ClearLegacyUsageAbsent();
            ClearOwnerStorage();
            ClearStorageLimits();
            _requestQuotaTracker.InvalidateAll(() =>
            {
                _accountRequestQuota.Clear();
                _projectRequestQuota.Clear();
                _accountRequestQuotaCount = 0;
                _projectRequestQuotaCount = 0;
            });
            ClearStorageQuotas();
        }

        private void OnCommit(CommittedOpBatch batch)
        {
            if (!PlatformStorage.IsIdentityStore(batch.DatabaseKey))
            {
                var hasProjectQuota = TryExtractProjectIdFromDbKey(batch.DatabaseKey, out var projectId);
                var hasOwner = TryResolveOwnerByDbKey(batch.DatabaseKey, out var ownerId);
                if (hasProjectQuota || hasOwner)
                {
                    var batchBytes = EstimateBatchBytes(batch, out var hasIndexCreate);
                    if (hasProjectQuota && (hasIndexCreate || !TryConsumeProjectStorageQuota(projectId, batchBytes)))
                    {
                        InvalidateProjectStorageQuota(projectId);
                    }

                    if (hasOwner)
                    {
                        InvalidateOwnerStorage(ownerId);
                        if (hasIndexCreate || !TryConsumeStorageQuota(ownerId, batchBytes))
                        {
                            InvalidateStorageQuota(ownerId);
                        }
                    }
                }

                return;
            }

            var clearPlans = false;
            var clearProjectPlanOverrides = false;
            var clearAllAccounts = false;
            var clearAllRequestQuotas = false;
            var clearAllStorageQuotas = false;
            var clearAllStorageLimits = false;
            var clearKnownEvents = false;
            var bumpUnextracted = false;
            var clearStorage = false;
            var markInFlightStorageDirty = false;
            HashSet<string>? dirtyStorageOwners = null;
            HashSet<string>? dirtyStorageProjects = null;
            HashSet<string>? dirtyRequestQuotaOwners = null;
            HashSet<string>? dirtyStorageLimitOwners = null;
            HashSet<string>? invalidatedAccountUsers = null;
            if (batch.SeqsChangingOtherRows.Count > 0)
            {
                clearPlans = true;
                clearProjectPlanOverrides = true;
                clearAllAccounts = true;
                clearAllRequestQuotas = true;
                clearAllStorageQuotas = true;
                clearAllStorageLimits = true;
                clearKnownEvents = true;
                bumpUnextracted = true;
                clearStorage = true;
                ClearLegacyUsageAbsent();
            }
            else
            {
                for (var i = 0; i < batch.Entries.Count; i++)
                {
                    var entry = batch.Entries[i];
                    var collection = entry.Collection;
                    if (string.Equals(collection, LegacyUsageCol, StringComparison.Ordinal))
                    {
                        ClearLegacyUsageAbsent();
                        continue;
                    }

                    if (OpLogProjectParser.IsBenignDdl(entry.Kind))
                    {
                        continue;
                    }

                    if (string.Equals(collection, PlansCol, StringComparison.Ordinal))
                    {
                        clearPlans = true;
                        clearProjectPlanOverrides = true;
                        clearAllAccounts = true;
                        clearAllRequestQuotas = true;
                        clearAllStorageQuotas = true;
                        clearAllStorageLimits = true;
                    }
                    else if (string.Equals(collection, ProjectPlanOverridesCol, StringComparison.Ordinal))
                    {
                        clearProjectPlanOverrides = true;
                        clearAllRequestQuotas = true;
                        clearAllStorageQuotas = true;
                        clearStorage = true;
                    }
                    else if (string.Equals(collection, RequestBudgets, StringComparison.Ordinal))
                    {
                        ClassifyRequestBudgetEntry(entry, ref clearAllRequestQuotas, ref dirtyRequestQuotaOwners);
                    }
                    else if (string.Equals(collection, StorageBudgets, StringComparison.Ordinal))
                    {
                        ClassifyStorageBudgetEntry(entry, ref clearAllStorageQuotas, ref clearAllStorageLimits, ref dirtyStorageLimitOwners);
                    }
                    else if (string.Equals(collection, SubscriptionsCol, StringComparison.Ordinal))
                    {
                        ClassifySubscriptionEntry(
                            entry,
                            ref clearAllAccounts,
                            ref clearAllRequestQuotas,
                            ref clearAllStorageQuotas,
                            ref clearAllStorageLimits,
                            ref invalidatedAccountUsers);
                    }
                    else if (string.Equals(collection, BillingEventsCol, StringComparison.Ordinal))
                    {
                        ClassifyBillingEventEntry(
                            entry,
                            ref clearAllAccounts,
                            ref clearAllRequestQuotas,
                            ref clearAllStorageQuotas,
                            ref clearAllStorageLimits,
                            ref clearKnownEvents,
                            ref bumpUnextracted,
                            ref invalidatedAccountUsers);
                    }
                    else if (string.Equals(collection, ProjectsCol, StringComparison.Ordinal))
                    {
                        if (string.Equals(entry.Kind, OpLogKinds.DocumentDelete, StringComparison.Ordinal))
                        {
                            clearProjectPlanOverrides = true;
                            if (entry.DocId is { Length: > 0 } deletedProjectId)
                            {
                                (dirtyStorageProjects ??= new HashSet<string>(StringComparer.Ordinal)).Add(deletedProjectId);
                            }
                        }

                        if (!clearStorage)
                        {
                            ClassifyProjectStorageEntry(entry, ref clearStorage, ref markInFlightStorageDirty, ref dirtyStorageOwners);
                        }
                    }
                    else if (string.Equals(collection, DatabasesCol, StringComparison.Ordinal)
                        || string.Equals(collection, BackupStore.BackupsCollection, StringComparison.Ordinal)
                        || string.Equals(collection, TieredStorageStore.Collection, StringComparison.Ordinal)
                        || string.Equals(collection, HostingSchema.Releases, StringComparison.Ordinal)
                        || string.Equals(collection, HostingSchema.Payments, StringComparison.Ordinal)
                        || string.Equals(collection, HostingSchema.State, StringComparison.Ordinal))
                    {
                        if (OpLogProjectParser.TryReadEntryProjectId(entry, ProjectsCol, out var touchedProjectId)
                            && !PlatformIdentity.IsPlatformProject(touchedProjectId))
                        {
                            (dirtyStorageProjects ??= new HashSet<string>(StringComparer.Ordinal)).Add(touchedProjectId);
                        }

                        if (!clearStorage)
                        {
                            ClassifyProjectScopedStorageEntry(entry, ref clearStorage, ref markInFlightStorageDirty, ref dirtyStorageOwners);
                        }
                    }
                    else if (string.Equals(collection, UsersCol, StringComparison.Ordinal)
                        && entry.Kind is OpLogKinds.DocumentDelete or OpLogKinds.CollectionDrop or CommittedOpBatch.CollectionInvalidated)
                    {
                        clearAllAccounts = true;
                        clearAllRequestQuotas = true;
                        clearAllStorageQuotas = true;
                        clearAllStorageLimits = true;
                        clearStorage = true;
                    }
                }
            }

            if (clearPlans)
            {
                ClearPlans();
            }

            if (clearProjectPlanOverrides)
            {
                ClearProjectPlanOverridesOnly();
            }

            if (clearKnownEvents)
            {
                ClearKnownEvents();
            }

            if (bumpUnextracted)
            {
                BumpUnextractedEpoch();
            }

            if (clearAllAccounts)
            {
                ClearAccounts();
                clearAllRequestQuotas = true;
                clearAllStorageQuotas = true;
                clearAllStorageLimits = true;
            }
            else if (invalidatedAccountUsers is not null)
            {
                foreach (var owner in invalidatedAccountUsers)
                {
                    if (!clearAllRequestQuotas)
                    {
                        InvalidateRequestQuotaOwner(owner);
                    }

                    if (!clearAllStorageQuotas && !clearStorage)
                    {
                        InvalidateStorageQuota(owner);
                    }

                    if (!clearAllStorageLimits)
                    {
                        InvalidateStorageLimit(owner);
                    }
                }
            }

            if (clearAllRequestQuotas)
            {
                ClearRequestQuotas();
            }
            else if (dirtyRequestQuotaOwners is not null)
            {
                foreach (var owner in dirtyRequestQuotaOwners)
                {
                    InvalidateRequestQuotaOwner(owner);
                }
            }

            if (clearAllStorageLimits)
            {
                ClearStorageLimits();
            }
            else if (dirtyStorageLimitOwners is not null)
            {
                foreach (var owner in dirtyStorageLimitOwners)
                {
                    InvalidateStorageLimit(owner);
                    if (!clearAllStorageQuotas && !clearStorage)
                    {
                        InvalidateStorageQuota(owner);
                    }
                }
            }

            if (clearStorage)
            {
                ClearOwnerStorage();
                ClearStorageQuotas();
            }
            else
            {
                if (clearAllStorageQuotas)
                {
                    ClearStorageQuotas();
                }

                if (dirtyStorageOwners is not null)
                {
                    foreach (var dirtyOwner in dirtyStorageOwners)
                    {
                        InvalidateOwnerStorage(dirtyOwner);
                        if (!clearAllStorageQuotas)
                        {
                            InvalidateStorageQuota(dirtyOwner);
                        }
                    }
                }

                if (dirtyStorageProjects is not null && !clearAllStorageQuotas)
                {
                    foreach (var dirtyProject in dirtyStorageProjects)
                    {
                        InvalidateProjectStorageQuota(dirtyProject);
                    }
                }

                if (markInFlightStorageDirty)
                {
                    _ownerStorageTracker.MarkAllInFlightDirty();
                    if (!clearAllStorageQuotas)
                    {
                        _storageQuotaTracker.MarkAllInFlightDirty();
                        _projectStorageQuotaTracker.MarkAllInFlightDirty();
                    }
                }
            }
        }

        private static void ClassifyRequestBudgetEntry(
            OpLogEntry entry,
            ref bool clearAllRequestQuotas,
            ref HashSet<string>? dirtyRequestQuotaOwners)
        {
            if (entry.Kind is OpLogKinds.DocumentInsert or OpLogKinds.DocumentUpdate or OpLogKinds.DocumentUpsert)
            {
                if (OpLogProjectParser.TryReadDataString(entry.Payload, "user_id", out var userId)
                    || TryReadRequestBudgetDocOwner(entry.DocId, out userId))
                {
                    (dirtyRequestQuotaOwners ??= new HashSet<string>(StringComparer.Ordinal)).Add(userId);
                    return;
                }
            }
            else if (string.Equals(entry.Kind, OpLogKinds.DocumentDelete, StringComparison.Ordinal))
            {
                if (OpLogProjectParser.TryReadDeleteRef(entry.Payload, "user_id", out var userId)
                    || TryReadRequestBudgetDocOwner(entry.DocId, out userId))
                {
                    (dirtyRequestQuotaOwners ??= new HashSet<string>(StringComparer.Ordinal)).Add(userId);
                    return;
                }
            }

            clearAllRequestQuotas = true;
        }

        private static void ClassifyStorageBudgetEntry(
            OpLogEntry entry,
            ref bool clearAllStorageQuotas,
            ref bool clearAllStorageLimits,
            ref HashSet<string>? dirtyStorageLimitOwners)
        {
            if (entry.Kind is OpLogKinds.DocumentInsert or OpLogKinds.DocumentUpdate or OpLogKinds.DocumentUpsert)
            {
                if (OpLogProjectParser.TryReadDataString(entry.Payload, "user_id", out var userId)
                    || (entry.DocId is { Length: > 0 } docOwner && (userId = docOwner) is not null))
                {
                    (dirtyStorageLimitOwners ??= new HashSet<string>(StringComparer.Ordinal)).Add(userId);
                    return;
                }
            }
            else if (string.Equals(entry.Kind, OpLogKinds.DocumentDelete, StringComparison.Ordinal))
            {
                if (OpLogProjectParser.TryReadDeleteRef(entry.Payload, "user_id", out var userId)
                    || (entry.DocId is { Length: > 0 } docOwner && (userId = docOwner) is not null))
                {
                    (dirtyStorageLimitOwners ??= new HashSet<string>(StringComparer.Ordinal)).Add(userId);
                    return;
                }
            }

            clearAllStorageQuotas = true;
            clearAllStorageLimits = true;
        }

        private void ClassifySubscriptionEntry(
            OpLogEntry entry,
            ref bool clearAllAccounts,
            ref bool clearAllRequestQuotas,
            ref bool clearAllStorageQuotas,
            ref bool clearAllStorageLimits,
            ref HashSet<string>? invalidatedAccountUsers)
        {
            if (entry.Kind is OpLogKinds.DocumentInsert or OpLogKinds.DocumentUpdate or OpLogKinds.DocumentUpsert
                && TryReadSubscriptionDocFields(entry.Payload, out var fields)
                && (fields.UserId is not null || fields.CustomerId is not null || fields.SubscriptionId is not null))
            {
                if (!clearAllAccounts)
                {
                    var clearUnattributed = false;
                    InvalidateAccountTargets(fields.UserId, fields.CustomerId, fields.SubscriptionId, ref invalidatedAccountUsers, ref clearUnattributed);
                    if (clearUnattributed)
                    {
                        clearAllRequestQuotas = true;
                        clearAllStorageQuotas = true;
                        clearAllStorageLimits = true;
                    }
                }

                return;
            }

            clearAllAccounts = true;
        }

        private void ClassifyBillingEventEntry(
            OpLogEntry entry,
            ref bool clearAllAccounts,
            ref bool clearAllRequestQuotas,
            ref bool clearAllStorageQuotas,
            ref bool clearAllStorageLimits,
            ref bool clearKnownEvents,
            ref bool bumpUnextracted,
            ref HashSet<string>? invalidatedAccountUsers)
        {
            if (entry.Kind is OpLogKinds.DocumentDelete or OpLogKinds.CollectionDrop or CommittedOpBatch.CollectionInvalidated)
            {
                clearKnownEvents = true;
                clearAllAccounts = true;
                if (entry.Kind is OpLogKinds.CollectionDrop or CommittedOpBatch.CollectionInvalidated)
                {
                    bumpUnextracted = true;
                }

                return;
            }

            if (entry.Kind is OpLogKinds.DocumentInsert or OpLogKinds.DocumentUpdate or OpLogKinds.DocumentUpsert)
            {
                if (!TryReadBillingEventFields(entry.Payload, out var fields) || !fields.HasNumericEventCreated)
                {
                    bumpUnextracted = true;
                    clearAllAccounts = true;
                    return;
                }

                if (fields.UserId is null && fields.CustomerId is null && fields.SubscriptionId is null)
                {
                    return;
                }

                if (!clearAllAccounts)
                {
                    var clearUnattributed = false;
                    InvalidateAccountTargets(fields.UserId, fields.CustomerId, fields.SubscriptionId, ref invalidatedAccountUsers, ref clearUnattributed);
                    if (clearUnattributed)
                    {
                        clearAllRequestQuotas = true;
                        clearAllStorageQuotas = true;
                        clearAllStorageLimits = true;
                    }
                }

                return;
            }

            clearAllAccounts = true;
        }

        private static bool TryReadRequestBudgetDocOwner(string? docId, out string ownerId)
        {
            if (docId is { Length: > 2 })
            {
                var sep = docId.LastIndexOf('_');
                if (sep > 0)
                {
                    ownerId = docId[..sep];
                    return true;
                }
            }

            ownerId = string.Empty;
            return false;
        }

        private static bool TryReadSubscriptionDocFields(string payload, out SubscriptionDocFields fields)
        {
            fields = default;
            if (string.IsNullOrEmpty(payload))
            {
                return false;
            }

            try
            {
                using var document = JsonDocument.Parse(payload);
                if (document.RootElement.ValueKind != JsonValueKind.Object
                    || !document.RootElement.TryGetProperty("data", out var data)
                    || data.ValueKind != JsonValueKind.Object)
                {
                    return false;
                }

                fields = new SubscriptionDocFields(
                    ReadNonEmptyString(data, "user_id"),
                    ReadNonEmptyString(data, "stripe_customer_id"),
                    ReadNonEmptyString(data, "stripe_subscription_id"));
                return true;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        private static bool TryReadBillingEventFields(string payload, out BillingEventFields fields)
        {
            fields = default;
            if (string.IsNullOrEmpty(payload))
            {
                return false;
            }

            try
            {
                using var document = JsonDocument.Parse(payload);
                if (document.RootElement.ValueKind != JsonValueKind.Object
                    || !document.RootElement.TryGetProperty("data", out var data)
                    || data.ValueKind != JsonValueKind.Object)
                {
                    return false;
                }

                var hasEventCreated = data.TryGetProperty(EventCreatedField, out var createdEl)
                    && createdEl.ValueKind == JsonValueKind.Number;
                fields = new BillingEventFields(
                    hasEventCreated,
                    ReadNonEmptyString(data, RowUserField),
                    ReadNonEmptyString(data, RowCustomerField),
                    ReadNonEmptyString(data, RowSubscriptionField));
                return true;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        private static string? ReadNonEmptyString(JsonElement obj, string name) =>
            obj.TryGetProperty(name, out var element)
            && element.ValueKind == JsonValueKind.String
            && element.GetString() is { Length: > 0 } text
                ? text
                : null;

        private static long EstimateBatchBytes(CommittedOpBatch batch, out bool hasIndexCreate)
        {
            var bytes = 0L;
            var indexCreate = false;
            var entries = batch.Entries;
            for (var i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                if (!indexCreate && string.Equals(entry.Kind, OpLogKinds.IndexCreate, StringComparison.Ordinal))
                {
                    indexCreate = true;
                }

                var payloadLength = entry.Payload?.Length ?? 0;
                bytes += (payloadLength * 2L) + MinBatchEstimateBytes;
            }

            hasIndexCreate = indexCreate;
            return Math.Max(bytes, MinBatchEstimateBytes);
        }

        private void ClassifyProjectStorageEntry(
            OpLogEntry entry,
            ref bool clearStorage,
            ref bool markInFlightStorageDirty,
            ref HashSet<string>? dirtyOwners)
        {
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
                    markInFlightStorageDirty = true;
                }

                return;
            }

            clearStorage = true;
        }

        private void ClassifyProjectScopedStorageEntry(
            OpLogEntry entry,
            ref bool clearStorage,
            ref bool markInFlightStorageDirty,
            ref HashSet<string>? dirtyOwners)
        {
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
                markInFlightStorageDirty = true;
            }
        }
    }
}
