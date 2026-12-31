using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Http.Features;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public readonly record struct AuthorizedDatabase(ProjectInfo Project, DatabaseInfo Database, string EngineKey);

public readonly union DatabaseAccessOutcome(AuthorizedDatabase, AccessDenied);

public readonly record struct AuthorizedDocumentRead(ProjectInfo Project, DatabaseInfo Database, string EngineKey, bool EdgeCacheable);

public readonly union DatabaseReadAccessOutcome(AuthorizedDocumentRead, AccessDenied);

public sealed class DatabaseAccess : IDisposable
{
    private const string EdgeTokenPrefix = EdgeReadToken.Version + ".";
    private const int MaxCachedReadTokens = 16_384;

    private static readonly object ResolvedDatabaseItem = new();

    private readonly record struct CachedReadToken(string Token, DateTimeOffset RefreshAt);

    private readonly RequestAuth auth;
    private readonly SystemStore systemStore;
    private readonly EdgeReadToken edgeReadToken;
    private readonly BillingStore billing;
    private readonly TenantDatabaseActivation activation;
    private readonly ILogger<DatabaseAccess> logger;
    private readonly ConcurrentDictionary<(string ProjectId, string CallerId), CachedReadToken> _readTokens =
        new(OrdinalPairComparer.Instance);
    private readonly Lock _readTokenSweepGate = new();
    private readonly IDisposable _authInvalidationSubscription;
    private int _readTokenCount;

    public DatabaseAccess(
        RequestAuth auth,
        SystemStore systemStore,
        EdgeReadToken edgeReadToken,
        BillingStore billing,
        TenantDatabaseActivation activation,
        ILogger<DatabaseAccess> logger)
    {
        this.auth = auth;
        this.systemStore = systemStore;
        this.edgeReadToken = edgeReadToken;
        this.billing = billing;
        this.activation = activation;
        this.logger = logger;
        _authInvalidationSubscription = auth.AuthCache.OnReadTokenInvalidated(OnAuthInvalidated);
    }

    public void Dispose() => _authInvalidationSubscription.Dispose();

    public void InvalidateProjectReadTokens(string projectId)
    {
        ArgumentException.ThrowIfNullOrEmpty(projectId);
        foreach (var entry in _readTokens)
        {
            if (string.Equals(entry.Key.ProjectId, projectId, StringComparison.Ordinal)
                && _readTokens.TryRemove(entry.Key, out _))
            {
                Interlocked.Decrement(ref _readTokenCount);
            }
        }
    }

    public void InvalidateCallerReadTokens(string callerId)
    {
        ArgumentException.ThrowIfNullOrEmpty(callerId);
        foreach (var entry in _readTokens)
        {
            if (string.Equals(entry.Key.CallerId, callerId, StringComparison.Ordinal)
                && _readTokens.TryRemove(entry.Key, out _))
            {
                Interlocked.Decrement(ref _readTokenCount);
            }
        }
    }

    public void ClearReadTokens()
    {
        _readTokens.Clear();
        Volatile.Write(ref _readTokenCount, 0);
    }

    private void OnAuthInvalidated(string? callerId)
    {
        if (callerId is null)
        {
            ClearReadTokens();
            return;
        }

        InvalidateCallerReadTokens(callerId);
    }

    internal static void StashResolvedDatabase(HttpContext context, DatabaseInfo database)
    {
        if (context.Features.Get<ParsedDatabaseRouteFeature>() is { } parsed)
        {
            parsed.ResolvedDatabase = database;
            return;
        }

        context.Items[ResolvedDatabaseItem] = database;
    }

    internal static bool TryGetStashedDatabase(
        HttpContext context,
        string projectId,
        string databaseName,
        [NotNullWhen(true)] out DatabaseInfo? database)
    {
        if (context.Features.Get<ParsedDatabaseRouteFeature>()?.ResolvedDatabase is { } parsedFound
            && string.Equals(parsedFound.ProjectId, projectId, StringComparison.Ordinal)
            && string.Equals(parsedFound.Name, databaseName, StringComparison.Ordinal))
        {
            database = parsedFound;
            return true;
        }

        if (context.Features.Get<IItemsFeature>()?.Items is { } items
            && items.TryGetValue(ResolvedDatabaseItem, out var value)
            && value is DatabaseInfo found
            && string.Equals(found.ProjectId, projectId, StringComparison.Ordinal)
            && string.Equals(found.Name, databaseName, StringComparison.Ordinal))
        {
            database = found;
            return true;
        }

        database = null;
        return false;
    }

