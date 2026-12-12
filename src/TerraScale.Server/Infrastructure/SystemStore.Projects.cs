using System.Diagnostics.CodeAnalysis;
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
        if (memberRoles.Count > Engine.Storage.QueryLimits.MaxInValues)
        {
            return await ListProjectBatchesAsync(userId, owned, memberRoles, page, cancellationToken);
        }

        var where = memberRoles.Count == 0
            ? owned
            : new FilterNode(FilterOperator.Or, Children: [owned, ProjectIdsFilter(memberRoles.Keys.ToArray())]);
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

    private static FilterNode ProjectIdsFilter(string[] ids) =>
        new(FilterOperator.In, "id", JsonSerializer.SerializeToElement(ids, ServerJson.Options));

    private async ValueTask<ProjectPageOutcome> ListProjectBatchesAsync(
        string userId,
        FilterNode owned,
        IReadOnlyDictionary<string, string> memberRoles,
        PageRequest page,
        CancellationToken cancellationToken)
    {
        var projects = new List<ProjectInfo>();
        var filters = memberRoles.Keys.Chunk(Engine.Storage.QueryLimits.MaxInValues).Select(ProjectIdsFilter).Prepend(owned);
        foreach (var filter in filters)
        {
            var failure = await Features.Tiering.SystemDocuments.CollectAsync(
                engine,
                ProjectsCol,
                new QueryRequest(Where: filter, Sort: [new SortSpec("name"), new SortSpec("id")], Limit: CursorPagination.MaxLimit, IncludeTotal: false),
                projects,
                ToProjectInfo,
                maxRows: (long)page.Offset + page.Limit + 1,
                cancellationToken);
            if (failure is { } error)
            {
                return error;
            }
        }

        var candidates = projects.DistinctBy(static project => project.Id, StringComparer.Ordinal).ToArray();
        var items = candidates
            .OrderBy(static project => project.Name, StringComparer.Ordinal)
            .ThenBy(static project => project.Id, StringComparer.Ordinal)
            .Skip(page.Offset)
            .Take(page.Limit)
            .Select(project => WithRole(project, userId, memberRoles))
            .ToArray();
        return new ItemPage<ProjectInfo>(items, CursorPagination.NextCursor(page, items.Length, candidates.Length));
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
        if (PlatformIdentity.IsPlatformProject(projectId))
        {
            return new SystemConflict("The internal terrascale project cannot be renamed.");
        }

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

    public bool TryGetCachedProject(string projectId, [NotNullWhen(true)] out ProjectInfo? project)
    {
        project = authCache.FindProject(projectId);
        return project is not null;
    }

    public ValueTask<ProjectLookupOutcome> GetProjectAsync(string projectId, CancellationToken cancellationToken)
    {
        if (authCache.FindProject(projectId) is { } cached)
        {
            return ValueTask.FromResult<ProjectLookupOutcome>(cached);
        }

        return GetProjectSlowAsync(projectId, cancellationToken);
    }

    private async ValueTask<ProjectLookupOutcome> GetProjectSlowAsync(string projectId, CancellationToken cancellationToken)
    {
        var epoch = authCache.Epoch;
        var res = await engine.GetDocumentAsync(SystemDb, ProjectsCol, projectId, cancellationToken: cancellationToken);
        return res switch
        {
            StoredDocument doc => await ProjectUnlessOwnerDeletedAsync(ToProjectInfo(doc), epoch, cancellationToken),
            DocumentNotFound => new SystemNotFound($"Project '{projectId}' not found."),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure => new SystemNotFound($"Project '{projectId}' not found."),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<ProjectLookupOutcome> ProjectUnlessOwnerDeletedAsync(ProjectInfo project, AuthCacheEpoch epoch, CancellationToken cancellationToken)
    {
        var deleted = await authLedger.IsUserDeletedAsync(project.OwnerId, cancellationToken);
        return deleted switch
        {
            bool gone when gone => new SystemNotFound($"Project '{project.Id}' not found."),
            bool => authCache.RememberProject(project, epoch),
            SystemStorageError s => s,
        };
    }

    public async ValueTask<ProjectDeleteOutcome> DeleteProjectAsync(string projectId, CancellationToken cancellationToken)
    {
        if (PlatformIdentity.IsPlatformProject(projectId))
        {
            return new SystemConflict("The internal terrascale project cannot be deleted.");
        }

        var databases = await DeleteProjectDatabasesAsync(projectId, cancellationToken);
        return databases switch
        {
            bool => await DeleteProjectRecordAsync(projectId, cancellationToken),
            SystemNotFound nf => nf,
            SystemConflict conflict => conflict,
            SystemBusy busy => busy,
            SystemStorageError s => s,
        };
    }

    private async ValueTask<ProjectDeleteOutcome> DeleteProjectRecordAsync(
        string projectId,
        CancellationToken cancellationToken)
    {
        var del = await engine.DeleteDocumentAsync(SystemDb, ProjectsCol, projectId, cancellationToken);
        return del switch
        {
            DocumentDeleted => CompleteProjectDeletion(projectId),
            DocumentNotFound => new SystemNotFound($"Project '{projectId}' not found."),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public ValueTask<DatabaseCreateOutcome> CreateDatabaseAsync(string projectId, string name, CancellationToken cancellationToken) =>
        CreateDatabaseAsync(projectId, name, regions: null, createLocalFile: true, cancellationToken);

    public async ValueTask<DatabaseCreateOutcome> CreateDatabaseAsync(
        string projectId,
        string name,
        IReadOnlyList<string>? regions,
        bool createLocalFile,
        CancellationToken cancellationToken)
    {
        var trimmed = name.Trim();
        if (!Identifiers.IsValidName(trimmed))
        {
            return new SystemValidation("Database name must match ^[a-z][a-z0-9_]{0,62}$.");
        }
        var data = new Dictionary<string, object?>
        {
            ["project_id"] = projectId,
            ["name"] = trimmed,
        };
        if (regions is { Count: > 0 })
        {
            data[RegionsField] = regions;
        }
        var payload = BuildJson(data);
        var inserted = await engine.InsertDocumentAsync(SystemDb, DatabasesCol, payload, cancellationToken: cancellationToken);
        return inserted switch
        {
            StoredDocument doc => await CreateDatabaseFileAsync(ToDatabaseInfo(doc), createLocalFile, cancellationToken),
            UniqueConstraintFailure => new SystemConflict($"Database '{trimmed}' already exists in project."),
            EngineValidationFailure v => new SystemValidation(v.Message),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            DocumentNotFound dnf => new SystemStorageError(dnf.Id),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<DatabaseCreateOutcome> CreateDatabaseFileAsync(DatabaseInfo info, bool createLocalFile, CancellationToken cancellationToken)
    {
        if (!createLocalFile)
        {
            return info;
        }

        var created = await engine.CreateEmptyDatabaseAsync(ProjectDbKey(info.ProjectId, info.Name), cancellationToken);
        return created switch
        {
            DbCreatedEmpty => info,
            DbAlreadyLocal => info,
            StorageFailure s => new SystemStorageError($"Database '{info.Name}' was recorded but its file could not be created: {s.Detail}"),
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

    public ValueTask<DatabaseLookupOutcome> GetDatabaseByNameAsync(string projectId, string name, CancellationToken cancellationToken)
    {
        if (authCache.FindDatabase(projectId, name) is { } cached)
        {
            return ValueTask.FromResult<DatabaseLookupOutcome>(cached);
        }

        return GetDatabaseByNameSlowAsync(projectId, name, cancellationToken);
    }

    private async ValueTask<DatabaseLookupOutcome> GetDatabaseByNameSlowAsync(string projectId, string name, CancellationToken cancellationToken)
    {
        var epoch = authCache.Epoch;
        var filter = new FilterNode(
            FilterOperator.And,
            Children:
            [
                new FilterNode(FilterOperator.Eq, "project_id", ToElement(projectId)),
                new FilterNode(FilterOperator.Eq, "name", ToElement(name)),
            ]);
        var res = await engine.QueryAsync(SystemDb, DatabasesCol, new QueryRequest(Where: filter, Limit: 1, IncludeTotal: false), cancellationToken);
        return res switch
        {
            QueryResponse r when r.Items.Count == 1 => authCache.RememberDatabase(ToDatabaseInfo(r.Items[0]), epoch),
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
            SystemConflict conflict => new SystemStorageError(conflict.Message),
            SystemBusy busy => new SystemStorageError(busy.Message),
            SystemStorageError s => s,
        };
    }

    public async ValueTask<DatabaseDeleteOutcome> DeleteDatabaseCheckedAsync(string projectId, string name, CancellationToken cancellationToken)
    {
        if (PlatformIdentity.IsSystemDatabase(projectId, name))
        {
            return new SystemConflict("The internal system database cannot be deleted.");
        }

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

    private ProjectDeleteOutcome CompleteProjectDeletion(string projectId)
    {
        events.Publish(new ProjectDeletedEvent(projectId, timeProvider.GetUtcNow()));
        return true;
    }

    public async ValueTask<PlatformWorkspaceOutcome> EnsurePlatformWorkspaceAsync(string ownerUserId, CancellationToken cancellationToken)
    {
        var project = await EnsurePlatformProjectAsync(ownerUserId, cancellationToken);
        return project switch
        {
            PlatformWorkspaceReady => await EnsurePlatformDatabaseAsync(cancellationToken),
            SystemConflict conflict => conflict,
            SystemStorageError s => s,
        };
    }

    private async ValueTask<PlatformWorkspaceOutcome> EnsurePlatformProjectAsync(string ownerUserId, CancellationToken cancellationToken)
    {
        var existing = await engine.GetDocumentAsync(SystemDb, ProjectsCol, PlatformIdentity.ProjectId, cancellationToken: cancellationToken);
        return existing switch
        {
            StoredDocument doc when IsOwnedBy(doc, ownerUserId) => new PlatformWorkspaceReady(),
            StoredDocument => new SystemConflict("The internal terrascale project is owned by a different account."),
            DocumentNotFound => await InsertPlatformProjectAsync(ownerUserId, cancellationToken),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<PlatformWorkspaceOutcome> InsertPlatformProjectAsync(string ownerUserId, CancellationToken cancellationToken)
    {
        var payload = BuildJson(new Dictionary<string, object?>
        {
            ["owner_id"] = ownerUserId,
            ["name"] = PlatformIdentity.ProjectName,
        });
        var inserted = await engine.InsertDocumentAsync(SystemDb, ProjectsCol, payload, PlatformIdentity.ProjectId, cancellationToken);
        return inserted switch
        {
            StoredDocument => new PlatformWorkspaceReady(),
            UniqueConstraintFailure => await ConfirmPlatformProjectAsync(ownerUserId, cancellationToken),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            DocumentNotFound dnf => new SystemStorageError(dnf.Id),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<PlatformWorkspaceOutcome> ConfirmPlatformProjectAsync(string ownerUserId, CancellationToken cancellationToken)
    {
        var existing = await engine.GetDocumentAsync(SystemDb, ProjectsCol, PlatformIdentity.ProjectId, cancellationToken: cancellationToken);
        return existing switch
        {
            StoredDocument doc when IsOwnedBy(doc, ownerUserId) => new PlatformWorkspaceReady(),
            StoredDocument => new SystemConflict("The internal terrascale project is owned by a different account."),
            DocumentNotFound => new SystemConflict(
                $"The platform owner already owns a project named '{PlatformIdentity.ProjectName}'; rename it to provision the internal project."),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<PlatformWorkspaceOutcome> EnsurePlatformDatabaseAsync(CancellationToken cancellationToken)
    {
        var existing = await engine.GetDocumentAsync(SystemDb, DatabasesCol, PlatformIdentity.SystemDatabaseId, cancellationToken: cancellationToken);
        return existing switch
        {
            StoredDocument => new PlatformWorkspaceReady(),
            DocumentNotFound => await InsertPlatformDatabaseAsync(cancellationToken),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<PlatformWorkspaceOutcome> InsertPlatformDatabaseAsync(CancellationToken cancellationToken)
    {
        var payload = BuildJson(new Dictionary<string, object?>
        {
            ["project_id"] = PlatformIdentity.ProjectId,
            ["name"] = PlatformIdentity.SystemDatabaseName,
        });
        var inserted = await engine.InsertDocumentAsync(SystemDb, DatabasesCol, payload, PlatformIdentity.SystemDatabaseId, cancellationToken);
        return inserted switch
        {
            StoredDocument => new PlatformWorkspaceReady(),
            UniqueConstraintFailure => await ConfirmPlatformDatabaseAsync(cancellationToken),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            DocumentNotFound dnf => new SystemStorageError(dnf.Id),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<PlatformWorkspaceOutcome> ConfirmPlatformDatabaseAsync(CancellationToken cancellationToken)
    {
        var lookup = await GetDatabaseByNameAsync(PlatformIdentity.ProjectId, PlatformIdentity.SystemDatabaseName, cancellationToken);
        return lookup switch
        {
            DatabaseInfo => new PlatformWorkspaceReady(),
            SystemNotFound => new SystemConflict("The internal system database record could not be provisioned."),
            SystemStorageError s => s,
        };
    }

    private static bool IsOwnedBy(StoredDocument project, string ownerUserId) =>
        string.Equals(GetOptionalString(project, "owner_id"), ownerUserId, StringComparison.Ordinal);
}
