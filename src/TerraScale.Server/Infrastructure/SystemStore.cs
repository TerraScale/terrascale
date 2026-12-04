using System.Diagnostics;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;

namespace TerraScale.Server.Infrastructure;

public readonly record struct SystemConflict(string Message);

public readonly record struct SystemNotFound(string Message);

public readonly record struct SystemValidation(string Message);

public readonly record struct SystemStorageError(string Message);

public readonly union RegisterOutcome(AuthResponse, SystemConflict, SystemValidation, SystemStorageError);

public readonly union LoginOutcome(AuthResponse, SystemValidation, SystemStorageError);

public readonly union ProjectCreateOutcome(ProjectInfo, SystemConflict, SystemValidation, SystemStorageError);

public readonly union ProjectLookupOutcome(ProjectInfo, SystemNotFound, SystemStorageError);

public readonly union ProjectListOutcome(IReadOnlyList<ProjectInfo>, SystemStorageError);

public readonly union ApiKeyCreateOutcome(CreatedApiKeyResponse, SystemValidation, SystemStorageError);

public readonly union ApiKeyListOutcome(IReadOnlyList<ApiKeyInfo>, SystemStorageError);

public readonly union DatabaseCreateOutcome(DatabaseInfo, SystemConflict, SystemValidation, SystemStorageError);

public readonly union DatabaseLookupOutcome(DatabaseInfo, SystemNotFound, SystemStorageError);

public readonly union DatabaseListOutcome(IReadOnlyList<DatabaseInfo>, SystemStorageError);

public readonly union BucketCreateOutcome(BucketInfo, SystemConflict, SystemValidation, SystemStorageError);

public readonly union BucketLookupOutcome(BucketInfo, SystemNotFound, SystemStorageError);

public readonly union BucketListOutcome(IReadOnlyList<BucketInfo>, SystemStorageError);

public readonly union ObjectRecordOutcome(ObjectInfo, SystemStorageError);

public readonly union ObjectListOutcome(IReadOnlyList<ObjectInfo>, SystemStorageError);

public readonly union DeleteRecordOutcome(bool, SystemNotFound, SystemStorageError);

public sealed class SystemStore(DocumentEngine engine, CryptoService crypto, TimeProvider timeProvider)
{
    public const string SystemDb = "_system";

    private const string UsersCol = "users";
    private const string SessionsCol = "sessions";
    private const string ProjectsCol = "projects";
    private const string ApiKeysCol = "api_keys";
    private const string DatabasesCol = "databases";
    private const string BucketsCol = "buckets";
    private const string ObjectsCol = "objects";