    public ValueTask<DatabaseAccessOutcome> AuthorizeAsync(HttpContext context, CancellationToken cancellationToken)
    {
        var (projectId, databaseName) = ResolveRouteIds(context);
        return AuthorizeAsync(context, projectId, databaseName, cancellationToken);
    }

    private ValueTask<DatabaseAccessOutcome> AuthorizeAsync(
        HttpContext context, string projectId, string databaseName, CancellationToken cancellationToken)
    {
        var projectTask = auth.AuthorizeProjectAsync(context, projectId, cancellationToken);
        if (!projectTask.IsCompletedSuccessfully)
        {
            return AuthorizeSlowAsync(context, projectTask, databaseName, cancellationToken);
        }

        return CompleteAuthorizeAfterProjectAsync(context, projectTask.Result, databaseName, cancellationToken);
    }

    private async ValueTask<DatabaseAccessOutcome> AuthorizeSlowAsync(
        HttpContext context,
        ValueTask<ProjectAccessOutcome> pendingProject,
        string databaseName,
        CancellationToken cancellationToken) =>
        await CompleteAuthorizeAfterProjectAsync(context, await pendingProject, databaseName, cancellationToken);

    private ValueTask<DatabaseAccessOutcome> CompleteAuthorizeAfterProjectAsync(
        HttpContext context,
        ProjectAccessOutcome projectAccess,
        string databaseName,
        CancellationToken cancellationToken) =>
        projectAccess switch
        {
            AccessDenied denied => ValueTask.FromResult<DatabaseAccessOutcome>(denied),
            AuthorizedProjectAccess ok => ResolveAndFinalizeDatabaseAsync(context, ok.Project, databaseName, cancellationToken),
        };

    private ValueTask<DatabaseAccessOutcome> ResolveAndFinalizeDatabaseAsync(
        HttpContext context,
        ProjectInfo project,
        string databaseName,
        CancellationToken cancellationToken)
    {
        var resolvedTask = ResolveDatabaseAsync(context, project, databaseName, cancellationToken);
        if (resolvedTask.IsCompletedSuccessfully)
        {
            return FinalizeDatabaseAccessAsync(context, resolvedTask.Result, cancellationToken);
        }

        return FinalizeDatabaseAccessSlowAsync(context, resolvedTask, cancellationToken);
    }

    private async ValueTask<DatabaseAccessOutcome> FinalizeDatabaseAccessSlowAsync(
        HttpContext context,
        ValueTask<DatabaseAccessOutcome> pendingAccess,
        CancellationToken cancellationToken) =>
        await FinalizeDatabaseAccessAsync(context, await pendingAccess, cancellationToken);

    private ValueTask<DatabaseAccessOutcome> FinalizeDatabaseAccessAsync(
        HttpContext context,
        DatabaseAccessOutcome access,
        CancellationToken cancellationToken) =>
        access switch
        {
            AuthorizedDatabase granted when DatabaseReadiness.Blocks(context, granted.Database) =>
                ValueTask.FromResult<DatabaseAccessOutcome>(new AccessDenied(409, new ApiError(DatabaseReadiness.Code, DatabaseReadiness.Message))),
            AuthorizedDatabase granted => PrepareMutationAsync(context, Stamp(context, granted), cancellationToken),
            AccessDenied denied => ValueTask.FromResult<DatabaseAccessOutcome>(denied),
        };

    private ValueTask<DatabaseAccessOutcome> PrepareMutationAsync(
        HttpContext context,
        AuthorizedDatabase granted,
        CancellationToken cancellationToken)
    {
        if (!RequiresActivation(context))
        {
            return ValueTask.FromResult<DatabaseAccessOutcome>(granted);
        }

        var prepared = activation.PrepareAsync(context, granted, cancellationToken);
        if (prepared.IsCompletedSuccessfully)
        {
            return ValueTask.FromResult(Prepared(granted, prepared.Result));
        }

        return PrepareMutationSlowAsync(granted, prepared);
    }

