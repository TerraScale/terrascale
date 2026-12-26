using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Server.Features.Auth;

namespace TerraScale.Server.Infrastructure;

public sealed partial class SystemStore
{
    internal const string DeletingAtField = "deleting_at";

    private const int ProjectDatabasePageSize = 500;

    private const int ProjectPurgeBatchSize = 500;

    private const int PendingProjectDeletionLimit = 100;

    private static readonly FilterNode NotMarkedForDeletion = new(FilterOperator.IsNull, DeletingAtField);

    private static FilterNode Unmarked(FilterNode filter) =>
        new(FilterOperator.And, Children: [filter, NotMarkedForDeletion]);

    private static bool IsMarkedForDeletion(StoredDocument project) =>
        project.Data.TryGetValue(DeletingAtField, out var at) && at.ValueKind == JsonValueKind.String;

    private readonly union KeyProjectOutcome(bool, SystemStorageError);

    private async ValueTask<KeyProjectOutcome> ReadKeyProjectAsync(string projectId, CancellationToken cancellationToken)
    {
        if (PlatformIdentity.IsPlatformProject(projectId))
        {
            return true;
        }

        if (authCache.IsProjectDeleted(projectId))
        {
            return false;
        }

        var found = await engine.GetDocumentAsync(SystemDb, ProjectsCol, projectId, cancellationToken: cancellationToken);
        return found switch
        {
            StoredDocument doc => !IsMarkedForDeletion(doc),
            DocumentNotFound => false,
            EngineValidationFailure => false,
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask EnsureProjectDeletionFieldAsync(CancellationToken cancellationToken)
    {
        var existing = await engine.GetCollectionAsync(SystemDb, ProjectsCol, cancellationToken);
        var definition = existing switch
        {
            CollectionDefinition found => found,
            CollectionNotFound nf => throw new InvalidOperationException($"System collection '{nf.Name}' is missing."),
            StorageFailure s => throw new InvalidOperationException($"System storage failed: {s.Detail}"),
        };
        if (definition.Fields.Any(static field => string.Equals(field.Name, DeletingAtField, StringComparison.Ordinal)))
        {
            return;
        }

        var added = await engine.AddFieldAsync(SystemDb, ProjectsCol, new FieldDefinition(DeletingAtField, FieldType.DateTime), cancellationToken);
        _ = added switch
        {
            CollectionDefinition => 0,
            CollectionNotFound nf => throw new InvalidOperationException($"System collection '{nf.Name}' is missing."),
            EngineValidationFailure v => throw new InvalidOperationException($"System schema invalid: {v.Message}"),
            UniqueConstraintFailure u => throw new InvalidOperationException($"System schema invalid: {u.Detail}"),
            ForeignKeyFailure fk => throw new InvalidOperationException($"System schema invalid: {fk.Detail}"),
            StorageFailure s => throw new InvalidOperationException($"System storage failed: {s.Detail}"),
        };
    }

    public async ValueTask<ProjectDeleteOutcome> DeleteProjectAsync(string projectId, CancellationToken cancellationToken)
    {
        var begun = await BeginProjectDeletionAsync(projectId, cancellationToken);
        return begun switch
        {
            bool => await PurgeDeletedProjectAsync(projectId, cancellationToken),
            SystemNotFound => await PurgeDeletedProjectAsync(projectId, cancellationToken),
            SystemConflict conflict => conflict,
            SystemBusy busy => busy,
            SystemStorageError s => s,
        };
    }

    public async ValueTask<ProjectDeleteOutcome> BeginProjectDeletionAsync(string projectId, CancellationToken cancellationToken)
    {
        if (PlatformIdentity.IsPlatformProject(projectId))
        {
            return new SystemConflict("The internal terrascale project cannot be deleted.");
        }

        var res = await engine.GetDocumentAsync(SystemDb, ProjectsCol, projectId, cancellationToken: cancellationToken);
        return res switch
        {
            StoredDocument doc when IsMarkedForDeletion(doc) => new SystemNotFound($"Project '{projectId}' not found."),
            StoredDocument => await MarkProjectForDeletionAsync(projectId, cancellationToken),
            DocumentNotFound => new SystemNotFound($"Project '{projectId}' not found."),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure => new SystemNotFound($"Project '{projectId}' not found."),
            StorageFailure { Kind: StorageContended } => ProjectBusy(),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<ProjectDeleteOutcome> MarkProjectForDeletionAsync(string projectId, CancellationToken cancellationToken)
    {
        var patch = BuildJson(new Dictionary<string, object?>
        {
            [DeletingAtField] = Features.Tiering.SystemDocuments.Timestamp(timeProvider.GetUtcNow()),
            ["personal_owner"] = null,
            ["name"] = $"deleted_{projectId.ToLowerInvariant()}",
        });
        var updated = await engine.UpdateDocumentAsync(SystemDb, ProjectsCol, projectId, patch, partial: true, cancellationToken);
        return updated switch
        {
            StoredDocument => true,
            DocumentNotFound => new SystemNotFound($"Project '{projectId}' not found."),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure { Kind: StorageContended } => ProjectBusy(),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<ProjectDeleteOutcome> PurgeDeletedProjectAsync(string projectId, CancellationToken cancellationToken)
    {
        using var lease = await _projectDatabaseGates.AcquireAsync(projectId, cancellationToken);
        var res = await engine.GetDocumentAsync(SystemDb, ProjectsCol, projectId, cancellationToken: cancellationToken);
        return res switch
        {
            StoredDocument doc when IsMarkedForDeletion(doc) => await PurgeMarkedProjectAsync(projectId, cancellationToken),
            StoredDocument => new SystemConflict($"Project '{projectId}' is not marked for deletion."),
            DocumentNotFound => new SystemNotFound($"Project '{projectId}' not found."),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure => new SystemNotFound($"Project '{projectId}' not found."),
            StorageFailure { Kind: StorageContended } => ProjectBusy(),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<PendingProjectDeletionsOutcome> ListPendingProjectDeletionsAsync(CancellationToken cancellationToken)
    {
        var marked = new FilterNode(FilterOperator.IsNull, DeletingAtField, JsonSerializer.SerializeToElement(false, ServerJson.Options));
        var res = await engine.QueryAsync(
            SystemDb,
            ProjectsCol,
            new QueryRequest(
                Where: marked,
                Select: ["id"],
                Sort: [new SortSpec(DeletingAtField), new SortSpec("id")],
                Limit: PendingProjectDeletionLimit,
                IncludeTotal: false),
            cancellationToken);
        return res switch
        {
            QueryResponse r => (IReadOnlyList<string>)r.Items.Select(static doc => doc.Id).ToArray(),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private static SystemBusy ProjectBusy() => new("The project could not be deleted right now; retry shortly.");

    private async ValueTask<ProjectDeleteOutcome> PurgeMarkedProjectAsync(string projectId, CancellationToken cancellationToken)
    {
        var keys = await PurgeProjectRowsAsync(ApiKeysCol, "project_id", projectId, cancellationToken);
        if (keys is not bool)
        {
            return keys;
        }

        var databases = FromDatabaseRemoval(await DeleteProjectDatabasesAsync(projectId, cancellationToken));
        if (databases is not bool)
        {
            return databases;
        }

        if (await PurgeProjectClientsAsync(projectId, cancellationToken) is { } clients)
        {
            return clients;
        }

        var history = await PurgeProjectCollectionsAsync(projectId, cancellationToken);
        if (history is not bool)
        {
            return history;
        }

        var late = FromDatabaseRemoval(await DeleteProjectDatabasesAsync(projectId, cancellationToken));
        if (late is not bool)
        {
            return late;
        }

        return await DeleteProjectRecordAsync(projectId, cancellationToken);
    }

    private static ProjectDeleteOutcome FromDatabaseRemoval(DatabaseDeleteOutcome removed) => removed switch
    {
        bool done => done,
        SystemNotFound nf => nf,
        SystemConflict conflict => conflict,
        SystemBusy busy => busy,
        SystemStorageError s => s,
    };

    private async ValueTask<ProjectDeleteOutcome> PurgeProjectCollectionsAsync(string projectId, CancellationToken cancellationToken)
    {
        var listed = await engine.ListCollectionsAsync(SystemDb, cancellationToken);
        return listed switch
        {
            IReadOnlyList<CollectionDefinition> collections => await PurgeProjectChildrenAsync(collections, projectId, cancellationToken),
            StorageFailure { Kind: StorageContended } => ProjectBusy(),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<ProjectDeleteOutcome> PurgeProjectChildrenAsync(
        IReadOnlyList<CollectionDefinition> collections,
        string projectId,
        CancellationToken cancellationToken)
    {
        var referenced = collections
            .SelectMany(static collection => collection.Fields
                .Where(field => IsCascadingRef(field) && !string.Equals(field.RefCollection, collection.Name, StringComparison.Ordinal))
                .Select(static field => field.RefCollection))
            .ToHashSet(StringComparer.Ordinal);
        var children = collections
            .Where(static collection => !string.Equals(collection.Name, DatabasesCol, StringComparison.Ordinal))
            .OrderBy(collection => referenced.Contains(collection.Name))
            .SelectMany(static collection => collection.Fields
                .Where(static field => IsCascadingRef(field) && string.Equals(field.RefCollection, ProjectsCol, StringComparison.Ordinal))
                .Select(field => (Collection: collection.Name, Field: field.Name)))
            .ToArray();
        foreach (var (collection, field) in children)
        {
            var purged = await PurgeProjectRowsAsync(collection, field, projectId, cancellationToken);
            if (purged is not bool)
            {
                return purged;
            }
        }

        return true;
    }

    private static bool IsCascadingRef(FieldDefinition field) =>
        field is { Type: FieldType.Ref, OnDelete: OnDeleteAction.Cascade };

    private async ValueTask<ProjectDeleteOutcome> PurgeProjectRowsAsync(
        string collection,
        string field,
        string projectId,
        CancellationToken cancellationToken)
    {
        var query = new QueryRequest(
            Where: new FilterNode(FilterOperator.Eq, field, ToElement(projectId)),
            Select: ["id"],
            Limit: ProjectPurgeBatchSize,
            IncludeTotal: false);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var found = await engine.QueryAsync(SystemDb, collection, query, cancellationToken);
            var listed = found switch
            {
                QueryResponse response => (DocumentPageOutcome)(IReadOnlyList<StoredDocument>)response.Items,
                CollectionNotFound nf => new SystemStorageError(nf.Name),
                EngineValidationFailure v => new SystemStorageError(v.Message),
                StorageFailure s => new SystemStorageError(s.Detail),
            };
            if (listed is SystemStorageError queryFailure)
            {
                return queryFailure;
            }

            var rows = listed is IReadOnlyList<StoredDocument> page ? page : [];
            if (rows.Count == 0)
            {
                return true;
            }

            var removed = await engine.DeleteManyAsync(
                SystemDb,
                collection,
                new BulkDeleteRequest(ProjectIdsFilter(rows.Select(static row => row.Id).ToArray())),
                cancellationToken);
            var failure = removed switch
            {
                BulkWriteResponse { Affected: > 0 } => (ProjectDeleteOutcome?)null,
                BulkWriteResponse => new SystemStorageError($"No rows of '{collection}' could be removed. Retry the deletion."),
                BulkWriteLimitExceeded => new SystemStorageError($"Too many rows of '{collection}' to remove at once. Retry the deletion."),
                CollectionNotFound nf => new SystemStorageError(nf.Name),
                EngineValidationFailure v => new SystemStorageError(v.Message),
                UniqueConstraintFailure u => new SystemStorageError(u.Detail),
                ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
                StorageFailure { Kind: StorageContended } => ProjectBusy(),
                StorageFailure s => new SystemStorageError(s.Detail),
            };
            if (failure is { } stop)
            {
                return stop;
            }
        }
    }

    private async ValueTask<SystemStorageError?> PurgeProjectClientsAsync(string projectId, CancellationToken cancellationToken)
    {
        if (!PlatformStorage.IsSplit)
        {
            return null;
        }

        var filter = new FilterNode(FilterOperator.Eq, "project_id", ToElement(projectId));
        for (var page = 0; page < MaxAccountProjectPages; page++)
        {
            var found = await engine.QueryAsync(
                AuthDb,
                AuthStore.OAuthClientsCol,
                new QueryRequest(Where: filter, Select: ["id"], Limit: AccountProjectPageSize, IncludeTotal: false),
                cancellationToken);
            var listed = found switch
            {
                QueryResponse response => (DocumentPageOutcome)(IReadOnlyList<StoredDocument>)response.Items,
                CollectionNotFound => (IReadOnlyList<StoredDocument>)[],
                EngineValidationFailure v => new SystemStorageError(v.Message),
                StorageFailure s => new SystemStorageError(s.Detail),
            };
            if (listed is SystemStorageError queryFailure)
            {
                return queryFailure;
            }

            var batch = listed is IReadOnlyList<StoredDocument> rows ? rows : [];
            if (batch.Count == 0)
            {
                return null;
            }

            foreach (var client in batch)
            {
                var removed = await engine.DeleteDocumentAsync(AuthDb, AuthStore.OAuthClientsCol, client.Id, cancellationToken);
                var failure = removed switch
                {
                    DocumentDeleted => (SystemStorageError?)null,
                    DocumentNotFound => null,
                    CollectionNotFound => null,
                    ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
                    StorageFailure s => new SystemStorageError(s.Detail),
                };
                if (failure is { } stop)
                {
                    return stop;
                }
            }
        }

        return new SystemStorageError("Project OAuth client cleanup exceeded the page limit. Retry the deletion.");
    }

    private async ValueTask<ProjectDeleteOutcome> DeleteProjectRecordAsync(
        string projectId,
        CancellationToken cancellationToken)
    {
        var del = await engine.ExecuteTransactionAsync(
            SystemDb,
            new TransactionRequest(
            [
                new TransactionOperation(TransactionOpKind.Delete, ProjectsCol, projectId),
                new TransactionOperation(TransactionOpKind.Create, ProjectFilePurgesCol,
                    Data: BuildJson(new Dictionary<string, object?> { ["project_id"] = projectId })),
            ]),
            cancellationToken);
        return del switch
        {
            TransactionResponse => CompleteProjectDeletion(projectId),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            DocumentNotFound => new SystemNotFound($"Project '{projectId}' not found."),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure { Kind: StorageContended } => ProjectBusy(),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<DatabaseDeleteOutcome> DeleteProjectDatabasesAsync(string projectId, CancellationToken cancellationToken)
    {
        while (true)
        {
            var res = await engine.QueryAsync(
                SystemDb,
                DatabasesCol,
                new QueryRequest(
                    Where: new FilterNode(FilterOperator.Eq, "project_id", ToElement(projectId)),
                    Sort: [new SortSpec("id")],
                    Limit: ProjectDatabasePageSize),
                cancellationToken);
            var page = res switch
            {
                QueryResponse r => await DeleteDatabasePageAsync(projectId, r, cancellationToken),
                CollectionNotFound nf => new SystemStorageError(nf.Name),
                EngineValidationFailure v => new SystemStorageError(v.Message),
                StorageFailure s => new SystemStorageError(s.Detail),
            };
            if (page is not bool more)
            {
                return page;
            }

            if (!more)
            {
                return await DeleteProjectDashboardAsync(projectId, cancellationToken);
            }
        }
    }

    private async ValueTask<DatabaseDeleteOutcome> DeleteDatabasePageAsync(string projectId, QueryResponse page, CancellationToken cancellationToken)
    {
        for (var i = 0; i < page.Items.Count; i++)
        {
            var removed = await RemoveDatabaseAsync(projectId, ToDatabaseInfo(page.Items[i]), cancellationToken);
            if (removed is not (bool or SystemNotFound))
            {
                return removed;
            }
        }

        return page.Items.Count >= ProjectDatabasePageSize && page.Total > page.Items.Count;
    }

    private ProjectDeleteOutcome CompleteProjectDeletion(string projectId)
    {
        events.Publish(new ProjectDeletedEvent(projectId, timeProvider.GetUtcNow()));
        return true;
    }
}
