using System.Diagnostics.CodeAnalysis;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Backups;

public readonly record struct BackupStoreReady(int Collections);

public readonly union BackupStoreInitOutcome(BackupStoreReady, BackupStorageFailure);

public readonly union BackupInsertOutcome(BackupInfo, BackupStorageFailure);

public readonly union RestoreEpochValueOutcome(long, BackupStorageFailure);

public sealed record RestoreEpochCommitted(RestoreEpochInfo Epoch, BackupRestoreApplied Applied);

public readonly union RestoreEpochApplyOutcome(RestoreEpochCommitted, BackupConflict, BackupCorrupt, BackupStorageFailure);

public sealed partial class BackupStore(DocumentEngine engine) : IDisposable
{
    public const string BackupsCollection = "backups";

    public const string RestoreEpochsCollection = "db_restore_epochs";

    public const int MaxListed = 1000;

    public const int EpochCacheCapacity = BoundedLruCache<long>.DefaultCapacity;

    private readonly SemaphoreSlim _epochGate = new(1, 1);
    private readonly BoundedLruCache<long> _cachedEpochs = new(EpochCacheCapacity);
    private readonly BackupInfoCache _backupCache = new(engine);

    public async ValueTask<RestoreEpochValueOutcome> GetAuthoritativeEpochAsync(string databaseKey, CancellationToken cancellationToken)
    {
        if (_cachedEpochs.TryGet(databaseKey, out var cached))
        {
            return cached;
        }

        var current = await GetRestoreEpochAsync(databaseKey, cancellationToken);
        return current switch
        {
            RestoreEpochInfo info => info.Epoch,
            BackupStorageFailure failure => failure,
        };
    }

    public void UpdateCachedRestoreEpoch(string databaseKey, long epoch)
    {
        if (epoch > 0)
        {
            _cachedEpochs.Merge(databaseKey, epoch, static (current, next) => Math.Max(current, next));
        }
    }

    public void ForgetCachedRestoreEpoch(string databaseKey) => _cachedEpochs.Remove(databaseKey);

    public async ValueTask<RestoreEpochApplyOutcome> ApplyWithNextEpochAsync(
        string databaseKey,
        string backupId,
        string restoredByNode,
        Func<long, CancellationToken, ValueTask<BackupApplyOutcome>> apply,
        Func<BackupRestoreApplied, long> restoredHlc,
        long localEpoch,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(apply);
        ArgumentNullException.ThrowIfNull(restoredHlc);
        ArgumentNullException.ThrowIfNull(timeProvider);
        if (!Identifiers.IsValidDocumentId(databaseKey))
        {
            return new BackupStorageFailure($"Database key '{databaseKey}' cannot be stored as a restore-epoch id.");
        }

        await _epochGate.WaitAsync(cancellationToken);
        try
        {
            var current = await GetRestoreEpochAsync(databaseKey, cancellationToken);
            return current switch
            {
                RestoreEpochInfo info when Math.Max(info.Epoch, localEpoch) == long.MaxValue =>
                    new BackupStorageFailure("The current restore epoch cannot be advanced."),
                RestoreEpochInfo info => await ApplyAndRecordAsync(Math.Max(info.Epoch, localEpoch) + 1, databaseKey, backupId, restoredByNode, apply, restoredHlc, timeProvider, cancellationToken),
                BackupStorageFailure failure => failure,
            };
        }
        finally
        {
            _epochGate.Release();
        }
    }

    private async ValueTask<RestoreEpochApplyOutcome> ApplyAndRecordAsync(
        long nextEpoch,
        string databaseKey,
        string backupId,
        string restoredByNode,
        Func<long, CancellationToken, ValueTask<BackupApplyOutcome>> apply,
        Func<BackupRestoreApplied, long> restoredHlc,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var applied = await apply(nextEpoch, cancellationToken);
        return applied switch
        {
            BackupRestoreApplied done => await RecordAppliedEpochAsync(
                new RestoreEpochInfo(databaseKey, done.RestoreEpoch, backupId, restoredByNode, restoredHlc(done), timeProvider.GetUtcNow()),
                done,
                CancellationToken.None),
            BackupConflict conflict => conflict,
            BackupCorrupt corrupt => corrupt,
            BackupStorageFailure failure => failure,
        };
    }