    private static async ValueTask<DatabaseAccessOutcome> PrepareMutationSlowAsync(
        AuthorizedDatabase granted,
        ValueTask<AccessDenied?> pendingPrepare) =>
        Prepared(granted, await pendingPrepare);

    private static DatabaseAccessOutcome Prepared(AuthorizedDatabase granted, AccessDenied? blocked) =>
        blocked is { } denied ? denied : granted;

    private static bool RequiresActivation(HttpContext context)
    {
        var method = context.Request.Method;
        if (HttpMethods.IsGet(method) || HttpMethods.IsHead(method))
        {
            return false;
        }

        var rule = ProjectAccessPolicy.For(context);
        return (rule.KeyScope & ApiKeyScopes.DbWrite) == ApiKeyScopes.DbWrite
            || ((rule.KeyScope & ApiKeyScopes.DbAdmin) == ApiKeyScopes.DbAdmin
                && rule.Route.StartsWith("/databases/{database}/collections", StringComparison.Ordinal));
    }

    public ValueTask<DatabaseReadAccessOutcome> AuthorizeDocumentReadAsync(HttpContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var (projectId, databaseName) = ResolveRouteIds(context);

        if (edgeReadToken.IsConfigured
            && context.Request.Headers.TryGetValue(ReadCacheHeaders.EdgeAuthHeader, out var edgeAuthValues)
            && edgeAuthValues.Count > 0)
        {
            if (edgeAuthValues.Count != 1)
            {
                return ValueTask.FromResult<DatabaseReadAccessOutcome>(
                    DenyNoStore(context, StatusCodes.Status401Unauthorized, "malformed_edge_auth", "Edge auth header is malformed."));
            }

            return edgeReadToken.VerifyEdgeAuth(edgeAuthValues[0], projectId, EdgeReadToken.RawRequestPath(context)) switch
            {
                EdgeAuthInvalid invalid => ValueTask.FromResult<DatabaseReadAccessOutcome>(
                    DenyNoStore(context, StatusCodes.Status401Unauthorized, invalid.Code, invalid.Reason)),
                EdgeAuthVerified verified => ResolveEdgeReadDatabaseAsync(context, verified.ProjectId, databaseName, claims: null, cancellationToken),
            };
        }

        if (RequestAuth.TryExtractBearerTokenWithPrefix(context, EdgeTokenPrefix, out var bearer))
        {
            var expectedProjectId = string.IsNullOrEmpty(projectId) ? null : projectId;
            return edgeReadToken.VerifyRead(context, bearer, expectedProjectId) switch
            {
                EdgeReadTokenClaims claims => ResolveEdgeReadDatabaseAsync(context, claims.ProjectId, databaseName, claims, cancellationToken),
                EdgeReadTokenInvalid invalid => ValueTask.FromResult<DatabaseReadAccessOutcome>(DenyNoStore(
                    context,
                    invalid.Code is "project_mismatch" or "insufficient_scope"
                        ? StatusCodes.Status403Forbidden
                        : StatusCodes.Status401Unauthorized,
                    invalid.Code,
                    invalid.Reason)),
            };
        }

        var accessTask = AuthorizeAsync(context, projectId, databaseName, cancellationToken);
        if (accessTask.IsCompletedSuccessfully)
        {
            return CompleteAuthorizeDocumentReadAsync(context, accessTask.Result, cancellationToken);
        }

        return AuthorizeDocumentReadSlowAsync(context, accessTask, cancellationToken);
    }

    private async ValueTask<DatabaseReadAccessOutcome> AuthorizeDocumentReadSlowAsync(
        HttpContext context,
        ValueTask<DatabaseAccessOutcome> pendingAccess,
        CancellationToken cancellationToken) =>
        await CompleteAuthorizeDocumentReadAsync(context, await pendingAccess, cancellationToken);

