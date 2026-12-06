using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Server.Infrastructure;

public sealed partial class SystemStore
{
    private const int ProjectDatabasePageSize = 500;

    public async ValueTask<ProjectCreateOutcome> CreateProjectAsync(string ownerId, string name, CancellationToken cancellationToken)
    {
        var trimmed = name.Trim();
        if (!Identifiers.IsValidName(trimmed))
        {
            return new SystemValidation("Project name must match ^[a-z][a-z0-9_]{0,62}$.");
        }
        var payload = BuildJson(new Dictionary<string, object?>
        {
            ["owner_id"] = ownerId,
            ["name"] = trimmed,
        });
        var inserted = await engine.InsertDocumentAsync(SystemDb, ProjectsCol, payload, cancellationToken: cancellationToken);
        return inserted switch
        {
            StoredDocument doc => ToProjectInfo(doc),
            UniqueConstraintFailure => new SystemConflict($"Project '{trimmed}' already exists."),
            EngineValidationFailure v => new SystemValidation(v.Message),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            DocumentNotFound dnf => new SystemStorageError(dnf.Id),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<ProjectListOutcome> ListProjectsAsync(string ownerId, CancellationToken cancellationToken)
    {
        var page = await ListProjectsAsync(ownerId, new PageRequest(CursorPagination.MaxLimit, 0), cancellationToken);
        return page switch
        {
            ItemPage<ProjectInfo> items => (ProjectListOutcome)items.Items,
            SystemStorageError s => s,
        };
    }

    public async ValueTask<ProjectPageOutcome> ListProjectsAsync(string ownerId, PageRequest page, CancellationToken cancellationToken)
    {
        var res = await engine.QueryAsync(
            SystemDb,
            ProjectsCol,
            new QueryRequest(
                Where: new FilterNode(FilterOperator.Eq, "owner_id", ToElement(ownerId)),
                Sort: [new SortSpec("name"), new SortSpec("id")],
                Limit: page.Limit,
                Offset: page.Offset),
            cancellationToken);
        return res switch
        {
            QueryResponse r => new ItemPage<ProjectInfo>(
                r.Items.Select(ToProjectInfo).ToArray(),
                CursorPagination.NextCursor(page, r.Items.Count, r.Total)),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<ProjectPageOutcome> ListAccessibleProjectsAsync(
        string userId,
        IReadOnlyDictionary<string, string> memberRoles,
        PageRequest page,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(memberRoles);
        var owned = new FilterNode(FilterOperator.Eq, "owner_id", ToElement(userId));
        var where = memberRoles.Count == 0
            ? owned
            : new FilterNode(
                FilterOperator.Or,
                Children: [owned, new FilterNode(FilterOperator.In, "id", JsonSerializer.SerializeToElement(memberRoles.Keys.ToArray(), ServerJson.Options))]);
        var res = await engine.QueryAsync(
            SystemDb,
            ProjectsCol,
            new QueryRequest(Where: where, Sort: [new SortSpec("name"), new SortSpec("id")], Limit: page.Limit, Offset: page.Offset),
            cancellationToken);
        return res switch
        {
            QueryResponse r => new ItemPage<ProjectInfo>(
                r.Items.Select(doc => WithRole(ToProjectInfo(doc), userId, memberRoles)).ToArray(),
                CursorPagination.NextCursor(page, r.Items.Count, r.Total)),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private static ProjectInfo WithRole(ProjectInfo project, string userId, IReadOnlyDictionary<string, string> memberRoles) =>
        project with
        {
            Role = string.Equals(project.OwnerId, userId, StringComparison.Ordinal)
                ? "owner"
                : memberRoles.GetValueOrDefault(project.Id),
        };

    public async ValueTask<ProjectUpdateOutcome> RenameProjectAsync(string projectId, string name, CancellationToken cancellationToken)
    {
        var trimmed = name.Trim();
        if (!Identifiers.IsValidName(trimmed))
        {
            return new SystemValidation("Project name must match ^[a-z][a-z0-9_]{0,62}$.");
        }

        var patch = BuildJson(new Dictionary<string, object?> { ["name"] = trimmed });
        var updated = await engine.UpdateDocumentAsync(SystemDb, ProjectsCol, projectId, patch, partial: true, cancellationToken);
        return updated switch
        {
            StoredDocument doc => ToProjectInfo(doc),
            DocumentNotFound => new SystemNotFound($"Project '{projectId}' not found."),
            UniqueConstraintFailure => new SystemConflict($"Project '{trimmed}' already exists."),
            EngineValidationFailure v => new SystemValidation(v.Message),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<ProjectLookupOutcome> GetProjectAsync(string projectId, CancellationToken cancellationToken)
    {
        var res = await engine.GetDocumentAsync(SystemDb, ProjectsCol, projectId, cancellationToken: cancellationToken);
        return res switch
        {
            StoredDocument doc => ToProjectInfo(doc),
            DocumentNotFound => new SystemNotFound($"Project '{projectId}' not found."),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure => new SystemNotFound($"Project '{projectId}' not found."),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<ProjectDeleteOutcome> DeleteProjectAsync(string projectId, CancellationToken cancellationToken)
    {
        var buckets = await ListBucketsAsync(projectId, cancellationToken);
        if (buckets is SystemStorageError bucketFailure)
        {
            return bucketFailure;
        }

        var databases = await DeleteProjectDatabasesAsync(projectId, cancellationToken);
        return databases switch
        {
            bool => await DeleteProjectRecordAsync(projectId, buckets, cancellationToken),
            SystemNotFound nf => nf,
            SystemBusy busy => busy,
            SystemStorageError s => s,
        };
    }

    private async ValueTask<ProjectDeleteOutcome> DeleteProjectRecordAsync(
        string projectId,
        BucketListOutcome buckets,
        CancellationToken cancellationToken)
    {
        var del = await engine.DeleteDocumentAsync(SystemDb, ProjectsCol, projectId, cancellationToken);
        return del switch
        {
            DocumentDeleted => CompleteProjectDeletion(projectId, buckets),
            DocumentNotFound => new SystemNotFound($"Project '{projectId}' not found."),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<DatabaseCreateOutcome> CreateDatabaseAsync(string projectId, string name, CancellationToken cancellationToken)
    {
        var trimmed = name.Trim();
        if (!Identifiers.IsValidName(trimmed))
        {
            return new SystemValidation("Database name must match ^[a-z][a-z0-9_]{0,62}$.");
        }
        var payload = BuildJson(new Dictionary<string, object?>
        {
            ["project_id"] = projectId,
            ["name"] = trimmed,
        });
        var inserted = await engine.InsertDocumentAsync(SystemDb, DatabasesCol, payload, cancellationToken: cancellationToken);
        return inserted switch
        {
            StoredDocument doc => ToDatabaseInfo(doc),
            UniqueConstraintFailure => new SystemConflict($"Database '{trimmed}' already exists in project."),
            EngineValidationFailure v => new SystemValidation(v.Message),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            DocumentNotFound dnf => new SystemStorageError(dnf.Id),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<DatabaseListOutcome> ListDatabasesAsync(string projectId, CancellationToken cancellationToken)
    {
        var page = await ListDatabasesAsync(projectId, new PageRequest(CursorPagination.MaxLimit, 0), cancellationToken);
        return page switch
        {
            ItemPage<DatabaseInfo> items => (DatabaseListOutcome)items.Items,
            SystemStorageError s => s,
        };
    }

    public async ValueTask<DatabasePageOutcome> ListDatabasesAsync(string projectId, PageRequest page, CancellationToken cancellationToken)
    {
        var res = await engine.QueryAsync(
            SystemDb,
            DatabasesCol,
            new QueryRequest(
                Where: new FilterNode(FilterOperator.Eq, "project_id", ToElement(projectId)),
                Sort: [new SortSpec("name"), new SortSpec("id")],
                Limit: page.Limit,
                Offset: page.Offset),
            cancellationToken);
        return res switch
        {
            QueryResponse r => new ItemPage<DatabaseInfo>(
                r.Items.Select(ToDatabaseInfo).ToArray(),
                CursorPagination.NextCursor(page, r.Items.Count, r.Total)),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<DatabaseLookupOutcome> GetDatabaseByNameAsync(string projectId, string name, CancellationToken cancellationToken)
    {
        var filter = new FilterNode(
            FilterOperator.And,
            Children:
            [
                new FilterNode(FilterOperator.Eq, "project_id", ToElement(projectId)),
                new FilterNode(FilterOperator.Eq, "name", ToElement(name)),
            ]);
        var res = await engine.QueryAsync(SystemDb, DatabasesCol, new QueryRequest(Where: filter, Limit: 1), cancellationToken);
        return res switch
        {
            QueryResponse r when r.Items.Count == 1 => ToDatabaseInfo(r.Items[0]),
            QueryResponse => new SystemNotFound($"Database '{name}' not found."),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<DeleteRecordOutcome> DeleteDatabaseAsync(string projectId, string name, CancellationToken cancellationToken)
    {
        var deleted = await DeleteDatabaseCheckedAsync(projectId, name, cancellationToken);
        return deleted switch
        {
            bool done => done,
            SystemNotFound nf => nf,
            SystemBusy busy => new SystemStorageError(busy.Message),
            SystemStorageError s => s,
        };
    }

    public async ValueTask<DatabaseDeleteOutcome> DeleteDatabaseCheckedAsync(string projectId, string name, CancellationToken cancellationToken)
    {
        var lookup = await GetDatabaseByNameAsync(projectId, name, cancellationToken);
        return lookup switch
        {
            DatabaseInfo info => await RemoveDatabaseAsync(projectId, info, cancellationToken),
            SystemNotFound nf => nf,
            SystemStorageError s => s,
        };
    }

    private async ValueTask<DatabaseDeleteOutcome> RemoveDatabaseAsync(string projectId, DatabaseInfo info, CancellationToken cancellationToken)
    {
        var dropped = await engine.DeleteDatabaseAsync(ProjectDbKey(projectId, info.Name), cancellationToken);
        return dropped switch
        {
            DatabaseDeleted => await RemoveDatabaseRecordAsync(info, cancellationToken),
            DatabaseBusy busy => new SystemBusy(
                $"Database '{info.Name}' is busy with {busy.ActiveReaders} active reader(s); retry the delete shortly."),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<DatabaseDeleteOutcome> RemoveDatabaseRecordAsync(DatabaseInfo info, CancellationToken cancellationToken)
    {
        var del = await engine.DeleteDocumentAsync(SystemDb, DatabasesCol, info.Id, cancellationToken);
        return del switch
        {
            DocumentDeleted => true,
            DocumentNotFound => true,
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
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
                return true;
            }
        }
    }

    private async ValueTask<DatabaseDeleteOutcome> DeleteDatabasePageAsync(string projectId, QueryResponse page, CancellationToken cancellationToken)
    {
        for (var i = 0; i < page.Items.Count; i++)
        {
            var removed = await RemoveDatabaseAsync(projectId, ToDatabaseInfo(page.Items[i]), cancellationToken);
            if (removed is not bool)
            {
                return removed;
            }
        }

        return page.Items.Count >= ProjectDatabasePageSize && page.Total > page.Items.Count;
    }

    private ProjectDeleteOutcome CompleteProjectDeletion(string projectId, BucketListOutcome buckets)
    {
        if (buckets is IReadOnlyList<BucketInfo> bucketList)
        {
            for (var i = 0; i < bucketList.Count; i++)
            {
                blobs.DeleteBucket(projectId, bucketList[i].Name);
            }
        }

        blobs.DeleteProject(projectId);
        events.Publish(new ProjectDeletedEvent(projectId, timeProvider.GetUtcNow()));
        return true;
    }
}