    public async ValueTask InitializeAsync(CancellationToken cancellationToken)
    {
        await EnsureCollectionAsync(new CreateCollectionRequest(
            UsersCol,
            CollectionMode.Schema,
            [
                new FieldDefinition("email", FieldType.Text, Required: true, Unique: true),
                new FieldDefinition("name", FieldType.Text, Required: true),
                new FieldDefinition("password_hash", FieldType.Text, Required: true),
            ]), cancellationToken);

        await EnsureCollectionAsync(new CreateCollectionRequest(
            SessionsCol,
            CollectionMode.Schema,
            [
                new FieldDefinition("user_id", FieldType.Ref, Required: true, RefCollection: UsersCol, OnDelete: OnDeleteAction.Cascade),
                new FieldDefinition("token_hash", FieldType.Text, Required: true, Unique: true),
                new FieldDefinition("expires_at", FieldType.DateTime, Required: true),
            ]), cancellationToken);

        await EnsureCollectionAsync(new CreateCollectionRequest(
            ProjectsCol,
            CollectionMode.Schema,
            [
                new FieldDefinition("owner_id", FieldType.Ref, Required: true, RefCollection: UsersCol, OnDelete: OnDeleteAction.Cascade),
                new FieldDefinition("name", FieldType.Text, Required: true),
            ],
            [
                new IndexDefinition("owner_name", ["owner_id", "name"], Unique: true),
            ]), cancellationToken);

        await EnsureCollectionAsync(new CreateCollectionRequest(
            ApiKeysCol,
            CollectionMode.Schema,
            [
                new FieldDefinition("project_id", FieldType.Ref, Required: true, RefCollection: ProjectsCol, OnDelete: OnDeleteAction.Cascade),
                new FieldDefinition("name", FieldType.Text, Required: true),
                new FieldDefinition("prefix", FieldType.Text, Required: true),
                new FieldDefinition("key_hash", FieldType.Text, Required: true, Unique: true),
            ]), cancellationToken);

        await EnsureCollectionAsync(new CreateCollectionRequest(
            DatabasesCol,
            CollectionMode.Schema,
            [
                new FieldDefinition("project_id", FieldType.Ref, Required: true, RefCollection: ProjectsCol, OnDelete: OnDeleteAction.Cascade),
                new FieldDefinition("name", FieldType.Text, Required: true),
            ],
            [
                new IndexDefinition("project_db_name", ["project_id", "name"], Unique: true),
            ]), cancellationToken);

        await EnsureCollectionAsync(new CreateCollectionRequest(
            BucketsCol,
            CollectionMode.Schema,
            [
                new FieldDefinition("project_id", FieldType.Ref, Required: true, RefCollection: ProjectsCol, OnDelete: OnDeleteAction.Cascade),
                new FieldDefinition("name", FieldType.Text, Required: true),
            ],
            [
                new IndexDefinition("project_bucket_name", ["project_id", "name"], Unique: true),
            ]), cancellationToken);

        await EnsureCollectionAsync(new CreateCollectionRequest(
            ObjectsCol,
            CollectionMode.Schema,
            [
                new FieldDefinition("bucket_id", FieldType.Ref, Required: true, RefCollection: BucketsCol, OnDelete: OnDeleteAction.Cascade),
                new FieldDefinition("object_key", FieldType.Text, Required: true),
                new FieldDefinition("content_type", FieldType.Text, Required: true),
                new FieldDefinition("size_bytes", FieldType.Whole, Required: true),
                new FieldDefinition("sha256", FieldType.Text, Required: true),
            ],
            [
                new IndexDefinition("bucket_key", ["bucket_id", "object_key"], Unique: true),
            ]), cancellationToken);
    }