    private ValueTask<DatabaseReadAccessOutcome> CompleteAuthorizeDocumentReadAsync(
        HttpContext context,
        DatabaseAccessOutcome access,
        CancellationToken cancellationToken) =>
        access switch
        {
            AccessDenied denied => ValueTask.FromResult<DatabaseReadAccessOutcome>(DenyNoStore(context, denied)),
            AuthorizedDatabase db => CompleteCredentialReadAsync(context, db, cancellationToken),
        };

    private ValueTask<DatabaseReadAccessOutcome> CompleteCredentialReadAsync(
        HttpContext context,
        AuthorizedDatabase db,
        CancellationToken cancellationToken)
    {
        ReadCacheHeaders.ApplyNoStore(context.Response);
        if (!edgeReadToken.IsConfigured || PlatformIdentity.IsPlatformProject(db.Project.Id) || db.Database.Tenant is not null)
        {
            return ValueTask.FromResult<DatabaseReadAccessOutcome>(new AuthorizedDocumentRead(db.Project, db.Database, db.EngineKey, EdgeCacheable: false));
        }

        var callerIdTask = CredentialAttribution.ResolveAsync(auth, context, cancellationToken);
        if (callerIdTask.IsCompletedSuccessfully)
        {
            AttachCachedReadToken(context, db.Project.Id, callerIdTask.Result);
            return ValueTask.FromResult<DatabaseReadAccessOutcome>(new AuthorizedDocumentRead(db.Project, db.Database, db.EngineKey, EdgeCacheable: false));
        }

        return CompleteCredentialReadSlowAsync(context, db, callerIdTask);
    }

    private async ValueTask<DatabaseReadAccessOutcome> CompleteCredentialReadSlowAsync(
        HttpContext context,
        AuthorizedDatabase db,
        ValueTask<string?> pendingCallerId)
    {
        AttachCachedReadToken(context, db.Project.Id, await pendingCallerId);
        return new AuthorizedDocumentRead(db.Project, db.Database, db.EngineKey, EdgeCacheable: false);
    }

    private void AttachCachedReadToken(HttpContext context, string projectId, string? callerId)
    {
        if (callerId is not { Length: > 0 })
        {
            return;
        }

        if (GetOrIssueReadToken(projectId, callerId) is { } token)
        {
            context.Response.Headers[ReadCacheHeaders.ReadTokenHeader] = token;
        }
    }

    private string? GetOrIssueReadToken(string projectId, string callerId)
    {
        var now = edgeReadToken.TimeProvider.GetUtcNow();
        var key = (projectId, callerId);
        if (_readTokens.TryGetValue(key, out var cached) && cached.RefreshAt > now)
        {
            return cached.Token;
        }

        return edgeReadToken.Issue(projectId, callerId) switch
        {
            IssuedEdgeReadToken issued => CacheIssuedReadToken(key, now, issued),
            EdgeReadTokenDisabled => null,
        };
    }

    private string CacheIssuedReadToken((string ProjectId, string CallerId) key, DateTimeOffset now, IssuedEdgeReadToken issued)
    {
        var refreshAt = now + TimeSpan.FromTicks(Math.Max(0L, (issued.ExpiresAt - now).Ticks / 2));
        StoreReadToken(key, new CachedReadToken(issued.Token, refreshAt), now);
        return issued.Token;
    }

    private void StoreReadToken((string ProjectId, string CallerId) key, CachedReadToken entry, DateTimeOffset now)
    {
        if (_readTokens.TryAdd(key, entry))
        {
            if (Interlocked.Increment(ref _readTokenCount) > MaxCachedReadTokens)
            {
                SweepReadTokens(key, entry, now);
            }

            return;
        }

        _readTokens[key] = entry;
    }