    private async ValueTask<RestoreEpochApplyOutcome> RecordAppliedEpochAsync(RestoreEpochInfo info, BackupRestoreApplied applied, CancellationToken cancellationToken)
    {
        var written = await WriteEpochAsync(info, cancellationToken);
        return written switch
        {
            RestoreEpochInfo epoch => new RestoreEpochCommitted(RememberOwnRestore(epoch), applied),
            BackupStorageFailure failure => new BackupStorageFailure($"Database restored at epoch {info.Epoch} but the restore epoch was not recorded: {failure.Message}"),
        };
    }

    public async ValueTask<BackupStoreInitOutcome> InitializeAsync(CancellationToken cancellationToken)
    {
        var backupsDef = BackupsDefinition();
        var backups = await EnsureAsync(backupsDef, cancellationToken)
            ?? await EnsureFieldsAsync(backupsDef, cancellationToken);
        if (backups is { } backupsFailure)
        {
            return backupsFailure;
        }

        var epochs = await EnsureAsync(RestoreEpochsDefinition(), cancellationToken);
        if (epochs is { } epochsFailure)
        {
            return epochsFailure;
        }

        return new BackupStoreReady(2);
    }

    public async ValueTask<BackupInsertOutcome> InsertAsync(BackupRecord record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        var values = BuildRecordValues(record);
        var epoch = _backupCache.CaptureEpoch();
        var inserted = await engine.InsertDocumentAsync(
            SystemStore.SystemDb,
            BackupsCollection,
            SystemDocuments.BuildJson(values),
            record.Id,
            cancellationToken);
        return inserted switch
        {
            StoredDocument document => CacheCompleted(ToInfo(document), epoch),
            CollectionNotFound nf => new BackupStorageFailure($"Collection '{nf.Name}' is missing; call InitializeAsync first."),
            DocumentNotFound dnf => new BackupStorageFailure($"Backup '{dnf.Id}' vanished during insert."),
            EngineValidationFailure v => new BackupStorageFailure(v.Message),
            UniqueConstraintFailure u => new BackupStorageFailure(u.Detail),
            ForeignKeyFailure fk => new BackupStorageFailure($"Project '{record.ProjectId}' does not exist: {fk.Detail}"),
            StorageFailure s => new BackupStorageFailure(s.Detail),
        };
    }

    public async ValueTask<BackupInsertOutcome> UpdateAsync(BackupRecord record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        var values = BuildRecordValues(record);
        var epoch = _backupCache.CaptureEpoch();
        var updated = await engine.UpdateDocumentAsync(
            SystemStore.SystemDb,
            BackupsCollection,
            record.Id,
            SystemDocuments.BuildJson(values),
            partial: false,
            cancellationToken);
        return updated switch
        {
            StoredDocument document => CacheCompleted(ToInfo(document), epoch),
            CollectionNotFound nf => new BackupStorageFailure($"Collection '{nf.Name}' is missing; call InitializeAsync first."),
            DocumentNotFound dnf => new BackupStorageFailure($"Backup '{dnf.Id}' vanished during update."),
            EngineValidationFailure v => new BackupStorageFailure(v.Message),
            UniqueConstraintFailure u => new BackupStorageFailure(u.Detail),
            ForeignKeyFailure fk => new BackupStorageFailure($"Project '{record.ProjectId}' does not exist: {fk.Detail}"),
            StorageFailure s => new BackupStorageFailure(s.Detail),
        };
    }

