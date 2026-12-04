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
        var res = await engine.QueryAsync(
            SystemDb,
            ProjectsCol,
            new QueryRequest(
                Where: new FilterNode(FilterOperator.Eq, "owner_id", ToElement(ownerId)),
                Sort: [new SortSpec("name")],
                Limit: 200),
            cancellationToken);
        return res switch
        {
            QueryResponse r => (IReadOnlyList<ProjectInfo>)r.Items.Select(ToProjectInfo).ToArray(),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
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
        var deleted = await DeleteProjectCoreAsync(projectId, cancellationToken);
        return deleted switch
        {
            bool done => done,
            SystemNotFound nf => nf,
            SystemStorageError s => s,
        };
    }

    private async ValueTask<DeleteRecordOutcome> DeleteProjectCoreAsync(string projectId, CancellationToken cancellationToken)
    {
        var buckets = await ListBucketsAsync(projectId, cancellationToken);
        if (buckets is SystemStorageError bucketFailure)
        {
            return bucketFailure;
        }

        var dbs = await DeleteProjectDatabaseFilesAsync(projectId, 0, cancellationToken);
        if (dbs is SystemStorageError databaseFailure)
        {
            return databaseFailure;
        }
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

    public async ValueTask<ApiKeyCreateOutcome> CreateApiKeyAsync(string projectId, string name, CancellationToken cancellationToken)
    {
        var trimmed = name.Trim();
        if (trimmed.Length is < 1 or > 80)
        {
            return new SystemValidation("API key name must be between 1 and 80 characters.");
        }
        var secret = crypto.GenerateSecretToken("ts_key");
        var prefix = secret[..14];
        var hash = crypto.HashToken(secret);
        var payload = BuildJson(new Dictionary<string, object?>
        {
            ["project_id"] = projectId,
            ["name"] = trimmed,
            ["prefix"] = prefix,
            ["key_hash"] = hash,
        });
        var inserted = await engine.InsertDocumentAsync(SystemDb, ApiKeysCol, payload, cancellationToken: cancellationToken);
        return inserted switch
        {
            StoredDocument doc => new CreatedApiKeyResponse(ToApiKeyInfo(doc), secret),
            EngineValidationFailure v => new SystemValidation(v.Message),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            DocumentNotFound dnf => new SystemStorageError(dnf.Id),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<ApiKeyListOutcome> ListApiKeysAsync(string projectId, CancellationToken cancellationToken)
    {
        var res = await engine.QueryAsync(
            SystemDb,
            ApiKeysCol,
            new QueryRequest(Where: new FilterNode(FilterOperator.Eq, "project_id", ToElement(projectId)), Limit: 200),
            cancellationToken);
        return res switch
        {
            QueryResponse r => (IReadOnlyList<ApiKeyInfo>)r.Items.Select(ToApiKeyInfo).ToArray(),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<DeleteRecordOutcome> RevokeApiKeyAsync(string projectId, string keyId, CancellationToken cancellationToken)
    {
        var found = await engine.GetDocumentAsync(SystemDb, ApiKeysCol, keyId, cancellationToken: cancellationToken);
        if (found is StoredDocument doc && GetString(doc, "project_id") == projectId)
        {
            var del = await engine.DeleteDocumentAsync(SystemDb, ApiKeysCol, keyId, cancellationToken);
            return del switch
            {
                DocumentDeleted => true,
                DocumentNotFound => new SystemNotFound($"API key '{keyId}' not found."),
                CollectionNotFound nf => new SystemStorageError(nf.Name),
                ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
                StorageFailure s => new SystemStorageError(s.Detail),
            };
        }
        return new SystemNotFound($"API key '{keyId}' not found.");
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
        var res = await engine.QueryAsync(
            SystemDb,
            DatabasesCol,
            new QueryRequest(
                Where: new FilterNode(FilterOperator.Eq, "project_id", ToElement(projectId)),
                Sort: [new SortSpec("name")],
                Limit: 200),
            cancellationToken);
        return res switch
        {
            QueryResponse r => (IReadOnlyList<DatabaseInfo>)r.Items.Select(ToDatabaseInfo).ToArray(),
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
        var lookup = await GetDatabaseByNameAsync(projectId, name, cancellationToken);
        return lookup switch
        {
            DatabaseInfo info => await RemoveDatabaseRecordAsync(projectId, info, cancellationToken),
            SystemNotFound nf => nf,
            SystemStorageError s => s,
        };
    }

    private async ValueTask<DeleteRecordOutcome> RemoveDatabaseRecordAsync(string projectId, DatabaseInfo info, CancellationToken cancellationToken)
    {
        await engine.DeleteDatabaseAsync(ProjectDbKey(projectId, info.Name), cancellationToken);
        var del = await engine.DeleteDocumentAsync(SystemDb, DatabasesCol, info.Id, cancellationToken);
        return del switch
        {
            DocumentDeleted => true,
            DocumentNotFound => new SystemNotFound($"Database '{info.Name}' not found."),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<DeleteRecordOutcome> DeleteProjectDatabaseFilesAsync(string projectId, int offset, CancellationToken cancellationToken)
    {
        var res = await engine.QueryAsync(
            SystemDb,
            DatabasesCol,
            new QueryRequest(
                Where: new FilterNode(FilterOperator.Eq, "project_id", ToElement(projectId)),
                Limit: ProjectDatabasePageSize,
                Offset: offset),
            cancellationToken);
        return res switch
        {
            QueryResponse r => await DeleteDatabasePageAsync(projectId, offset, r, cancellationToken),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<DeleteRecordOutcome> DeleteDatabasePageAsync(
        string projectId,
        int offset,
        QueryResponse page,
        CancellationToken cancellationToken)
    {
        for (var i = 0; i < page.Items.Count; i++)
        {
            await engine.DeleteDatabaseAsync(ProjectDbKey(projectId, ToDatabaseInfo(page.Items[i]).Name), cancellationToken);
        }

        var next = offset + page.Items.Count;
        if (page.Items.Count < ProjectDatabasePageSize || next >= page.Total)
        {
            return true;
        }
        return await DeleteProjectDatabaseFilesAsync(projectId, next, cancellationToken);
    }

    private DeleteRecordOutcome CompleteProjectDeletion(string projectId, BucketListOutcome buckets)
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