    private void SweepReadTokens((string ProjectId, string CallerId) keepKey, CachedReadToken keepEntry, DateTimeOffset now)
    {
        if (!_readTokenSweepGate.TryEnter())
        {
            return;
        }

        try
        {
            foreach (var pair in _readTokens)
            {
                if (pair.Value.RefreshAt <= now)
                {
                    _readTokens.TryRemove(pair.Key, out _);
                }
            }

            var currentCount = _readTokens.Count;
            if (currentCount > MaxCachedReadTokens)
            {
                var targetEvict = Math.Max(currentCount - MaxCachedReadTokens, MaxCachedReadTokens / 4);
                var evicted = 0;
                foreach (var pair in _readTokens)
                {
                    if (evicted >= targetEvict)
                    {
                        break;
                    }

                    if (!OrdinalPairComparer.Instance.Equals(pair.Key, keepKey)
                        && _readTokens.TryRemove(pair.Key, out _))
                    {
                        evicted++;
                    }
                }
            }

            _readTokens[keepKey] = keepEntry;
            Volatile.Write(ref _readTokenCount, _readTokens.Count);
        }
        finally
        {
            _readTokenSweepGate.Exit();
        }
    }

    private async ValueTask<DatabaseReadAccessOutcome> ResolveEdgeReadDatabaseAsync(
        HttpContext context,
        string projectId,
        string databaseName,
        EdgeReadTokenClaims? claims,
        CancellationToken cancellationToken)
    {
        if (PlatformIdentity.IsPlatformProject(projectId))
        {
            return DenyNoStore(
                context,
                StatusCodes.Status403Forbidden,
                "platform_owner_only",
                "Only the signed-in platform owner can access this internal database.");
        }

        var projectLookup = await systemStore.GetProjectAsync(projectId, cancellationToken);
        return projectLookup switch
        {
            ProjectInfo project => await ResolveEdgeReadDatabaseForProjectAsync(context, project, databaseName, claims, cancellationToken),
            SystemNotFound nf => DenyNoStore(context, StatusCodes.Status404NotFound, "project_not_found", nf.Message),
            SystemStorageError s => DenyNoStore(context, StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private async ValueTask<DatabaseReadAccessOutcome> ResolveEdgeReadDatabaseForProjectAsync(
        HttpContext context,
        ProjectInfo project,
        string databaseName,
        EdgeReadTokenClaims? claims,
        CancellationToken cancellationToken)
    {
        if (UserPools.PoolNames.IsPoolDatabase(databaseName))
        {
            return DenyNoStore(context, RequestAuth.TenantDatabaseHidden(databaseName));
        }

        if (claims is not null && !await IsReadTokenCallerActiveAsync(project, claims, cancellationToken))
        {
            return DenyNoStore(
                context,
                StatusCodes.Status401Unauthorized,
                "token_revoked",
                "The credential that issued this read token is no longer active.");
        }

        var quota = await OperationAllowance.ReserveSingleAsync(context, project.Id,
            await billing.CheckMonthlyRequestQuotaAsync(project.OwnerId, project.Id, cancellationToken));
        if (PlanQuotaHttp.QuotaDenial(billing.MarkAssignedPlan(project.OwnerId, project.Id, quota), project.Id, logger) is { } denied)
        {
            return DenyNoStore(context, denied);
        }

        if (TryGetStashedDatabase(context, project.Id, databaseName, out var stashed))
        {
            return StampEdgeRead(context, project, stashed);
        }

        var lookup = await systemStore.GetDatabaseByNameAsync(project.Id, databaseName, cancellationToken);
        return lookup switch
        {
            DatabaseInfo db => StampEdgeRead(context, project, db),
            SystemNotFound nf => DenyNoStore(context, StatusCodes.Status404NotFound, "database_not_found", nf.Message),
            SystemStorageError s => DenyNoStore(context, StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private ValueTask<bool> IsReadTokenCallerActiveAsync(
        ProjectInfo project,
        EdgeReadTokenClaims claims,
        CancellationToken cancellationToken)
    {
        if (claims.CallerId.StartsWith(CredentialAttribution.ApiKeyPrefix, StringComparison.Ordinal))
        {
            var keyId = claims.CallerId[CredentialAttribution.ApiKeyPrefix.Length..];
            return systemStore.IsApiKeyActiveForReadAsync(project.Id, keyId, claims.ExpiresAt, cancellationToken);
        }

        return auth.CanUserReadProjectAsync(project, claims.CallerId, cancellationToken);
    }

    private static DatabaseReadAccessOutcome StampEdgeRead(HttpContext context, ProjectInfo project, DatabaseInfo db)
    {
        if (!DatabaseReadiness.IsReady(db))
        {
            return DenyNoStore(context, 409, DatabaseReadiness.Code, DatabaseReadiness.Message);
        }
        if (db.Tenant is not null)
        {
            return DenyNoStore(context, RequestAuth.TenantDatabaseHidden(db.Name));
        }

        RequestAuth.MarkAuthorizedProject(context, project.Id);
        RequestAuth.MarkAuthorizedDatabase(context, db.Name);
        var hasExplicitProject = context.Features.Get<ParsedDatabaseRouteFeature>() is { } parsed
            ? parsed.HasProjectId
            : RouteValue(context, "projectId") is { Length: > 0 };
        var edgeCacheable = !HasBookmarkHeader(context.Request) && hasExplicitProject;
        if (!edgeCacheable)
        {
            ReadCacheHeaders.ApplyNoStore(context.Response);
        }

        return new AuthorizedDocumentRead(project, db, ResolveEngineKey(context, project.Id, db.Name), edgeCacheable);
    }

    private static bool HasBookmarkHeader(HttpRequest request) =>
        request.Headers.TryGetValue(ReadCacheHeaders.BookmarkHeader, out var values)
        && values.Count > 0
        && !string.IsNullOrWhiteSpace(values.ToString());

    private static AccessDenied DenyNoStore(HttpContext context, int statusCode, string code, string message) =>
        DenyNoStore(context, new AccessDenied(statusCode, new ApiError(code, message)));

    private static AccessDenied DenyNoStore(HttpContext context, AccessDenied denied)
    {
        ReadCacheHeaders.ApplyNoStore(context.Response);
        return denied;
    }

    private static AuthorizedDatabase Stamp(HttpContext context, AuthorizedDatabase granted)
    {
        if (!context.Response.HasStarted && granted.Database.Tenant is not null)
        {
            ReadCacheHeaders.ApplyNoStore(context.Response);
        }

        RequestAuth.MarkAuthorizedDatabase(context, granted.Database.Name);
        return granted;
    }

    public static string RouteValue(HttpContext context, string key) =>
        context.Request.RouteValues.TryGetValue(key, out var val) && val?.ToString() is { } text ? text : string.Empty;

    private static (string ProjectId, string DatabaseName) ResolveRouteIds(HttpContext context)
    {
        if (context.Features.Get<ParsedDatabaseRouteFeature>() is { HasDatabase: true } parsed)
        {
            return (parsed.GetProjectId(context.Request) ?? string.Empty, parsed.GetDatabaseName(context.Request)!);
        }

        return (RouteValue(context, "projectId"), RouteValue(context, "database"));
    }

    private static string ResolveEngineKey(HttpContext context, string projectId, string databaseName) =>
        context.Features.Get<ParsedDatabaseRouteFeature>() is { } parsed
        && parsed.TryGetCachedEngineKey(projectId, databaseName, out var cached)
            ? cached
            : SystemStore.ResolveEngineKey(projectId, databaseName);

    private ValueTask<DatabaseAccessOutcome> ResolveDatabaseAsync(
        HttpContext context,
        ProjectInfo project,
        string databaseName,
        CancellationToken cancellationToken)
    {
        if (UserPools.PoolNames.IsPoolDatabase(databaseName))
        {
            return ValueTask.FromResult<DatabaseAccessOutcome>(RequestAuth.TenantDatabaseHidden(databaseName));
        }

        if (!PlatformIdentity.IsProtectedDatabase(project.Id, databaseName))
        {
            if (TryGetStashedDatabase(context, project.Id, databaseName, out var stashed))
            {
                return stashed.Tenant is null
                    ? GrantOrdinaryAsync(context, new AuthorizedDatabase(project, stashed, ResolveEngineKey(context, project.Id, stashed.Name)), cancellationToken)
                    : AuthorizeTenantAsync(context, project, stashed, cancellationToken);
            }

            var lookupTask = systemStore.GetDatabaseByNameAsync(project.Id, databaseName, cancellationToken);
            if (lookupTask.IsCompletedSuccessfully)
            {
                return MapDatabaseLookupAsync(context, project, lookupTask.Result, cancellationToken);
            }

            return FinishDatabaseLookupAsync(context, project, lookupTask, cancellationToken);
        }

        return ResolveDatabaseSlowAsync(context, project, databaseName, cancellationToken);
    }

    private async ValueTask<DatabaseAccessOutcome> FinishDatabaseLookupAsync(
        HttpContext context,
        ProjectInfo project,
        ValueTask<DatabaseLookupOutcome> pending,
        CancellationToken cancellationToken) =>
        await MapDatabaseLookupAsync(context, project, await pending, cancellationToken);

    private ValueTask<DatabaseAccessOutcome> MapDatabaseLookupAsync(
        HttpContext context,
        ProjectInfo project,
        DatabaseLookupOutcome lookup,
        CancellationToken cancellationToken) =>
        lookup switch
        {
            DatabaseInfo db when db.Tenant is not null => AuthorizeTenantAsync(context, project, db, cancellationToken),
            DatabaseInfo db => GrantOrdinaryAsync(context, new AuthorizedDatabase(project, db, ResolveEngineKey(context, project.Id, db.Name)), cancellationToken),
            SystemNotFound nf => ValueTask.FromResult<DatabaseAccessOutcome>(
                new AccessDenied(StatusCodes.Status404NotFound, new ApiError("database_not_found", nf.Message))),
            SystemStorageError s => ValueTask.FromResult<DatabaseAccessOutcome>(
                new AccessDenied(StatusCodes.Status500InternalServerError, new ApiError("storage_error", s.Message))),
        };

    private async ValueTask<DatabaseAccessOutcome> ResolveDatabaseSlowAsync(
        HttpContext context,
        ProjectInfo project,
        string databaseName,
        CancellationToken cancellationToken)
    {
        if (PlatformIdentity.IsProtectedDatabase(project.Id, databaseName))
        {
            var caller = await auth.ResolveCallerAsync(context, cancellationToken);
            if (caller is not AuthenticatedUser user || !string.Equals(user.UserId, project.OwnerId, StringComparison.Ordinal))
            {
                return new AccessDenied(
                    StatusCodes.Status403Forbidden,
                    new ApiError("platform_owner_only", "Only the signed-in platform owner can access this internal database."));
            }
        }

        var lookup = await systemStore.GetDatabaseByNameAsync(project.Id, databaseName, cancellationToken);
        return lookup switch
        {
            DatabaseInfo { Tenant: null } db => await GrantOrdinaryAsync(context, new AuthorizedDatabase(project, db, ResolveEngineKey(context, project.Id, db.Name)), cancellationToken),
            DatabaseInfo db => await AuthorizeTenantAsync(context, project, db, cancellationToken),
            SystemNotFound nf => new AccessDenied(StatusCodes.Status404NotFound, new ApiError("database_not_found", nf.Message)),
            SystemStorageError s => new AccessDenied(StatusCodes.Status500InternalServerError, new ApiError("storage_error", s.Message)),
        };
    }

    private ValueTask<DatabaseAccessOutcome> GrantOrdinaryAsync(HttpContext context, AuthorizedDatabase granted, CancellationToken cancellationToken)
    {
        var denial = auth.ProjectDatabaseDenialAsync(context, granted.Database.Name, cancellationToken);
        if (denial.IsCompletedSuccessfully)
        {
            return ValueTask.FromResult<DatabaseAccessOutcome>(denial.Result is { } refused ? refused : granted);
        }

        return GrantOrdinarySlowAsync(granted, denial);
    }

    private static async ValueTask<DatabaseAccessOutcome> GrantOrdinarySlowAsync(AuthorizedDatabase granted, ValueTask<AccessDenied?> pending) =>
        await pending is { } refused ? refused : granted;

    private async ValueTask<DatabaseAccessOutcome> AuthorizeTenantAsync(
        HttpContext context,
        ProjectInfo project,
        DatabaseInfo database,
        CancellationToken cancellationToken)
    {
        var tenant = await auth.AuthorizeTenantDatabaseAsync(context, project, database, cancellationToken);
        return tenant switch
        {
            TenantAccessGranted granted => new AuthorizedDatabase(project, granted.Database, SystemStore.ResolveEngineKey(project.Id, granted.Database.Name)),
            AccessDenied denied => denied,
        };
    }
}
