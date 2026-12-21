using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.DashboardPreferences;

namespace TerraScale.Server.Infrastructure;

public sealed partial class SystemStore
{
    private const int ProjectDatabasePageSize = 500;

    public async ValueTask<ProjectCreateOutcome> CreateProjectAsync(string ownerId, string name, bool personal, CancellationToken cancellationToken)
    {
        var trimmed = name.Trim();
        if (!Identifiers.IsValidName(trimmed))
        {
            return new SystemValidation("Project name must match ^[a-z][a-z0-9_]{0,62}$.");
        }
        var payload = BuildJson(new Dictionary<string, object?>
        {
            ["owner_id"] = ownerId,
            ["personal_owner"] = personal ? ownerId : null,
            ["name"] = trimmed,
        });
        using var lease = await _ownerProjectGates.AcquireAsync(ownerId, cancellationToken);
        if (PlatformStorage.IsSplit)
        {
            if (await ActiveOwnerAsync(ownerId, cancellationToken) is { } refusal)
            {
                return refusal switch
                {
                    SystemConflict conflict => conflict,
                    SystemStorageError s => s,
                };
            }
        }

        var inserted = await engine.InsertDocumentAsync(SystemDb, ProjectsCol, payload, cancellationToken: cancellationToken);
        return inserted switch
        {
            StoredDocument doc => ToProjectInfo(doc),
            UniqueConstraintFailure => new SystemConflict($"Project '{trimmed}' already exists."),
            EngineValidationFailure v => new SystemValidation(v.Message),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            DocumentNotFound dnf => new SystemStorageError(dnf.Id),
            ForeignKeyFailure => new SystemConflict("The project owner no longer exists."),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private readonly union OwnerRefusal(SystemConflict, SystemStorageError);

    private async ValueTask<OwnerRefusal?> ActiveOwnerAsync(string ownerId, CancellationToken cancellationToken)
    {
        var user = await LoadUserDocAsync(ownerId, cancellationToken);
        if (user is SystemStorageError loadFailure)
        {
            return loadFailure;
        }

        if (user is UserNotFound)
        {
            return new SystemConflict("The project owner no longer exists.");
        }

        var deleted = await authLedger.IsUserDeletedAsync(ownerId, cancellationToken);
        return deleted switch
        {
            bool gone when gone => new SystemConflict("The project owner no longer exists."),
            bool => null,
            SystemStorageError s => s,
        };
    }

    public async ValueTask<ProjectCountOutcome> CountOwnedProjectsAsync(string ownerId, CancellationToken cancellationToken)
    {
        var owned = new FilterNode(FilterOperator.Eq, "owner_id", ToElement(ownerId));
        var count = await engine.CountDocumentsAsync(SystemDb, ProjectsCol, owned, cancellationToken);
        return count switch
        {
            long total => (int)Math.Min(total, int.MaxValue),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public ValueTask<ProjectPageOutcome> ListProjectsAsync(string ownerId, PageRequest page, CancellationToken cancellationToken) =>
        ListAccessibleProjectsAsync(ownerId, System.Collections.Frozen.FrozenDictionary<string, string>.Empty, page, cancellationToken);

    public async ValueTask<ProjectPageOutcome> ListAccessibleProjectsAsync(
        string userId,
        IReadOnlyDictionary<string, string> memberRoles,
        PageRequest page,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(memberRoles);
        var canSeePlatform = await IsVerifiedPlatformOwnerAsync(userId, cancellationToken);
        var owned = new FilterNode(FilterOperator.Eq, "owner_id", ToElement(userId));
        if (!canSeePlatform)
        {
            owned = new FilterNode(FilterOperator.And, Children: [owned, new FilterNode(FilterOperator.Neq, "id", ToElement(PlatformIdentity.ProjectId))]);
        }

        var sharedIds = canSeePlatform
            ? memberRoles.Keys.ToArray()
            : memberRoles.Keys.Where(static id => !PlatformIdentity.IsPlatformProject(id)).ToArray();
        if (sharedIds.Length > Engine.Storage.QueryLimits.MaxInValues)
        {
            return await ListProjectBatchesAsync(userId, owned, sharedIds, memberRoles, page, cancellationToken);
        }

        var where = sharedIds.Length == 0
            ? owned
            : new FilterNode(FilterOperator.Or, Children: [owned, ProjectIdsFilter(sharedIds)]);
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
        string[] sharedIds,
        IReadOnlyDictionary<string, string> memberRoles,
        PageRequest page,
        CancellationToken cancellationToken)
    {
        var projects = new List<ProjectInfo>();
        var filters = sharedIds.Chunk(Engine.Storage.QueryLimits.MaxInValues).Select(ProjectIdsFilter).Prepend(owned);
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

    private string? _verifiedPlatformOwnerId;

    internal bool TryIsKnownPlatformOwner(string? userId) =>
        userId is { Length: > 0 } id
        && config.PlatformOwnerEmail.Length > 0
        && Volatile.Read(ref _verifiedPlatformOwnerId) is { Length: > 0 } ownerId
        && string.Equals(id, ownerId, StringComparison.Ordinal);

    internal void RecordVerifiedPlatformOwner(string ownerUserId)
    {
        if (config.PlatformOwnerEmail.Length > 0 && ownerUserId.Length > 0)
        {
            Volatile.Write(ref _verifiedPlatformOwnerId, ownerUserId);
        }
    }

    internal ValueTask<bool> IsVerifiedPlatformOwnerAsync(string userId, CancellationToken cancellationToken)
    {
        if (config.PlatformOwnerEmail.Length == 0 || userId.Length == 0)
        {
            return ValueTask.FromResult(false);
        }

        if (Volatile.Read(ref _verifiedPlatformOwnerId) is { Length: > 0 } cached)
        {
            return ValueTask.FromResult(string.Equals(cached, userId, StringComparison.Ordinal));
        }

        return IsVerifiedPlatformOwnerSlowAsync(userId, cancellationToken);
    }

    private async ValueTask<bool> IsVerifiedPlatformOwnerSlowAsync(string userId, CancellationToken cancellationToken)
    {
        var owner = await FindUserByEmailAsync(config.PlatformOwnerEmail, cancellationToken);
        if (owner is UserInfo { EmailVerified: true } verified)
        {
            RecordVerifiedPlatformOwner(verified.Id);
            return string.Equals(verified.Id, userId, StringComparison.Ordinal);
        }

        return false;
    }

    public bool TryGetCachedProject(string projectId, [NotNullWhen(true)] out ProjectInfo? project)
    {
        project = PlatformIdentity.IsPlatformProject(projectId) ? null : authCache.FindProject(projectId);
        return project is not null;
    }

    public ValueTask<ProjectLookupOutcome> GetProjectAsync(string projectId, CancellationToken cancellationToken)
    {
        if (TryGetCachedProject(projectId, out var cached))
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
        if (project.IsPlatform && !await IsVerifiedPlatformOwnerAsync(project.OwnerId, cancellationToken))
        {
            return new SystemNotFound($"Project '{project.Id}' not found.");
        }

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

        using var lease = await _projectDatabaseGates.AcquireAsync(projectId, cancellationToken);
        var databases = await DeleteProjectDatabasesAsync(projectId, cancellationToken);
        return databases switch
        {
            bool => await PurgeProjectClientsAsync(projectId, cancellationToken) switch
            {
                null => await DeleteProjectRecordAsync(projectId, cancellationToken),
                { } failure => failure,
            },
            SystemNotFound nf => nf,
            SystemConflict conflict => conflict,
            SystemBusy busy => busy,
            SystemStorageError s => s,
        };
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
        CancellationToken cancellationToken,
        bool firstRun = false)
    {
        var trimmed = name.Trim();
        if (!Identifiers.IsValidName(trimmed))
        {
            return new SystemValidation("Database name must match ^[a-z][a-z0-9_]{0,62}$.");
        }
        if (PlatformIdentity.IsReservedDatabaseName(projectId, trimmed))
        {
            return new SystemConflict($"Database name '{trimmed}' is reserved in the internal terrascale project.");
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
        if (firstRun)
        {
            data[FirstDatabaseField] = projectId;
        }
        var payload = BuildJson(data);
        using var lease = await _projectDatabaseGates.AcquireAsync(projectId, cancellationToken);
        var inserted = await engine.InsertDocumentAsync(SystemDb, DatabasesCol, payload, cancellationToken: cancellationToken);
        return inserted switch
        {
            StoredDocument doc => await CreateDatabaseFileAsync(ToDatabaseInfo(doc), createLocalFile, CancellationToken.None),
            UniqueConstraintFailure when firstRun => new SystemConflict("The first database for this project already exists."),
            UniqueConstraintFailure => new SystemConflict($"Database '{trimmed}' already exists in project."),
            EngineValidationFailure v => new SystemValidation(v.Message),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            DocumentNotFound dnf => new SystemStorageError(dnf.Id),
            ForeignKeyFailure => new SystemConflict("The project no longer exists."),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<DatabaseCreateOutcome> CreateDatabaseFileAsync(DatabaseInfo info, bool createLocalFile, CancellationToken cancellationToken)
    {
        var dbKey = ProjectDbKey(info.ProjectId, info.Name);
        _ = await engine.DeleteDocumentAsync(SystemDb, Features.Backups.BackupStore.RestoreEpochsCollection, dbKey, cancellationToken);
        if (!createLocalFile)
        {
            return info;
        }

        var created = await engine.CreateEmptyDatabaseAsync(dbKey, cancellationToken);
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
                Where: new FilterNode(FilterOperator.And, Children:
                [
                    new FilterNode(FilterOperator.Eq, "project_id", ToElement(projectId)),
                    new FilterNode(FilterOperator.IsNull, "tenant_id"),
                ]),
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
        if (PlatformStorage.IsSplit && PlatformIdentity.IsDashboardDatabase(projectId, name))
        {
            return ValueTask.FromResult<DatabaseLookupOutcome>(new SystemNotFound("Database not found."));
        }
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
        if (PlatformIdentity.IsProtectedDatabase(projectId, name))
        {
            return new SystemConflict($"The internal {name} database cannot be deleted.");
        }

        using var lease = await _projectDatabaseGates.AcquireAsync(projectId, cancellationToken);
        var lookup = await GetDatabaseByNameSlowAsync(projectId, name, cancellationToken);
        return lookup switch
        {
            DatabaseInfo info when ProjectDashboard.Managed(info) => new SystemConflict("Project views are managed by the console."),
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
            DatabaseDeleted => await RemoveDatabaseRecordAsync(info, CancellationToken.None),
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
            DocumentDeleted => await CompleteDatabaseRemovalAsync(info, cancellationToken),
            DocumentNotFound => await CompleteDatabaseRemovalAsync(info, cancellationToken),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<DatabaseDeleteOutcome> CompleteDatabaseRemovalAsync(DatabaseInfo info, CancellationToken cancellationToken)
    {
        _ = await engine.DeleteDocumentAsync(SystemDb, Features.Backups.BackupStore.RestoreEpochsCollection, ProjectDbKey(info.ProjectId, info.Name), cancellationToken);
        purgeQueue.EnqueueDatabase(info.ProjectId, info.Name);
        events.Publish(new DatabaseDeletedEvent(info.ProjectId, info.Name, timeProvider.GetUtcNow()));
        return true;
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
            PlatformWorkspaceReady => await EnsurePlatformDatabasesAsync(cancellationToken),
            SystemConflict conflict => conflict,
            SystemStorageError s => s,
        };
    }

    private async ValueTask<PlatformWorkspaceOutcome> EnsurePlatformDatabasesAsync(CancellationToken cancellationToken)
    {
        (string Id, string Name)[] databases = PlatformStorage.IsSplit
            ?
            [
                (PlatformIdentity.SystemDatabaseId, PlatformIdentity.SystemDatabaseName),
                (PlatformIdentity.AuthDatabaseId, PlatformIdentity.AuthDatabaseName),
            ]
            : [(PlatformIdentity.SystemDatabaseId, PlatformIdentity.SystemDatabaseName)];
        foreach (var (id, name) in databases)
        {
            var ensured = await EnsurePlatformDatabaseAsync(id, name, cancellationToken);
            if (ensured is not PlatformWorkspaceReady)
            {
                return ensured;
            }
        }

        return new PlatformWorkspaceReady();
    }

    private async ValueTask<PlatformWorkspaceOutcome> EnsurePlatformProjectAsync(string ownerUserId, CancellationToken cancellationToken)
    {
        var existing = await engine.GetDocumentAsync(SystemDb, ProjectsCol, PlatformIdentity.ProjectId, cancellationToken: cancellationToken);
        return existing switch
        {
            StoredDocument doc when IsOwnedBy(doc, ownerUserId) => new PlatformWorkspaceReady(),
            StoredDocument => await TransferPlatformProjectAsync(ownerUserId, cancellationToken),
            DocumentNotFound => await InsertPlatformProjectAsync(ownerUserId, cancellationToken),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<PlatformWorkspaceOutcome> TransferPlatformProjectAsync(string ownerUserId, CancellationToken cancellationToken)
    {
        var patch = BuildJson(new Dictionary<string, object?> { ["owner_id"] = ownerUserId });
        var updated = await engine.UpdateDocumentAsync(SystemDb, ProjectsCol, PlatformIdentity.ProjectId, patch, partial: true, cancellationToken);
        return updated switch
        {
            StoredDocument => new PlatformWorkspaceReady(),
            UniqueConstraintFailure => new SystemConflict("The configured owner already has a project named 'terrascale'."),
            DocumentNotFound missing => new SystemStorageError(missing.Id),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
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

    private async ValueTask<PlatformWorkspaceOutcome> EnsurePlatformDatabaseAsync(string id, string name, CancellationToken cancellationToken)
    {
        var existing = await engine.GetDocumentAsync(SystemDb, DatabasesCol, id, cancellationToken: cancellationToken);
        return existing switch
        {
            StoredDocument doc when string.Equals(GetOptionalString(doc, "project_id"), PlatformIdentity.ProjectId, StringComparison.Ordinal)
                && string.Equals(GetOptionalString(doc, "name"), name, StringComparison.Ordinal) => new PlatformWorkspaceReady(),
            StoredDocument => new SystemConflict($"The internal {name} database identity does not match the platform project."),
            DocumentNotFound => await InsertPlatformDatabaseAsync(id, name, cancellationToken),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<PlatformWorkspaceOutcome> InsertPlatformDatabaseAsync(string id, string name, CancellationToken cancellationToken)
    {
        var payload = BuildJson(new Dictionary<string, object?>
        {
            ["project_id"] = PlatformIdentity.ProjectId,
            ["name"] = name,
        });
        var inserted = await engine.InsertDocumentAsync(SystemDb, DatabasesCol, payload, id, cancellationToken);
        return inserted switch
        {
            StoredDocument => new PlatformWorkspaceReady(),
            UniqueConstraintFailure => await ConfirmPlatformDatabaseAsync(id, name, cancellationToken),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            DocumentNotFound dnf => new SystemStorageError(dnf.Id),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<PlatformWorkspaceOutcome> ConfirmPlatformDatabaseAsync(string id, string name, CancellationToken cancellationToken)
    {
        var lookup = await GetDatabaseByNameAsync(PlatformIdentity.ProjectId, name, cancellationToken);
        return lookup switch
        {
            DatabaseInfo db when string.Equals(db.Id, id, StringComparison.Ordinal) => new PlatformWorkspaceReady(),
            DatabaseInfo => new SystemConflict($"The internal {name} database has an unexpected identifier."),
            SystemNotFound => new SystemConflict($"The internal {name} database record could not be provisioned."),
            SystemStorageError s => s,
        };
    }

    private static bool IsOwnedBy(StoredDocument project, string ownerUserId) =>
        string.Equals(GetOptionalString(project, "owner_id"), ownerUserId, StringComparison.Ordinal);
}