    public async ValueTask<RegisterOutcome> RegisterAsync(RegisterRequest request, CancellationToken cancellationToken)
    {
        var email = request.Email.Trim().ToLowerInvariant();
        if (email.Length < 3 || !email.Contains('@', StringComparison.Ordinal))
        {
            return new SystemValidation("Valid email address is required.");
        }
        if (request.Password.Length < 8)
        {
            return new SystemValidation("Password must be at least 8 characters.");
        }
        var name = string.IsNullOrWhiteSpace(request.Name) ? email.Split('@')[0] : request.Name.Trim();
        var hash = crypto.HashPassword(request.Password);

        var payload = BuildJson(new Dictionary<string, object?>
        {
            ["email"] = email,
            ["name"] = name,
            ["password_hash"] = hash,
        });

        var inserted = await engine.InsertDocumentAsync(SystemDb, UsersCol, payload, cancellationToken: cancellationToken);
        return inserted switch
        {
            StoredDocument doc => await IssueSessionAsync(ToUserInfo(doc), cancellationToken),
            UniqueConstraintFailure => new SystemConflict("An account with this email already exists."),
            EngineValidationFailure v => new SystemValidation(v.Message),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            DocumentNotFound dnf => new SystemStorageError(dnf.Id),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<LoginOutcome> LoginAsync(LoginRequest request, CancellationToken cancellationToken)
    {
        var email = request.Email.Trim().ToLowerInvariant();
        var query = new QueryRequest(
            Where: new FilterNode(FilterOperator.Eq, "email", ToElement(email)),
            Limit: 1);
        var result = await engine.QueryAsync(SystemDb, UsersCol, query, cancellationToken);
        return result switch
        {
            QueryResponse resp when resp.Items.Count == 1 => await VerifyAndIssueLoginAsync(resp.Items[0], request.Password, cancellationToken),
            QueryResponse => new SystemValidation("Invalid email or password."),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<bool> RevokeSessionAsync(string token, CancellationToken cancellationToken)
    {
        var tokenHash = crypto.HashToken(token);
        var found = await engine.QueryAsync(
            SystemDb,
            SessionsCol,
            new QueryRequest(Where: new FilterNode(FilterOperator.Eq, "token_hash", ToElement(tokenHash)), Limit: 1),
            cancellationToken);
        return found switch
        {
            QueryResponse resp when resp.Items.Count == 1 => await DeleteDocQuietlyAsync(SessionsCol, resp.Items[0].Id, cancellationToken),
            QueryResponse => false,
            CollectionNotFound => false,
            EngineValidationFailure => false,
            StorageFailure => false,
        };
    }

    public async ValueTask<CallerIdentity> AuthenticateBearerAsync(string token, CancellationToken cancellationToken)
    {
        var tokenHash = crypto.HashToken(token);
        if (token.StartsWith("ts_key_", StringComparison.Ordinal))
        {
            var keyQuery = await engine.QueryAsync(
                SystemDb,
                ApiKeysCol,
                new QueryRequest(Where: new FilterNode(FilterOperator.Eq, "key_hash", ToElement(tokenHash)), Limit: 1),
                cancellationToken);
            return keyQuery switch
            {
                QueryResponse resp when resp.Items.Count == 1 => new AuthenticatedApiKey(
                    resp.Items[0].Id,
                    GetString(resp.Items[0], "project_id"),
                    GetString(resp.Items[0], "name")),
                QueryResponse => new UnauthorizedCaller("Invalid API key."),
                CollectionNotFound => new UnauthorizedCaller("Auth store unavailable."),
                EngineValidationFailure => new UnauthorizedCaller("Auth validation failed."),
                StorageFailure => new UnauthorizedCaller("Auth storage unavailable."),
            };
        }

        var sessQuery = await engine.QueryAsync(
            SystemDb,
            SessionsCol,
            new QueryRequest(
                Where: new FilterNode(FilterOperator.Eq, "token_hash", ToElement(tokenHash)),
                Include: [new IncludeSpec("user_id", As: "user")],
                Limit: 1),
            cancellationToken);

        return sessQuery switch
        {
            QueryResponse resp when resp.Items.Count == 1 => ValidateSessionDoc(resp.Items[0]),
            QueryResponse => new UnauthorizedCaller("Invalid or expired session."),
            CollectionNotFound => new UnauthorizedCaller("Auth store unavailable."),
            EngineValidationFailure => new UnauthorizedCaller("Auth validation failed."),
            StorageFailure => new UnauthorizedCaller("Auth storage unavailable."),
        };
    }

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

    public async ValueTask<DeleteRecordOutcome> DeleteProjectAsync(string projectId, CancellationToken cancellationToken)
    {
        var dbs = await ListDatabasesAsync(projectId, cancellationToken);
        if (dbs is IReadOnlyList<DatabaseInfo> dbList)
        {
            for (var i = 0; i < dbList.Count; i++)
            {
                await engine.DeleteDatabaseAsync(ProjectDbKey(projectId, dbList[i].Name), cancellationToken);
            }
        }
        var del = await engine.DeleteDocumentAsync(SystemDb, ProjectsCol, projectId, cancellationToken);
        return del switch
        {
            DocumentDeleted => true,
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

    public async ValueTask<BucketCreateOutcome> CreateBucketAsync(string projectId, string name, CancellationToken cancellationToken)
    {
        var trimmed = name.Trim();
        if (!Identifiers.IsValidName(trimmed))
        {
            return new SystemValidation("Bucket name must match ^[a-z][a-z0-9_]{0,62}$.");
        }
        var payload = BuildJson(new Dictionary<string, object?>
        {
            ["project_id"] = projectId,
            ["name"] = trimmed,
        });
        var inserted = await engine.InsertDocumentAsync(SystemDb, BucketsCol, payload, cancellationToken: cancellationToken);
        return inserted switch
        {
            StoredDocument doc => ToBucketInfo(doc),
            UniqueConstraintFailure => new SystemConflict($"Bucket '{trimmed}' already exists."),
            EngineValidationFailure v => new SystemValidation(v.Message),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            DocumentNotFound dnf => new SystemStorageError(dnf.Id),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<BucketListOutcome> ListBucketsAsync(string projectId, CancellationToken cancellationToken)
    {
        var res = await engine.QueryAsync(
            SystemDb,
            BucketsCol,
            new QueryRequest(
                Where: new FilterNode(FilterOperator.Eq, "project_id", ToElement(projectId)),
                Sort: [new SortSpec("name")],
                Limit: 200),
            cancellationToken);
        return res switch
        {
            QueryResponse r => (IReadOnlyList<BucketInfo>)r.Items.Select(ToBucketInfo).ToArray(),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<BucketLookupOutcome> GetBucketByNameAsync(string projectId, string name, CancellationToken cancellationToken)
    {
        var filter = new FilterNode(
            FilterOperator.And,
            Children:
            [
                new FilterNode(FilterOperator.Eq, "project_id", ToElement(projectId)),
                new FilterNode(FilterOperator.Eq, "name", ToElement(name)),
            ]);
        var res = await engine.QueryAsync(SystemDb, BucketsCol, new QueryRequest(Where: filter, Limit: 1), cancellationToken);
        return res switch
        {
            QueryResponse r when r.Items.Count == 1 => ToBucketInfo(r.Items[0]),
            QueryResponse => new SystemNotFound($"Bucket '{name}' not found."),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<DeleteRecordOutcome> DeleteBucketAsync(string projectId, string name, CancellationToken cancellationToken)
    {
        var lookup = await GetBucketByNameAsync(projectId, name, cancellationToken);
        return lookup switch
        {
            BucketInfo info => await RemoveBucketRecordAsync(info.Id, cancellationToken),
            SystemNotFound nf => nf,
            SystemStorageError s => s,
        };
    }

    public async ValueTask<ObjectRecordOutcome> UpsertObjectMetadataAsync(
        string bucketId,
        string key,
        string contentType,
        long sizeBytes,
        string sha256,
        CancellationToken cancellationToken)
    {
        var existingFilter = new FilterNode(
            FilterOperator.And,
            Children:
            [
                new FilterNode(FilterOperator.Eq, "bucket_id", ToElement(bucketId)),
                new FilterNode(FilterOperator.Eq, "object_key", ToElement(key)),
            ]);
        var existing = await engine.QueryAsync(SystemDb, ObjectsCol, new QueryRequest(Where: existingFilter, Limit: 1), cancellationToken);
        var existingId = existing switch
        {
            QueryResponse r when r.Items.Count == 1 => r.Items[0].Id,
            QueryResponse => null,
            CollectionNotFound => null,
            EngineValidationFailure => null,
            StorageFailure => null,
        };

        var payload = BuildJson(new Dictionary<string, object?>
        {
            ["bucket_id"] = bucketId,
            ["object_key"] = key,
            ["content_type"] = contentType,
            ["size_bytes"] = sizeBytes,
            ["sha256"] = sha256,
        });

        var write = existingId is not null
            ? await engine.UpdateDocumentAsync(SystemDb, ObjectsCol, existingId, payload, partial: false, cancellationToken)
            : await engine.InsertDocumentAsync(SystemDb, ObjectsCol, payload, cancellationToken: cancellationToken);

        return write switch
        {
            StoredDocument doc => ToObjectInfo(doc),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            DocumentNotFound dnf => new SystemStorageError(dnf.Id),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<ObjectListOutcome> ListObjectsAsync(string bucketId, string? prefix, CancellationToken cancellationToken)
    {
        FilterNode filter = new(FilterOperator.Eq, "bucket_id", ToElement(bucketId));
        if (prefix is { Length: > 0 })
        {
            filter = new FilterNode(
                FilterOperator.And,
                Children:
                [
                    filter,
                    new FilterNode(FilterOperator.StartsWith, "object_key", ToElement(prefix)),
                ]);
        }

        var res = await engine.QueryAsync(
            SystemDb,
            ObjectsCol,
            new QueryRequest(Where: filter, Sort: [new SortSpec("object_key")], Limit: 500),
            cancellationToken);
        return res switch
        {
            QueryResponse r => (IReadOnlyList<ObjectInfo>)r.Items.Select(ToObjectInfo).ToArray(),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<ObjectInfo?> GetObjectMetadataAsync(string bucketId, string key, CancellationToken cancellationToken)
    {
        var filter = new FilterNode(
            FilterOperator.And,
            Children:
            [
                new FilterNode(FilterOperator.Eq, "bucket_id", ToElement(bucketId)),
                new FilterNode(FilterOperator.Eq, "object_key", ToElement(key)),
            ]);
        var res = await engine.QueryAsync(SystemDb, ObjectsCol, new QueryRequest(Where: filter, Limit: 1), cancellationToken);
        return res switch
        {
            QueryResponse r when r.Items.Count == 1 => ToObjectInfo(r.Items[0]),
            QueryResponse => null,
            CollectionNotFound => null,
            EngineValidationFailure => null,
            StorageFailure => null,
        };
    }

    public async ValueTask<DeleteRecordOutcome> DeleteObjectMetadataAsync(string bucketId, string key, CancellationToken cancellationToken)
    {
        var meta = await GetObjectMetadataAsync(bucketId, key, cancellationToken);
        if (meta is null)
        {
            return new SystemNotFound($"Object '{key}' not found.");
        }
        var del = await engine.DeleteDocumentAsync(SystemDb, ObjectsCol, meta.Id, cancellationToken);
        return del switch
        {
            DocumentDeleted => true,
            DocumentNotFound => new SystemNotFound($"Object '{key}' not found."),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public static string ProjectDbKey(string projectId, string databaseName) =>
        $"p_{projectId}_{databaseName}";

    private async ValueTask EnsureCollectionAsync(CreateCollectionRequest request, CancellationToken cancellationToken)
    {
        var outcome = await engine.CreateCollectionAsync(SystemDb, request, cancellationToken);
        _ = outcome switch
        {
            CollectionDefinition => 0,
            CollectionAlreadyExists => 0,
            EngineValidationFailure v => throw new InvalidOperationException($"System schema invalid: {v.Message}"),
            StorageFailure s => throw new InvalidOperationException($"System storage failed: {s.Detail}"),
        };
    }

    private async ValueTask<RegisterOutcome> IssueSessionAsync(UserInfo user, CancellationToken cancellationToken)
    {
        var rawToken = crypto.GenerateSecretToken("ts_sess");
        var expiresAt = timeProvider.GetUtcNow().AddDays(30).ToString("O");
        var payload = BuildJson(new Dictionary<string, object?>
        {
            ["user_id"] = user.Id,
            ["token_hash"] = crypto.HashToken(rawToken),
            ["expires_at"] = expiresAt,
        });
        var inserted = await engine.InsertDocumentAsync(SystemDb, SessionsCol, payload, cancellationToken: cancellationToken);
        return inserted switch
        {
            StoredDocument => new AuthResponse(rawToken, user),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            DocumentNotFound dnf => new SystemStorageError(dnf.Id),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<LoginOutcome> VerifyAndIssueLoginAsync(StoredDocument userDoc, string password, CancellationToken cancellationToken)
    {
        var hash = GetString(userDoc, "password_hash");
        if (!crypto.VerifyPassword(hash, password))
        {
            return new SystemValidation("Invalid email or password.");
        }
        var issued = await IssueSessionAsync(ToUserInfo(userDoc), cancellationToken);
        return issued switch
        {
            AuthResponse auth => auth,
            SystemConflict c => new SystemValidation(c.Message),
            SystemValidation v => v,
            SystemStorageError s => s,
        };
    }

    private CallerIdentity ValidateSessionDoc(StoredDocument sessionDoc)
    {
        var expiresText = GetString(sessionDoc, "expires_at");
        if (!DateTimeOffset.TryParse(expiresText, out var expiresAt) || expiresAt <= timeProvider.GetUtcNow())
        {
            return new UnauthorizedCaller("Session expired.");
        }
        if (!sessionDoc.Data.TryGetValue("user", out var userEl) || userEl.ValueKind != JsonValueKind.Object)
        {
            return new UnauthorizedCaller("Session user missing.");
        }
        var userId = userEl.TryGetProperty("id", out var idEl) && idEl.GetString() is { } uid ? uid : string.Empty;
        var email = userEl.TryGetProperty("email", out var emEl) && emEl.GetString() is { } em ? em : string.Empty;
        var name = userEl.TryGetProperty("name", out var nmEl) && nmEl.GetString() is { } nm ? nm : string.Empty;
        return new AuthenticatedUser(userId, email, name);
    }

    private async ValueTask<bool> DeleteDocQuietlyAsync(string collection, string id, CancellationToken cancellationToken)
    {
        var res = await engine.DeleteDocumentAsync(SystemDb, collection, id, cancellationToken);
        return res switch
        {
            DocumentDeleted => true,
            DocumentNotFound => false,
            CollectionNotFound => false,
            ForeignKeyFailure => false,
            StorageFailure => false,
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

    private async ValueTask<DeleteRecordOutcome> RemoveBucketRecordAsync(string bucketId, CancellationToken cancellationToken)
    {
        var del = await engine.DeleteDocumentAsync(SystemDb, BucketsCol, bucketId, cancellationToken);
        return del switch
        {
            DocumentDeleted => true,
            DocumentNotFound => new SystemNotFound("Bucket not found."),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private static UserInfo ToUserInfo(StoredDocument doc) =>
        new(doc.Id, GetString(doc, "email"), GetString(doc, "name"), doc.CreatedAt);

    private static ProjectInfo ToProjectInfo(StoredDocument doc) =>
        new(doc.Id, GetString(doc, "name"), GetString(doc, "owner_id"), doc.CreatedAt);

    private static ApiKeyInfo ToApiKeyInfo(StoredDocument doc) =>
        new(doc.Id, GetString(doc, "project_id"), GetString(doc, "name"), GetString(doc, "prefix"), doc.CreatedAt);

    private static DatabaseInfo ToDatabaseInfo(StoredDocument doc) =>
        new(doc.Id, GetString(doc, "project_id"), GetString(doc, "name"), doc.CreatedAt);

    private static BucketInfo ToBucketInfo(StoredDocument doc) =>
        new(doc.Id, GetString(doc, "project_id"), GetString(doc, "name"), doc.CreatedAt);

    private static ObjectInfo ToObjectInfo(StoredDocument doc) =>
        new(
            doc.Id,
            GetString(doc, "bucket_id"),
            GetString(doc, "object_key"),
            GetString(doc, "content_type"),
            GetLong(doc, "size_bytes"),
            GetString(doc, "sha256"),
            doc.UpdatedAt);

    private static string GetString(StoredDocument doc, string field) =>
        doc.Data.TryGetValue(field, out var el) && el.ValueKind == JsonValueKind.String && el.GetString() is { } s
            ? s
            : throw new UnreachableException($"Missing string field '{field}'.");

    private static long GetLong(StoredDocument doc, string field) =>
        doc.Data.TryGetValue(field, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var l)
            ? l
            : throw new UnreachableException($"Missing integer field '{field}'.");

    private static JsonElement BuildJson(Dictionary<string, object?> dict)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(dict, ServerJsonContext.Default.DictionaryStringObject);
        using var doc = JsonDocument.Parse(bytes);
        return doc.RootElement.Clone();
    }

    private static JsonElement ToElement(string value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, EngineJsonContext.Default.String);
        using var doc = JsonDocument.Parse(bytes);
        return doc.RootElement.Clone();
    }
}
