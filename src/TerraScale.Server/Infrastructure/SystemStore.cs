using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Server.Features.Auth;

namespace TerraScale.Server.Infrastructure;

public sealed partial class SystemStore(
    DocumentEngine engine,
    CryptoService crypto,
    TimeProvider timeProvider,
    FileBlobStore blobs,
    PlatformEventBus events) : IServerInitializer
{
    public const string SystemDb = "_system";

    int IServerInitializer.Order => 0;

    async ValueTask<StartupOutcome> IServerInitializer.InitializeServerAsync(CancellationToken cancellationToken)
    {
        await InitializeAsync(cancellationToken);
        return new StartupReady();
    }

    private const string UsersCol = "users";
    private const string SessionsCol = "sessions";
    private const string ProjectsCol = "projects";
    private const string ApiKeysCol = "api_keys";
    private const string DatabasesCol = "databases";
    private const string BucketsCol = "buckets";
    private const string ObjectsCol = "objects";
    private const string EmailVerifiedField = "email_verified";

    public const int MaxPasswordLength = 256;

    public static readonly TimeSpan SessionLifetime = TimeSpan.FromDays(30);

    public async ValueTask InitializeAsync(CancellationToken cancellationToken)
    {
        await EnsureIntegrityAsync(cancellationToken);
        await EnsureCollectionAsync(new CreateCollectionRequest(
            UsersCol,
            CollectionMode.Schema,
            [
                new FieldDefinition("email", FieldType.Text, Required: true, Unique: true),
                new FieldDefinition("name", FieldType.Text, Required: true),
                new FieldDefinition("password_hash", FieldType.Text, Required: true),
                new FieldDefinition(EmailVerifiedField, FieldType.Bool),
            ]), cancellationToken);
        await EnsureUserEmailVerifiedFieldAsync(cancellationToken);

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
        await EnsureApiKeyLifecycleFieldsAsync(cancellationToken);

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

    public async ValueTask<AccountRegisterOutcome> RegisterAsync(RegisterRequest request, CancellationToken cancellationToken)
    {
        if (AccountRules.NormalizeEmail(request.Email) is not { } email)
        {
            return new SystemValidation("Valid email address is required.");
        }
        if (request.Password is not { Length: >= AccountRules.MinPasswordLength } password)
        {
            return new SystemValidation($"Password must be at least {AccountRules.MinPasswordLength} characters.");
        }
        if (password.Length > MaxPasswordLength)
        {
            return new SystemValidation($"Password must be at most {MaxPasswordLength} characters.");
        }
        var name = string.IsNullOrWhiteSpace(request.Name) ? AccountRules.DefaultDisplayName(email) : AccountRules.NormalizeDisplayName(request.Name);
        if (name is null)
        {
            return new SystemValidation(AccountRules.DisplayNameError);
        }

        var hashed = await crypto.HashPasswordAsync(password, cancellationToken);
        return hashed switch
        {
            string hash => await InsertUserAsync(email, name, hash, cancellationToken),
            PasswordWorkBusy busy => new AuthBusy(busy.RetryAfter),
        };
    }

    public async ValueTask<AccountLoginOutcome> VerifyLoginAsync(LoginRequest request, LocalRateLimiter limiter, CancellationToken cancellationToken)
    {
        if (request.Password is not { Length: > 0 and <= MaxPasswordLength } password)
        {
            return new SystemValidation("Invalid email or password.");
        }
        if (AccountRules.NormalizeEmail(request.Email) is not { } email)
        {
            return await RejectWithDummyVerifyAsync(password, cancellationToken);
        }

        var query = new QueryRequest(
            Where: new FilterNode(FilterOperator.Eq, "email", ToElement(email)),
            Limit: 1);
        var result = await engine.QueryAsync(SystemDb, UsersCol, query, cancellationToken);
        return result switch
        {
            QueryResponse resp when resp.Items.Count == 1 => await ThrottleAndVerifyAsync(resp.Items[0], email, password, limiter, cancellationToken),
            QueryResponse => await ThrottleAndRejectAsync(email, password, limiter, cancellationToken),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<AccountRegisterOutcome> InsertUserAsync(string email, string name, string hash, CancellationToken cancellationToken)
    {
        var payload = BuildJson(new Dictionary<string, object?>
        {
            ["email"] = email,
            ["name"] = name,
            ["password_hash"] = hash,
            [EmailVerifiedField] = false,
        });

        var inserted = await engine.InsertDocumentAsync(SystemDb, UsersCol, payload, cancellationToken: cancellationToken);
        return inserted switch
        {
            StoredDocument doc => FromSession(await IssueSessionAsync(ToUserInfo(doc), cancellationToken)),
            UniqueConstraintFailure => new SystemConflict("An account with this email already exists."),
            EngineValidationFailure v => new SystemValidation(v.Message),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            DocumentNotFound dnf => new SystemStorageError(dnf.Id),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private static AccountRegisterOutcome FromSession(SessionIssueOutcome issued) => issued switch
    {
        AuthResponse auth => auth,
        SystemStorageError s => s,
    };

    private async ValueTask<AccountLoginOutcome> ThrottleAndVerifyAsync(
        StoredDocument userDoc,
        string email,
        string password,
        LocalRateLimiter limiter,
        CancellationToken cancellationToken)
    {
        var decision = limiter.Acquire($"{LocalRateLimiter.LoginEmailKeyPrefix}{email}");
        return decision switch
        {
            RateLimitAllowed => await VerifyLoginPasswordAsync(userDoc, password, cancellationToken),
            RateLimitExceeded exceeded => new AuthThrottled(exceeded.RetryAfter),
        };
    }

    private async ValueTask<AccountLoginOutcome> ThrottleAndRejectAsync(
        string email,
        string password,
        LocalRateLimiter limiter,
        CancellationToken cancellationToken)
    {
        var decision = limiter.Acquire($"{LocalRateLimiter.LoginEmailKeyPrefix}{email}");
        return decision switch
        {
            RateLimitAllowed => await RejectWithDummyVerifyAsync(password, cancellationToken),
            RateLimitExceeded exceeded => new AuthThrottled(exceeded.RetryAfter),
        };
    }

    private async ValueTask<AccountLoginOutcome> RejectWithDummyVerifyAsync(string password, CancellationToken cancellationToken)
    {
        var verified = await crypto.VerifyPasswordAsync(string.Empty, password, cancellationToken);
        return verified switch
        {
            bool => new SystemValidation("Invalid email or password."),
            PasswordWorkBusy busy => new AuthBusy(busy.RetryAfter),
        };
    }

    public async ValueTask<bool> RevokeSessionAsync(string token, CancellationToken cancellationToken)
    {
        var revoked = await RevokeSessionByHashAsync(crypto.HashToken(token), cancellationToken);
        var legacyRevoked = await RevokeSessionByHashAsync(crypto.LegacyHashToken(token), cancellationToken);
        return revoked || legacyRevoked;
    }

    private async ValueTask<bool> RevokeSessionByHashAsync(string tokenHash, CancellationToken cancellationToken)
    {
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
        if (!token.StartsWith("ts_key_", StringComparison.Ordinal))
        {
            return await AuthenticateSessionTokenAsync(token, cancellationToken);
        }

        var current = await AuthenticateWithHashAsync(token, crypto.HashToken(token), cancellationToken);
        return current switch
        {
            UnauthorizedCaller => await AuthenticateWithHashAsync(token, crypto.LegacyHashToken(token), cancellationToken),
            AuthenticatedUser user => user,
            AuthenticatedApiKey key => key,
        };
    }

    public static string ProjectDbKey(string projectId, string databaseName) =>
        $"p_{projectId}_{databaseName}";

    private async ValueTask<CallerIdentity> AuthenticateWithHashAsync(string token, string tokenHash, CancellationToken cancellationToken)
    {
        if (token.StartsWith("ts_key_", StringComparison.Ordinal))
        {
            return await AuthenticateApiKeyAsync(tokenHash, cancellationToken);
        }

        return await AuthenticateSessionTokenAsync(token, cancellationToken);
    }

    private async ValueTask EnsureUserEmailVerifiedFieldAsync(CancellationToken cancellationToken)
    {
        var existing = await engine.GetCollectionAsync(SystemDb, UsersCol, cancellationToken);
        var hasField = existing switch
        {
            CollectionDefinition definition => definition.Fields.Any(static field => field.Name == EmailVerifiedField),
            CollectionNotFound nf => throw new InvalidOperationException($"System collection '{nf.Name}' is missing."),
            StorageFailure s => throw new InvalidOperationException($"System storage failed: {s.Detail}"),
        };
        if (hasField)
        {
            return;
        }

        var added = await engine.AddFieldAsync(SystemDb, UsersCol, new FieldDefinition(EmailVerifiedField, FieldType.Bool), cancellationToken);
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

    private async ValueTask EnsureIntegrityAsync(CancellationToken cancellationToken)
    {
        var outcome = await engine.CheckIntegrityAsync(SystemDb, cancellationToken);
        _ = outcome switch
        {
            DatabaseIntegrityOk => 0,
            DatabaseIntegrityMissing => 0,
            DatabaseIntegrityCorrupt corrupt => throw new InvalidOperationException($"System storage failed its integrity check: {corrupt.Detail}"),
            StorageFailure s => throw new InvalidOperationException($"System storage integrity check could not run: {s.Detail}"),
        };
    }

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

    public async ValueTask<SessionIssueOutcome> IssueSessionAsync(UserInfo user, CancellationToken cancellationToken)
    {
        var rawToken = crypto.GenerateSecretToken("ts_sess");
        var expiresAt = timeProvider.GetUtcNow().Add(SessionLifetime).ToString("O", CultureInfo.InvariantCulture);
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

    private async ValueTask<AccountLoginOutcome> VerifyLoginPasswordAsync(StoredDocument userDoc, string password, CancellationToken cancellationToken)
    {
        var hash = GetOptionalString(userDoc, "password_hash") ?? string.Empty;
        var verified = await crypto.VerifyPasswordAsync(hash, password, cancellationToken);
        return verified switch
        {
            bool matched when matched => ToUserInfo(userDoc),
            bool => new SystemValidation("Invalid email or password."),
            PasswordWorkBusy busy => new AuthBusy(busy.RetryAfter),
        };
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

    private static UserInfo ToUserInfo(StoredDocument doc) =>
        new(
            doc.Id,
            GetString(doc, "email"),
            GetString(doc, "name"),
            doc.CreatedAt,
            doc.Data.TryGetValue(EmailVerifiedField, out var verified) && verified.ValueKind == JsonValueKind.True);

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

    private static string? GetOptionalString(StoredDocument doc, string field) =>
        doc.Data.TryGetValue(field, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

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
        var bytes = JsonSerializer.SerializeToUtf8Bytes(dict, ServerJson.Options);
        using var doc = JsonDocument.Parse(bytes);
        return doc.RootElement.Clone();
    }

    private static JsonElement ToElement(string value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, ServerJson.Options);
        using var doc = JsonDocument.Parse(bytes);
        return doc.RootElement.Clone();
    }
}