    private static Dictionary<string, object?> BuildRecordValues(BackupRecord record)
    {
        var values = new Dictionary<string, object?>
        {
            ["project_id"] = record.ProjectId,
            ["database_name"] = record.DatabaseName,
            ["database_key"] = record.DatabaseKey,
            ["status"] = record.Status,
            ["storage_backend"] = record.StorageBackend,
            ["object_key"] = record.ObjectKey,
            ["raw_bytes"] = record.RawBytes,
            ["compressed_bytes"] = record.CompressedBytes,
            ["last_seq"] = record.LastSeq,
            ["max_hlc"] = record.MaxHlc,
            ["created_by_node"] = record.CreatedByNode,
            ["format"] = string.IsNullOrEmpty(record.Format) ? BackupFormat.Full : record.Format,
            ["chain_depth"] = record.ChainDepth,
        };
        AddIfPresent(values, "raw_sha256", record.RawSha256);
        AddIfPresent(values, "compressed_sha256", record.CompressedSha256);
        AddIfPresent(values, "label", record.Label);
        AddIfPresent(values, "base_backup_id", record.BaseBackupId);
        AddIfPresent(values, "parent_backup_id", record.ParentBackupId);
        return values;
    }

    public ValueTask<BackupLookupOutcome> GetAsync(
        string projectId,
        string databaseName,
        string backupId,
        CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDocumentId(backupId))
        {
            return ValueTask.FromResult<BackupLookupOutcome>(new BackupNotFound($"Backup '{backupId}' not found."));
        }

        if (_backupCache.TryGet(backupId, out var cached))
        {
            return ValueTask.FromResult<BackupLookupOutcome>(
                string.Equals(cached.ProjectId, projectId, StringComparison.Ordinal)
                && string.Equals(cached.DatabaseName, databaseName, StringComparison.Ordinal)
                    ? cached
                    : new BackupNotFound($"Backup '{backupId}' not found."));
        }

