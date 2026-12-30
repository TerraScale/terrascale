using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;
using TerraScale.Server.Features.Auth;
using TerraScale.Ui.Runtime;

namespace TerraScale.Server.Infrastructure;

public sealed partial class SystemStore(
    DocumentEngine engine,
    CryptoService crypto,
    TimeProvider timeProvider,
    PlatformEventBus events,
    CloudflarePurgeQueue purgeQueue,
    AuthCache authCache,
    AuthLedger authLedger,
    AuthFailures authFailures,
    ServerConfig config) : IServerInitializer, IDisposable
{
    private const int MaxCachedEngineKeys = 32_768;

    private sealed record EngineKeyEntry(string ProjectId, string DatabaseName, string Key);

    private static readonly ConcurrentDictionary<(string ProjectId, string DatabaseName), string> EngineKeyCache = new();
    private static EngineKeyEntry? _lastEngineKey;

    private readonly KeyedGatePool _ownerProjectGates = new();
    private readonly KeyedGatePool _projectDatabaseGates = new();
    private readonly KeyedGatePool _databaseLifecycleGates = new();
    private readonly KeyedGatePool _apiKeyGates = new();

    internal ValueTask<GateLease> AcquireProjectDatabasesGateAsync(string projectId, CancellationToken cancellationToken) =>
        _projectDatabaseGates.AcquireAsync(projectId, cancellationToken);

    internal ValueTask<GateLease> AcquireDatabaseLifecycleGateAsync(string projectId, string databaseName, CancellationToken cancellationToken) =>
        _databaseLifecycleGates.AcquireAsync(ProjectDbKey(projectId, databaseName), cancellationToken);

    internal ValueTask<LedgerDenyOutcome> IsUserDeletedAsync(string userId, CancellationToken cancellationToken) =>
        authLedger.IsUserDeletedAsync(userId, cancellationToken);

    public void Dispose()
    {
        _ownerProjectGates.Dispose();
        _projectDatabaseGates.Dispose();
        _databaseLifecycleGates.Dispose();
        _apiKeyGates.Dispose();
    }

    public const string SystemDb = PlatformStorage.SystemDb;
    public const string AuthDbKey = PlatformStorage.AuthDbKey;
    public const string DashboardDb = PlatformStorage.DashboardDbKey;

    public static string AuthDb => PlatformStorage.AuthDb;

    int IServerInitializer.Order => 0;

    async ValueTask<StartupOutcome> IServerInitializer.InitializeServerAsync(CancellationToken cancellationToken)
    {
        var layout = await PlatformStorage.ResolveAsync(engine, config, timeProvider, EnsureStoresIntactAsync, cancellationToken);
        var refusal = layout switch
        {
            PlatformLegacyLayout => null,
            PlatformSplitLayout => null,
            PlatformLayoutRefused refused => refused.Reason,
            SystemStorageError s => $"Platform storage layout could not be read: {s.Message}",
        };
        if (refusal is not null)
        {
            return new StartupFailed("platform storage", refusal);
        }

        await InitializeAsync(cancellationToken);
        return new StartupReady();
    }

    internal const string UsersCol = "users";
    internal const string SessionsCol = "sessions";
    internal const string ProjectsCol = "projects";
    internal const string ProjectFilePurgesCol = "project_file_purges";
    public const string ApiKeysCol = "api_keys";
    internal const string DatabasesCol = "databases";
    private const string EmailVerifiedField = "email_verified";
    internal static IReadOnlyList<string> UserProfileFields { get; } = ["email", "name", EmailVerifiedField];
    private const string RegionsField = "regions";
    private const string ConsistencyField = "consistency";
    private const string ConsistencyEpochField = "consistency_epoch";
    private const string KindField = "kind";

    public const int MaxPasswordLength = 256;

    public static readonly TimeSpan SessionLifetime = TimeSpan.FromDays(30);

    public async ValueTask InitializeAsync(CancellationToken cancellationToken)
    {
        await EnsureCollectionAsync(AuthDb, new CreateCollectionRequest(
            UsersCol,
            CollectionMode.Schema,
            [
                new FieldDefinition("email", FieldType.Text, Required: true, Unique: true),
                new FieldDefinition("name", FieldType.Text, Required: true),
                new FieldDefinition("password_hash", FieldType.Text, Required: true),
                new FieldDefinition(EmailVerifiedField, FieldType.Bool),
                new FieldDefinition(FailedLoginAttemptsField, FieldType.Whole),
                new FieldDefinition(LoginLockedUntilField, FieldType.DateTime),
            ]), cancellationToken);
        await EnsureUserAccountFieldsAsync(cancellationToken);

        await EnsureCollectionAsync(AuthDb, new CreateCollectionRequest(
            SessionsCol,
            CollectionMode.Schema,
            [
                new FieldDefinition("user_id", FieldType.Ref, Required: true, RefCollection: UsersCol, OnDelete: OnDeleteAction.Cascade),
                new FieldDefinition("token_hash", FieldType.Text, Required: true, Unique: true),
                new FieldDefinition("expires_at", FieldType.DateTime, Required: true),
            ]), cancellationToken);
        await EnsureSessionFieldsAsync(cancellationToken);

        await EnsureCollectionAsync(SystemDb, new CreateCollectionRequest(
            ProjectsCol,
            CollectionMode.Schema,
            [
                OwnerField(),
                new FieldDefinition("name", FieldType.Text, Required: true),
            ],
            [
                new IndexDefinition("owner_name", ["owner_id", "name"], Unique: true),
            ]), cancellationToken);
        await EnsureProjectDeletionFieldAsync(cancellationToken);

        await EnsureCollectionAsync(SystemDb, new CreateCollectionRequest(
            ProjectFilePurgesCol,
            CollectionMode.Schema,
            [new FieldDefinition("project_id", FieldType.Text, Required: true)]), cancellationToken);

        await EnsureCollectionAsync(SystemDb, new CreateCollectionRequest(
            ApiKeysCol,
            CollectionMode.Schema,
            [
                new FieldDefinition("project_id", FieldType.Ref, Required: true, RefCollection: ProjectsCol, OnDelete: OnDeleteAction.Cascade),
                new FieldDefinition("name", FieldType.Text, Required: true),
                new FieldDefinition("prefix", FieldType.Text, Required: true),
                new FieldDefinition("key_hash", FieldType.Text, Required: true, Unique: true),
            ]), cancellationToken);
        await EnsureApiKeyLifecycleFieldsAsync(cancellationToken);

        await EnsureCollectionAsync(SystemDb, new CreateCollectionRequest(
            DatabasesCol,
            CollectionMode.Schema,
            [
                new FieldDefinition("project_id", FieldType.Ref, Required: true, RefCollection: ProjectsCol, OnDelete: OnDeleteAction.Cascade),
                new FieldDefinition("name", FieldType.Text, Required: true),
                .. DatabaseFields,
            ],
            [
                new IndexDefinition("project_db_name", ["project_id", "name"], Unique: true),
            ]), cancellationToken);
        await EnsureDatabaseFieldsAsync(cancellationToken);
    }

    internal static FieldDefinition OwnerField() =>
        PlatformStorage.IsSplit
            ? new FieldDefinition("owner_id", FieldType.Text, Required: true)
            : new FieldDefinition("owner_id", FieldType.Ref, Required: true, RefCollection: UsersCol, OnDelete: OnDeleteAction.Cascade);

    public async ValueTask<AccountRegisterOutcome> RegisterAsync(RegisterRequest request, SignInClient client, CancellationToken cancellationToken)
    {
        if (AccountRules.NormalizeEmail(request.Email) is not { } email)
        {
            return new SystemValidation("Valid email address is required.");
        }
        if (string.Equals(email, config.PlatformOwnerEmail, StringComparison.OrdinalIgnoreCase))
        {
            return new SystemConflict("An account with this email already exists.");
        }
        if (request.Password is not { Length: >= AccountRules.MinPasswordLength } password)
        {
            return new SystemValidation($"Password must be at least {AccountRules.MinPasswordLength} characters.");
        }
        if (password.Length > MaxPasswordLength)
        {
            return new SystemValidation($"Password must be at most {MaxPasswordLength} characters.");
        }
        if (AccountRules.IsWeakPassword(password))
        {
            return new SystemValidation("Password is too common or trivial; choose a stronger password.");
        }
        var name = string.IsNullOrWhiteSpace(request.Name) ? AccountRules.DefaultDisplayName(email) : AccountRules.NormalizeDisplayName(request.Name);
        if (name is null)
        {
            return new SystemValidation(AccountRules.DisplayNameError);
        }

        var hashed = await crypto.HashPasswordAsync(password, cancellationToken);
        return hashed switch
        {
            string hash => await InsertUserAsync(email, name, hash, client, cancellationToken),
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
            Limit: 1,
            IncludeTotal: false);
        var result = await engine.QueryAsync(AuthDb, UsersCol, query, cancellationToken);
        return result switch
        {
            QueryResponse resp when resp.Items.Count == 1 => await VerifyUnlessDeletedAsync(resp.Items[0], email, password, limiter, cancellationToken),
            QueryResponse => await ThrottleAndRejectAsync(email, password, limiter, cancellationToken),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<AccountLoginOutcome> VerifyUnlessDeletedAsync(
        StoredDocument userDoc,
        string email,
        string password,
        LocalRateLimiter limiter,
        CancellationToken cancellationToken)
    {
        var deleted = await authLedger.IsUserDeletedAsync(userDoc.Id, cancellationToken);
        return deleted switch
        {
            bool gone when gone => await ThrottleAndRejectAsync(email, password, limiter, cancellationToken),
            bool => await ThrottleAndVerifyAsync(userDoc, email, password, limiter, cancellationToken),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<AccountRegisterOutcome> InsertUserAsync(string email, string name, string hash, SignInClient client, CancellationToken cancellationToken)
    {
        var payload = BuildJson(new Dictionary<string, object?>
        {
            ["email"] = email,
            ["name"] = name,
            ["password_hash"] = hash,
            [EmailVerifiedField] = false,
        });

        var inserted = await engine.InsertDocumentAsync(AuthDb, UsersCol, payload, cancellationToken: cancellationToken);
        return inserted switch
        {
            StoredDocument doc => FromSession(await IssueSessionDocAsync(ToUserInfo(doc), hash, null, client, cancellationToken)),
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
            RateLimitAllowed => await VerifyUnlessLockedAsync(userDoc, email, password, cancellationToken),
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
            RateLimitAllowed => await RejectUnknownAsync(email, password, cancellationToken),
            RateLimitExceeded exceeded => new AuthThrottled(exceeded.RetryAfter),
        };
    }

    private async ValueTask<AccountLoginOutcome> RejectWithDummyVerifyAsync(string password, CancellationToken cancellationToken)
    {
        var verified = await crypto.VerifyPasswordAsync(string.Empty, password, cancellationToken);
        return verified switch
        {
            bool => new SystemValidation(InvalidLoginMessage),
            PasswordWorkBusy busy => new AuthBusy(busy.RetryAfter),
        };
    }

    public async ValueTask<SessionRevokeOutcome> RevokeSessionAsync(string token, CancellationToken cancellationToken)
    {
        var revoked = await RevokeSessionByHashAsync(crypto.HashToken(token), cancellationToken);
        var legacyRevoked = await RevokeSessionByHashAsync(crypto.LegacyHashToken(token), cancellationToken);
        return revoked switch
        {
            SystemStorageError failure => failure,
            SystemNotFound => legacyRevoked,
            bool => legacyRevoked switch
            {
                SystemStorageError failure => failure,
                SystemNotFound => true,
                bool => true,
            },
        };
    }

    private async ValueTask<SessionRevokeOutcome> RevokeSessionByHashAsync(string tokenHash, CancellationToken cancellationToken)
    {
        var found = await engine.QueryAsync(
            AuthDb,
            SessionsCol,
            new QueryRequest(Where: new FilterNode(FilterOperator.Eq, "token_hash", ToElement(tokenHash)), Limit: 1, IncludeTotal: false),
            cancellationToken);
        return found switch
        {
            QueryResponse resp when resp.Items.Count == 1 => await DenyAndDeleteSessionAsync(resp.Items[0], cancellationToken),
            QueryResponse => new SystemNotFound("Session not found."),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public void ForgetUnknownCredential(string token) => authCache.ForgetUnknownCredential(crypto.HashToken(token));

    public ValueTask<CallerIdentity> AuthenticateBearerAsync(string token, CancellationToken cancellationToken)
    {
        if (TenantTokens.IsTenantToken(token))
        {
            return AuthenticateTenantTokenAsync(token, cancellationToken);
        }

        var digest = AuthTokenDigest.Compute(token.AsSpan());
        var fast = authCache.FindFastCredential(digest);
        if (fast is CachedApiKey fastKey)
        {
            return ValueTask.FromResult(AdmitApiKey(fastKey));
        }

        if (fast is CachedSession fastSession)
        {
            return ValueTask.FromResult(AdmitSession(fastSession));
        }

        return AuthenticateBearerSlowAsync(token, digest, cancellationToken);
    }

    internal ValueTask<CallerIdentity> AuthenticateBearerSpanAsync(ReadOnlySpan<char> token, CancellationToken cancellationToken)
    {
        if (TenantTokens.IsTenantToken(token))
        {
            return AuthenticateTenantTokenAsync(token, cancellationToken);
        }

        var digest = AuthTokenDigest.Compute(token);
        var fast = authCache.FindFastCredential(digest);
        if (fast is CachedApiKey fastKey)
        {
            return ValueTask.FromResult(AdmitApiKey(fastKey));
        }

        if (fast is CachedSession fastSession)
        {
            return ValueTask.FromResult(AdmitSession(fastSession));
        }

        return AuthenticateBearerSlowAsync(token.ToString(), digest, cancellationToken);
    }

    private ValueTask<CallerIdentity> AuthenticateBearerSlowAsync(string token, AuthTokenDigest digest, CancellationToken cancellationToken)
    {
        var epoch = authCache.Epoch;
        var tokenHash = crypto.HashToken(token);
        var cached = authCache.FindCredential(tokenHash);
        switch (cached)
        {
            case CachedApiKey key:
                authCache.RememberFastCredential(digest, tokenHash, key, epoch);
                return ValueTask.FromResult(AdmitApiKey(key));
            case CachedSession session:
                authCache.RememberFastCredential(digest, tokenHash, session, epoch);
                return ValueTask.FromResult(AdmitSession(session));
            case UnknownApiKey unknown:
                return ValueTask.FromResult<CallerIdentity>(new UnauthorizedCaller(unknown.Reason) { Code = unknown.Code });
            case UnknownSession unknown:
                return ValueTask.FromResult<CallerIdentity>(new UnauthorizedCaller(unknown.Reason));
            case CredentialNotCached:
                return ResolveCredentialAsync(token, tokenHash, digest, cancellationToken);
        }

        throw new UnreachableException();
    }

    private async ValueTask<CallerIdentity> ResolveCredentialAsync(string token, string tokenHash, AuthTokenDigest digest, CancellationToken cancellationToken)
    {
        var epoch = authCache.Epoch;
        if (token.StartsWith("ts_key_", StringComparison.Ordinal))
        {
            var key = await ResolveApiKeyAsync(token, tokenHash, cancellationToken);
            return key switch
            {
                CachedApiKey found => RememberAndAdmitApiKey(digest, tokenHash, found, epoch),
                UnknownApiKey unknown => new UnauthorizedCaller(unknown.Reason) { Code = authCache.RememberCredential(tokenHash, unknown, epoch).Code },
                UnauthorizedCaller failure => failure,
            };
        }

        var session = await ResolveSessionAsync(token, tokenHash, cancellationToken);
        return session switch
        {
            CachedSession found => RememberAndAdmitSession(digest, tokenHash, found, epoch),
            UnknownSession unknown => new UnauthorizedCaller(authCache.RememberCredential(tokenHash, unknown, epoch).Reason),
            UnauthorizedCaller failure => failure,
        };
    }

    private CallerIdentity RememberAndAdmitApiKey(in AuthTokenDigest digest, string tokenHash, CachedApiKey found, AuthCacheEpoch epoch)
    {
        var remembered = authCache.RememberCredential(tokenHash, found, epoch);
        authCache.RememberFastCredential(digest, tokenHash, remembered, epoch);
        return AdmitApiKey(remembered);
    }

    private CallerIdentity RememberAndAdmitSession(in AuthTokenDigest digest, string tokenHash, CachedSession found, AuthCacheEpoch epoch)
    {
        var remembered = authCache.RememberCredential(tokenHash, found, epoch);
        authCache.RememberFastCredential(digest, tokenHash, remembered, epoch);
        return AdmitSession(remembered);
    }

    internal static ReadOnlySpan<char> DatabaseNameOf(string databaseKey)
    {
        ArgumentNullException.ThrowIfNull(databaseKey);
        var separator = databaseKey.StartsWith("p_", StringComparison.Ordinal) ? databaseKey.IndexOf('_', 2) : -1;
        return separator < 0 ? default : databaseKey.AsSpan(separator + 1);
    }

    public static string ProjectDbKey(string projectId, string databaseName) =>
        $"p_{projectId}_{databaseName}";

    public static string ResolveEngineKey(string projectId, string databaseName)
    {
        var last = Volatile.Read(ref _lastEngineKey);
        if (last is not null
            && string.Equals(last.ProjectId, projectId, StringComparison.Ordinal)
            && string.Equals(last.DatabaseName, databaseName, StringComparison.Ordinal))
        {
            return last.Key;
        }

        if (EngineKeyCache.TryGetValue((projectId, databaseName), out var cached))
        {
            Volatile.Write(ref _lastEngineKey, new EngineKeyEntry(projectId, databaseName, cached));
            return cached;
        }

        if (EngineKeyCache.Count >= MaxCachedEngineKeys)
        {
            EngineKeyCache.Clear();
        }

        var created = PlatformStorage.ResolveEngineKey(projectId, databaseName);
        var stored = EngineKeyCache.GetOrAdd((projectId, databaseName), created);
        Volatile.Write(ref _lastEngineKey, new EngineKeyEntry(projectId, databaseName, stored));
        return stored;
    }

    public async ValueTask<AuthUserByEmailOutcome> FindUserByEmailAsync(string email, CancellationToken cancellationToken)
    {
        if (AccountRules.NormalizeEmail(email) is not { } normalized)
        {
            return new UserNotFound(email);
        }

        var result = await engine.QueryAsync(
            AuthDb,
            UsersCol,
            new QueryRequest(Where: new FilterNode(FilterOperator.Eq, "email", ToElement(normalized)), Select: UserProfileFields, Limit: 1, IncludeTotal: false),
            cancellationToken);
        return result switch
        {
            QueryResponse resp when resp.Items.Count == 1 => ToUserInfo(resp.Items[0]),
            QueryResponse => new UserNotFound(normalized),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask EnsureUserAccountFieldsAsync(CancellationToken cancellationToken)
    {
        var existing = await engine.GetCollectionAsync(AuthDb, UsersCol, cancellationToken);
        var present = existing switch
        {
            CollectionDefinition definition => definition.Fields.Select(static field => field.Name).ToHashSet(StringComparer.Ordinal),
            CollectionNotFound nf => throw new InvalidOperationException($"System collection '{nf.Name}' is missing."),
            StorageFailure s => throw new InvalidOperationException($"System storage failed: {s.Detail}"),
        };

        foreach (var field in AccountFields())
        {
            if (present.Contains(field.Name))
            {
                continue;
            }

            var added = await engine.AddFieldAsync(AuthDb, UsersCol, field, cancellationToken);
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
    }

    private static FieldDefinition[] AccountFields() =>
    [
        new(EmailVerifiedField, FieldType.Bool),
        new(FailedLoginAttemptsField, FieldType.Whole),
        new(LoginLockedUntilField, FieldType.DateTime),
    ];

    private static FieldDefinition[] DatabaseFields =>
    [
        new(RegionsField, FieldType.Json),
        new("tenant_id", FieldType.Text),
        new("tenant_name", FieldType.Text),
        new("tenant_environment", FieldType.Text),
        new("tenant_service", FieldType.Text),
        new("tenant_template", FieldType.Text),
        new("tenant_version", FieldType.Whole),
        new("tenant_state", FieldType.Text),
        new(FirstDatabaseField, FieldType.Text),
        new(ConsistencyField, FieldType.Text),
        new(ConsistencyEpochField, FieldType.Whole),
        new(KindField, FieldType.Text),
        new(UseField, FieldType.Text),
    ];

    internal const string FirstDatabaseField = "first_of_project";

    private static CreateIndexRequest[] DatabaseIndexes =>
    [
        new("db_tenant_name", ["project_id", "tenant_id", "name"]),
        new("db_tenant_environment", ["project_id", "tenant_id", "tenant_environment", "tenant_service", "tenant_name"]),
        new("db_tenant_template", ["project_id", "tenant_template", "name"]),
        new("db_tenant_template_version", ["project_id", "tenant_template", "tenant_version", "name"]),
        new("db_tenant_template_logical", ["project_id", "tenant_template", "tenant_name", "name"]),
        new("db_tenant_state", ["project_id", "tenant_state", "name"]),
        new("db_tenant_scope", ["project_id", "tenant_environment", "tenant_service", "name"]),
        new("db_tenant_logical_name", ["project_id", "tenant_name", "name"]),
        new("db_first_run", [FirstDatabaseField], Unique: true),
    ];

    private async ValueTask EnsureDatabaseFieldsAsync(CancellationToken cancellationToken)
    {
        var existing = await engine.GetCollectionAsync(SystemDb, DatabasesCol, cancellationToken);
        var definition = existing switch
        {
            CollectionDefinition found => found,
            CollectionNotFound nf => throw new InvalidOperationException($"System collection '{nf.Name}' is missing."),
            StorageFailure s => throw new InvalidOperationException($"System storage failed: {s.Detail}"),
        };
        var present = definition.Fields.Select(static field => field.Name).ToHashSet(StringComparer.Ordinal);

        foreach (var field in DatabaseFields)
        {
            if (present.Contains(field.Name))
            {
                continue;
            }

            var added = await engine.AddFieldAsync(SystemDb, DatabasesCol, field, cancellationToken);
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

        var existingIndexes = definition.Indexes.Select(static index => index.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var index in DatabaseIndexes)
        {
            if (existingIndexes.Contains(index.Name))
            {
                continue;
            }

            var created = await engine.CreateIndexAsync(SystemDb, DatabasesCol, index, cancellationToken);
            _ = created switch
            {
                CollectionDefinition => 0,
                CollectionNotFound nf => throw new InvalidOperationException($"System collection '{nf.Name}' is missing."),
                EngineValidationFailure v => throw new InvalidOperationException($"System schema invalid: {v.Message}"),
                UniqueConstraintFailure u => throw new InvalidOperationException($"System schema invalid: {u.Detail}"),
                ForeignKeyFailure fk => throw new InvalidOperationException($"System schema invalid: {fk.Detail}"),
                StorageFailure s => throw new InvalidOperationException($"System storage failed: {s.Detail}"),
            };
        }
    }

    private async ValueTask EnsureStoresIntactAsync(CancellationToken cancellationToken)
    {
        await EnsureIntegrityAsync(SystemDb, cancellationToken);
        if (config.PlatformSplit)
        {
            await EnsureIntegrityAsync(AuthDbKey, cancellationToken);
        }
    }

    private async ValueTask EnsureIntegrityAsync(string databaseKey, CancellationToken cancellationToken)
    {
        var outcome = await engine.CheckIntegrityAsync(databaseKey, cancellationToken);
        _ = outcome switch
        {
            DatabaseIntegrityOk => 0,
            DatabaseIntegrityMissing => 0,
            DatabaseIntegrityCorrupt corrupt => throw new InvalidOperationException($"Platform storage '{databaseKey}' failed its integrity check: {corrupt.Detail}"),
            StorageFailure s => throw new InvalidOperationException($"Platform storage '{databaseKey}' integrity check could not run: {s.Detail}"),
        };
    }

    private ValueTask EnsureCollectionAsync(CreateCollectionRequest request, CancellationToken cancellationToken) =>
        EnsureCollectionAsync(SystemDb, request, cancellationToken);

    private async ValueTask EnsureCollectionAsync(string databaseKey, CreateCollectionRequest request, CancellationToken cancellationToken)
    {
        var outcome = await engine.CreateCollectionAsync(databaseKey, request, cancellationToken);
        _ = outcome switch
        {
            CollectionDefinition => 0,
            CollectionAlreadyExists => 0,
            EngineValidationFailure v => throw new InvalidOperationException($"System schema invalid: {v.Message}"),
            StorageFailure s => throw new InvalidOperationException($"System storage failed: {s.Detail}"),
        };
    }

    public async ValueTask<SessionIssueOutcome> IssueSessionAsync(UserInfo user, SignInClient client, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        var userDoc = await LoadUserDocAsync(user.Id, cancellationToken);
        return userDoc switch
        {
            StoredDocument doc => await IssueSessionDocAsync(user, GetOptionalString(doc, "password_hash"), null, client, cancellationToken),
            UserNotFound => new SystemStorageError($"User '{user.Id}' no longer exists."),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<AccountLoginOutcome> VerifyLoginPasswordAsync(StoredDocument userDoc, string email, string password, FailureTurn turn, CancellationToken cancellationToken)
    {
        var hash = GetOptionalString(userDoc, "password_hash") ?? string.Empty;
        var verified = await crypto.VerifyPasswordAsync(hash, password, cancellationToken);
        return verified switch
        {
            bool matched when matched => await AdmitUnlessRetiredAsync(userDoc, email, hash, turn, cancellationToken),
            bool => await RegisterLoginFailureAsync(turn, email, cancellationToken),
            PasswordWorkBusy busy => new AuthBusy(busy.RetryAfter),
        };
    }

    private ValueTask<bool> DeleteDocQuietlyAsync(string collection, string id, CancellationToken cancellationToken) =>
        DeleteDocQuietlyAsync(SystemDb, collection, id, cancellationToken);

    private async ValueTask<bool> DeleteDocQuietlyAsync(string databaseKey, string collection, string id, CancellationToken cancellationToken)
    {
        var res = await engine.DeleteDocumentAsync(databaseKey, collection, id, cancellationToken);
        return res switch
        {
            DocumentDeleted => true,
            DocumentNotFound => false,
            CollectionNotFound => false,
            ForeignKeyFailure => false,
            StorageFailure => false,
        };
    }

    internal static UserInfo ToUserInfo(StoredDocument doc) =>
        new(
            doc.Id,
            GetString(doc, "email"),
            GetString(doc, "name"),
            doc.CreatedAt,
            doc.Data.TryGetValue(EmailVerifiedField, out var verified) && verified.ValueKind == JsonValueKind.True);

    private static ProjectInfo ToProjectInfo(StoredDocument doc) =>
        new(doc.Id, GetString(doc, "name"), GetString(doc, "owner_id"), doc.CreatedAt)
        {
            IsPlatform = PlatformIdentity.IsPlatformProject(doc.Id),
            IsPersonal = doc.Data.TryGetValue("personal_owner", out var owner) && owner.ValueKind == JsonValueKind.String,
        };

    private static ApiKeyInfo ToApiKeyInfo(StoredDocument doc) =>
        new(doc.Id, GetString(doc, "project_id"), GetString(doc, "name"), GetString(doc, "prefix"), doc.CreatedAt);

    internal static DatabaseInfo ToDatabaseInfo(StoredDocument doc)
    {
        var projectId = GetString(doc, "project_id");
        var name = GetString(doc, "name");
        return new(doc.Id, projectId, name, doc.CreatedAt)
        {
            IsPlatform = PlatformIdentity.IsProtectedDatabase(projectId, name),
            Regions = GetStringArray(doc, RegionsField),
            Use = GetOptionalString(doc, UseField),
            Consistency = GetOptionalString(doc, ConsistencyField) is { } consistency && Features.Consistency.DatabaseConsistency.IsKnown(consistency)
                ? consistency
                : Features.Consistency.DatabaseConsistency.Eventual,
            ConsistencyEpoch = doc.Data.TryGetValue(ConsistencyEpochField, out var changed) && changed.ValueKind == JsonValueKind.Number && changed.TryGetInt64(out var epoch) ? epoch : 0,
            IsUserPool = string.Equals(GetOptionalString(doc, KindField), Features.UserPools.PoolNames.Kind, StringComparison.Ordinal),
            Tenant = GetOptionalString(doc, "tenant_id") is { Length: > 0 } tenantId
                ? new TenantDatabaseBinding(
                    tenantId,
                    GetString(doc, "tenant_name"),
                    GetString(doc, "tenant_environment"),
                    GetString(doc, "tenant_service"),
                    GetOptionalString(doc, "tenant_template"),
                    doc.Data.TryGetValue("tenant_version", out var version) && version.ValueKind == JsonValueKind.Number && version.TryGetInt32(out var value) ? value : null,
                    GetString(doc, "tenant_state"))
                : null,
        };
    }

    private static IReadOnlyList<string> GetStringArray(StoredDocument doc, string field)
    {
        if (!doc.Data.TryGetValue(field, out var el) || el.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var set = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String
                && Features.Databases.DatabaseRegions.NormalizeRegion(item.GetString()) is { } normalized)
            {
                set.Add(normalized);
            }
        }

        return set.Count == 0 ? [] : [.. set];
    }

    private static string? GetOptionalString(StoredDocument doc, string field) =>
        doc.Data.TryGetValue(field, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static string GetString(StoredDocument doc, string field) =>
        doc.Data.TryGetValue(field, out var el) && el.ValueKind == JsonValueKind.String && el.GetString() is { } s
            ? s
            : throw new UnreachableException($"Missing string field '{field}'.");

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