        return GetSlowAsync(projectId, databaseName, backupId, cancellationToken);
    }

    private async ValueTask<BackupLookupOutcome> GetSlowAsync(
        string projectId,
        string databaseName,
        string backupId,
        CancellationToken cancellationToken)
    {
        var epoch = _backupCache.CaptureEpoch();
        var found = await engine.GetDocumentAsync(SystemStore.SystemDb, BackupsCollection, backupId, cancellationToken: cancellationToken);
        return found switch
        {
            StoredDocument document when Matches(document, projectId, databaseName) => CacheCompleted(ToInfo(document), epoch),
            StoredDocument => new BackupNotFound($"Backup '{backupId}' not found."),
            DocumentNotFound => new BackupNotFound($"Backup '{backupId}' not found."),
            CollectionNotFound => new BackupNotFound($"Backup '{backupId}' not found."),
            EngineValidationFailure => new BackupNotFound($"Backup '{backupId}' not found."),
            StorageFailure s => new BackupStorageFailure(s.Detail),
        };
    }

    public async ValueTask<BackupListOutcome> ListAsync(string projectId, string databaseName, CancellationToken cancellationToken)
    {
        var page = await ListPageAsync(projectId, databaseName, null, cancellationToken);
        return page switch
        {
            BackupPage found => new BackupListResponse(found.Items),
            BackupStorageFailure failure => failure,
        };
    }

    internal sealed record BackupPage(IReadOnlyList<BackupInfo> Items, string? NextCursor);

    internal readonly union BackupPageOutcome(BackupPage, BackupStorageFailure);

    internal async ValueTask<BackupLookupOutcome> FindLatestCompletedAsync(string projectId, string databaseName, CancellationToken cancellationToken)
    {
        string? cursor = null;
        do
        {
            switch (await ListPageAsync(projectId, databaseName, cursor, cancellationToken))
            {
                case BackupStorageFailure failure:
                    return failure;
                case BackupPage page:
                    if (page.Items.FirstOrDefault(static item => item.Status == BackupStatus.Completed) is { } latest)
                    {
                        return latest;
                    }

                    cursor = page.NextCursor;
                    break;
            }
        }
        while (cursor is not null);
        return new BackupNotFound(databaseName);
    }

    internal async ValueTask<BackupPageOutcome> ListPageAsync(string projectId, string databaseName, string? cursor, CancellationToken cancellationToken)
    {
        var filter = new FilterNode(
            FilterOperator.And,
            Children:
            [
                new FilterNode(FilterOperator.Eq, "project_id", SystemDocuments.ToElement(projectId)),
                new FilterNode(FilterOperator.Eq, "database_name", SystemDocuments.ToElement(databaseName)),
            ]);
        var listed = await engine.QueryAsync(
            SystemStore.SystemDb,
            BackupsCollection,
            new QueryRequest(Where: filter, Sort: [new SortSpec("createdAt", SortDirection.Desc)], Limit: MaxListed, Cursor: cursor, IncludeTotal: false),
            cancellationToken);
        return listed switch
        {
            QueryResponse response => new BackupPage([.. response.Items.Select(ToInfo)], response.NextCursor),
            CollectionNotFound => new BackupPage([], null),
            EngineValidationFailure v => new BackupStorageFailure(v.Message),
            StorageFailure s => new BackupStorageFailure(s.Detail),
        };
    }

    public async ValueTask<BackupRecordOutcome> DeleteAsync(string backupId, CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDocumentId(backupId))
        {
            return new BackupRemoved(backupId);
        }

        var deleted = await engine.DeleteDocumentAsync(SystemStore.SystemDb, BackupsCollection, backupId, cancellationToken);
        return deleted switch
        {
            DocumentDeleted => new BackupRemoved(backupId),
            DocumentNotFound => new BackupRemoved(backupId),
            CollectionNotFound => new BackupRemoved(backupId),
            ForeignKeyFailure fk => new BackupStorageFailure(fk.Detail),
            StorageFailure s => new BackupStorageFailure(s.Detail),
        };
    }

    public async ValueTask<RestoreEpochOutcome> GetRestoreEpochAsync(string databaseKey, CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDocumentId(databaseKey))
        {
            return Unrestored(databaseKey);
        }

        var found = await engine.GetDocumentAsync(SystemStore.SystemDb, RestoreEpochsCollection, databaseKey, cancellationToken: cancellationToken);
        return found switch
        {
            StoredDocument document => await KnownEpochAsync(ToEpoch(document), cancellationToken),
            DocumentNotFound => CacheEpoch(Unrestored(databaseKey)),
            CollectionNotFound => Unrestored(databaseKey),
            EngineValidationFailure => Unrestored(databaseKey),
            StorageFailure s => new BackupStorageFailure(s.Detail),
        };
    }

    public void ClearCachedEpoch(string databaseKey)
    {
        if (!Identifiers.IsValidDocumentId(databaseKey))
        {
            return;
        }

        _cachedEpochs.Remove(databaseKey);
        _ownRestores.Remove(databaseKey);
    }

    public async ValueTask<BackupRecordOutcome> DeleteRestoreEpochAsync(string databaseKey, CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDocumentId(databaseKey))
        {
            return new BackupRemoved(databaseKey);
        }

        var deleted = await engine.DeleteDocumentAsync(SystemStore.SystemDb, RestoreEpochsCollection, databaseKey, cancellationToken);
        _cachedEpochs.Remove(databaseKey);
        _ownRestores.Remove(databaseKey);
        return deleted switch
        {
            DocumentDeleted => new BackupRemoved(databaseKey),
            DocumentNotFound => new BackupRemoved(databaseKey),
            CollectionNotFound => new BackupRemoved(databaseKey),
            ForeignKeyFailure fk => new BackupStorageFailure(fk.Detail),
            StorageFailure s => new BackupStorageFailure(s.Detail),
        };
    }

    public void Dispose()
    {
        _backupCache.Dispose();
        _epochGate.Dispose();
    }

    private BackupInfo CacheCompleted(BackupInfo info, long epoch)
    {
        if (string.Equals(info.Status, BackupStatus.Completed, StringComparison.Ordinal))
        {
            _backupCache.Set(info.Id, info, epoch);
        }

        return info;
    }

    private sealed class BackupInfoCache : IDisposable
    {
        private const int MaxEntries = 4_096;

        private readonly EventInvalidatedCache<string, BackupInfo> _entries = new(MaxEntries, StringComparer.Ordinal);
        private readonly IDisposable _localCommitSub;
        private readonly IDisposable _remoteApplySub;
        private readonly IDisposable _restoredSub;

        public BackupInfoCache(DocumentEngine engine)
        {
            _localCommitSub = engine.AddLocalCommitListener(OnCommit);
            _remoteApplySub = engine.AddRemoteApplyListener(OnCommit);
            _restoredSub = engine.AddDatabaseRestoredListener(OnDatabaseRestored);
        }

        public long CaptureEpoch() => _entries.CaptureEpoch();

        public bool TryGet(string backupId, [NotNullWhen(true)] out BackupInfo? info) =>
            _entries.TryGet(backupId, out info);

        public void Set(string backupId, BackupInfo info, long epoch) =>
            _entries.Set(backupId, info, epoch);

        public void Dispose()
        {
            _localCommitSub.Dispose();
            _remoteApplySub.Dispose();
            _restoredSub.Dispose();
        }

        private void OnCommit(CommittedOpBatch batch)
        {
            if (!string.Equals(batch.DatabaseKey, SystemStore.SystemDb, StringComparison.Ordinal))
            {
                return;
            }

            for (var i = 0; i < batch.Entries.Count; i++)
            {
                var entry = batch.Entries[i];
                if (string.Equals(entry.Collection, BackupsCollection, StringComparison.Ordinal))
                {
                    if (string.Equals(entry.Kind, OpLogKinds.DocumentInsert, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    if (entry.DocId is { } id)
                    {
                        _entries.Invalidate(id);
                    }
                    else
                    {
                        _entries.Clear();
                        return;
                    }
                }
                else if (string.Equals(entry.Collection, SystemStore.ProjectsCol, StringComparison.Ordinal)
                    && entry.Kind is OpLogKinds.DocumentDelete or OpLogKinds.CollectionDrop)
                {
                    _entries.Clear();
                    return;
                }
            }
        }

        private void OnDatabaseRestored(DatabaseRestoredEvent restored)
        {
            if (string.Equals(restored.DatabaseKey, SystemStore.SystemDb, StringComparison.Ordinal))
            {
                _entries.Clear();
            }
        }
    }

    private static RestoreEpochInfo Unrestored(string databaseKey) => new(databaseKey, 0, null, null, 0, null);

    private async ValueTask<RestoreEpochOutcome> WriteEpochAsync(RestoreEpochInfo info, CancellationToken cancellationToken)
    {
        var values = new Dictionary<string, object?>
        {
            ["database_key"] = info.DatabaseKey,
            ["epoch"] = info.Epoch,
            ["restored_hlc"] = info.RestoredHlc,
        };
        AddIfPresent(values, "backup_id", info.BackupId);
        AddIfPresent(values, "restored_by_node", info.RestoredByNode);
        if (info.RestoredAt is { } restoredAt)
        {
            values["restored_at"] = SystemDocuments.Timestamp(restoredAt);
        }

        var written = await engine.UpsertDocumentAsync(
            SystemStore.SystemDb,
            RestoreEpochsCollection,
            info.DatabaseKey,
            SystemDocuments.BuildJson(values),
            cancellationToken);
        return written switch
        {
            StoredDocument document => CacheEpoch(ToEpoch(document)),
            CollectionNotFound nf => new BackupStorageFailure($"Collection '{nf.Name}' is missing; call InitializeAsync first."),
            DocumentNotFound dnf => new BackupStorageFailure($"Restore epoch '{dnf.Id}' vanished during write."),
            EngineValidationFailure v => new BackupStorageFailure(v.Message),
            UniqueConstraintFailure u => new BackupStorageFailure(u.Detail),
            ForeignKeyFailure fk => new BackupStorageFailure(fk.Detail),
            StorageFailure s => new BackupStorageFailure(s.Detail),
        };
    }

    private RestoreEpochInfo CacheEpoch(RestoreEpochInfo info)
    {
        _cachedEpochs.Merge(info.DatabaseKey, info.Epoch, static (current, next) => Math.Max(current, next));
        return info;
    }

    private async ValueTask<BackupStorageFailure?> EnsureAsync(CreateCollectionRequest request, CancellationToken cancellationToken)
    {
        var created = await engine.CreateCollectionAsync(SystemStore.SystemDb, request, cancellationToken);
        return created switch
        {
            CollectionDefinition => null,
            CollectionAlreadyExists => null,
            EngineValidationFailure v => new BackupStorageFailure($"Invalid {request.Name} schema: {v.Message}"),
            StorageFailure s => new BackupStorageFailure(s.Detail),
        };
    }

    private async ValueTask<BackupStorageFailure?> EnsureFieldsAsync(CreateCollectionRequest request, CancellationToken cancellationToken)
    {
        var existing = await engine.GetCollectionAsync(SystemStore.SystemDb, request.Name, cancellationToken);
        return existing switch
        {
            CollectionDefinition definition => await EnsureMissingFieldsAsync(request, definition, cancellationToken),
            CollectionNotFound => null,
            StorageFailure s => new BackupStorageFailure(s.Detail),
        };
    }

    private async ValueTask<BackupStorageFailure?> EnsureMissingFieldsAsync(
        CreateCollectionRequest request,
        CollectionDefinition definition,
        CancellationToken cancellationToken)
    {
        foreach (var field in request.Fields ?? [])
        {
            if (definition.Fields.Any(candidate => string.Equals(candidate.Name, field.Name, StringComparison.Ordinal)))
            {
                continue;
            }

            var added = await engine.AddFieldAsync(
                SystemStore.SystemDb,
                request.Name,
                field with { Required = false },
                cancellationToken);
            BackupStorageFailure? failure = added switch
            {
                CollectionDefinition => null,
                CollectionNotFound nf => new BackupStorageFailure($"Collection '{nf.Name}' is missing."),
                EngineValidationFailure v => new BackupStorageFailure($"Adding {request.Name}.{field.Name} failed: {v.Message}"),
                UniqueConstraintFailure u => new BackupStorageFailure(u.Detail),
                ForeignKeyFailure fk => new BackupStorageFailure(fk.Detail),
                StorageFailure s => new BackupStorageFailure(s.Detail),
            };
            if (failure is not null)
            {
                return failure;
            }
        }

        return null;
    }

    private static CreateCollectionRequest BackupsDefinition() => new(
        BackupsCollection,
        CollectionMode.Schema,
        [
            new FieldDefinition("project_id", FieldType.Ref, Required: true, RefCollection: "projects", OnDelete: OnDeleteAction.Cascade),
            new FieldDefinition("database_name", FieldType.Text, Required: true),
            new FieldDefinition("database_key", FieldType.Text, Required: true),
            new FieldDefinition("status", FieldType.Text, Required: true, AllowedValues: [BackupStatus.Completed, BackupStatus.Failed]),
            new FieldDefinition("storage_backend", FieldType.Text, Required: true, AllowedValues: [BackupBackend.S3, BackupBackend.Local]),
            new FieldDefinition("object_key", FieldType.Text, Required: true),
            new FieldDefinition("raw_bytes", FieldType.Whole),
            new FieldDefinition("compressed_bytes", FieldType.Whole),
            new FieldDefinition("raw_sha256", FieldType.Text),
            new FieldDefinition("compressed_sha256", FieldType.Text),
            new FieldDefinition("last_seq", FieldType.Whole),
            new FieldDefinition("max_hlc", FieldType.Whole),
            new FieldDefinition("created_by_node", FieldType.Text, Required: true),
            new FieldDefinition("label", FieldType.Text, MaxLength: BackupService.MaxLabelLength),
            new FieldDefinition("format", FieldType.Text, AllowedValues: [BackupFormat.Full, BackupFormat.Incremental]),
            new FieldDefinition("base_backup_id", FieldType.Text),
            new FieldDefinition("parent_backup_id", FieldType.Text),
            new FieldDefinition("chain_depth", FieldType.Whole),
        ],
        [
            new IndexDefinition("project_db", ["project_id", "database_name"]),
        ]);

    private static CreateCollectionRequest RestoreEpochsDefinition() => new(
        RestoreEpochsCollection,
        CollectionMode.Schema,
        [
            new FieldDefinition("database_key", FieldType.Text, Required: true, Unique: true),
            new FieldDefinition("epoch", FieldType.Whole, Required: true),
            new FieldDefinition("backup_id", FieldType.Text),
            new FieldDefinition("restored_by_node", FieldType.Text),
            new FieldDefinition("restored_hlc", FieldType.Whole),
            new FieldDefinition("restored_at", FieldType.DateTime),
        ]);

    private static bool Matches(StoredDocument document, string projectId, string databaseName) =>
        string.Equals(SystemDocuments.ReadString(document, "project_id"), projectId, StringComparison.Ordinal)
        && string.Equals(SystemDocuments.ReadString(document, "database_name"), databaseName, StringComparison.Ordinal);

    private static void AddIfPresent(Dictionary<string, object?> values, string field, string? value)
    {
        if (!string.IsNullOrEmpty(value))
        {
            values[field] = value;
        }
    }

    private static BackupInfo ToInfo(StoredDocument document) => new(
        document.Id,
        SystemDocuments.ReadRequiredString(document, "project_id"),
        SystemDocuments.ReadRequiredString(document, "database_name"),
        SystemDocuments.ReadRequiredString(document, "database_key"),
        SystemDocuments.ReadRequiredString(document, "status"),
        SystemDocuments.ReadRequiredString(document, "storage_backend"),
        SystemDocuments.ReadRequiredString(document, "object_key"),
        SystemDocuments.ReadLong(document, "raw_bytes"),
        SystemDocuments.ReadLong(document, "compressed_bytes"),
        SystemDocuments.ReadString(document, "raw_sha256"),
        SystemDocuments.ReadString(document, "compressed_sha256"),
        SystemDocuments.ReadLong(document, "last_seq"),
        SystemDocuments.ReadLong(document, "max_hlc"),
        SystemDocuments.ReadRequiredString(document, "created_by_node"),
        SystemDocuments.ReadString(document, "label"),
        document.CreatedAt)
    {
        Format = SystemDocuments.ReadString(document, "format") is { Length: > 0 } format ? format : BackupFormat.Full,
        BaseBackupId = SystemDocuments.ReadString(document, "base_backup_id"),
        ParentBackupId = SystemDocuments.ReadString(document, "parent_backup_id"),
        ChainDepth = (int)SystemDocuments.ReadLong(document, "chain_depth"),
    };

    private static RestoreEpochInfo ToEpoch(StoredDocument document) => new(
        SystemDocuments.ReadString(document, "database_key") ?? document.Id,
        SystemDocuments.ReadLong(document, "epoch"),
        SystemDocuments.ReadString(document, "backup_id"),
        SystemDocuments.ReadString(document, "restored_by_node"),
        SystemDocuments.ReadLong(document, "restored_hlc"),
        SystemDocuments.ReadTimestamp(document, "restored_at"));
}
