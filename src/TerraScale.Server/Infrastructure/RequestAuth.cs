using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Http.Features;
using TerraScale.Engine;
using TerraScale.Server.Features.Files;
using TerraScale.Server.Features.Projects.Members;
using TerraScale.Server.Features.Projects.Transfers;

namespace TerraScale.Server.Infrastructure;

public readonly record struct AuthorizedProjectAccess(ProjectInfo Project);

public readonly record struct AccessDenied(int StatusCode, ApiError Error);

public readonly union ProjectAccessOutcome(AuthorizedProjectAccess, AccessDenied);

public readonly record struct ProjectRoleGranted(AuthenticatedUser User, ProjectInfo Project, ProjectRole Role);

public readonly union ProjectRoleOutcome(ProjectRoleGranted, AccessDenied);

public sealed partial class RequestAuth(SystemStore systemStore, ProjectTeamStore team, AuthCache authCache, OwnershipFence fence, FileLinks links)
{
    public const string SessionCookieName = "ts_session";

    public const string AnalyticsProjectItem = "ts.analytics.project";

    public const string AnalyticsDatabaseItem = "ts.analytics.database";

    private const string CallerItem = "ts.auth.caller";

    internal AuthCache AuthCache => authCache;

    internal OwnershipFence Fence => fence;

    public ValueTask<CallerIdentity> ResolveCallerAsync(HttpContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var route = context.Features.Get<ParsedDatabaseRouteFeature>();
        if (route is not null)
        {
            if (route.TryGetCaller(out var routeCaller))
            {
                return ValueTask.FromResult(routeCaller);
            }
        }
        else if (context.Items.TryGetValue(CallerItem, out var cached) && cached is CachedCaller hit)
        {
            return ValueTask.FromResult(hit.Identity);
        }

        ValueTask<CallerIdentity> authTask;
        if (TryExtractBearerTokenSpan(context, out var bearerSpan))
        {
            authTask = bearerSpan.StartsWith("ts_gh_", StringComparison.Ordinal)
                ? context.RequestServices.GetRequiredService<Features.Hosting.GitHub.GitHubTrustStore>().AuthenticateAsync(context, bearerSpan.ToString(), cancellationToken)
                : systemStore.AuthenticateBearerSpanAsync(bearerSpan, cancellationToken);
        }
        else if (FileLinks.TryRead(context, out var link))
        {
            authTask = links.Verify(context, link) switch
            {
                FileLinkClaims claims => systemStore.AuthenticateFileLinkAsync(claims, cancellationToken),
                FileLinkRefused refused => ValueTask.FromResult<CallerIdentity>(new UnauthorizedCaller(refused.Reason) { Code = refused.Code }),
            };
        }
        else if (context.Request.Cookies.TryGetValue(SessionCookieName, out var cookie) && cookie.Length > 0)
        {
            authTask = systemStore.AuthenticateBearerAsync(cookie, cancellationToken);
        }
        else
        {
            CallerIdentity missing = new UnauthorizedCaller("Missing authentication credentials.");
            StoreCaller(context, route, missing);
            return ValueTask.FromResult(missing);
        }

        if (authTask.IsCompletedSuccessfully)
        {
            var caller = authTask.Result;
            StoreCaller(context, route, caller);
            return ValueTask.FromResult(caller);
        }

        return FinishResolveCallerAsync(context, route, authTask);
    }

    private static async ValueTask<CallerIdentity> FinishResolveCallerAsync(
        HttpContext context,
        ParsedDatabaseRouteFeature? route,
        ValueTask<CallerIdentity> pending)
    {
        var caller = await pending;
        StoreCaller(context, route, caller);
        return caller;
    }

    private static void StoreCaller(HttpContext context, ParsedDatabaseRouteFeature? route, CallerIdentity caller)
    {
        if (route is not null)
        {
            route.SetCaller(caller);
            return;
        }

        context.Items[CallerItem] = new CachedCaller(caller);
    }

    public static void InvalidateCallerCache(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Features.Get<ParsedDatabaseRouteFeature>()?.ClearAuthCache();
        if (context.Features.Get<IItemsFeature>()?.Items is { } items)
        {
            items.Remove(CallerItem);
            items.Remove(AccessItem);
        }
    }

    public void ForgetUnknownCaller(HttpContext context)
    {
        InvalidateCallerCache(context);
        if (ExtractToken(context) is { } token)
        {
            systemStore.ForgetUnknownCredential(token);
        }
    }

    public ValueTask<ProjectAccessOutcome> AuthorizeProjectAsync(
        HttpContext context,
        string projectId,
        CancellationToken cancellationToken)
    {
        var accessTask = DecideProjectAccessAsync(context, projectId, cancellationToken);
        if (accessTask.IsCompletedSuccessfully)
        {
            return ValueTask.FromResult(FinishAuthorizeProject(context, accessTask.Result));
        }

        return FinishAuthorizeProjectSlowAsync(context, accessTask);
    }

    private static async ValueTask<ProjectAccessOutcome> FinishAuthorizeProjectSlowAsync(
        HttpContext context,
        ValueTask<ProjectAccessOutcome> pending) =>
        FinishAuthorizeProject(context, await pending);

    private static ProjectAccessOutcome FinishAuthorizeProject(HttpContext context, ProjectAccessOutcome access) =>
        access switch
        {
            AuthorizedProjectAccess granted => Stamp(context, granted),
            AccessDenied denied => denied,
        };

    private ValueTask<ProjectAccessOutcome> EvaluateProjectAccessAsync(
        HttpContext context,
        string projectId,
        CancellationToken cancellationToken)
    {
        var callerTask = ResolveCallerAsync(context, cancellationToken);
        if (callerTask.IsCompletedSuccessfully)
        {
            return EvaluateProjectAccessForCallerAsync(context, projectId, callerTask.Result, cancellationToken);
        }

        return EvaluateProjectAccessSlowAsync(context, projectId, callerTask, cancellationToken);
    }

    private async ValueTask<ProjectAccessOutcome> EvaluateProjectAccessSlowAsync(
        HttpContext context,
        string projectId,
        ValueTask<CallerIdentity> pendingCaller,
        CancellationToken cancellationToken) =>
        await EvaluateProjectAccessForCallerAsync(context, projectId, await pendingCaller, cancellationToken);

    private ValueTask<ProjectAccessOutcome> EvaluateProjectAccessForCallerAsync(
        HttpContext context,
        string projectId,
        CallerIdentity caller,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(projectId))
        {
            return AuthorizeInferredProjectAsync(context, caller, cancellationToken);
        }

        var rule = ProjectAccessPolicy.For(context);
        var requestId = context.TraceIdentifier;
        return caller switch
        {
            UnauthorizedCaller u => ValueTask.FromResult<ProjectAccessOutcome>(
                new AccessDenied(u.StatusCode, new ApiError(u.Code, u.Reason, requestId))),
            AuthenticatedApiKey key when key.ProjectId != projectId => ValueTask.FromResult<ProjectAccessOutcome>(
                new AccessDenied(StatusCodes.Status403Forbidden, new ApiError("forbidden", "API key does not have access to this project.", requestId))),
            AuthenticatedApiKey when rule.SessionOnly => ValueTask.FromResult<ProjectAccessOutcome>(SessionRequired(requestId)),
            AuthenticatedApiKey key when KeyRouteDenial(context, rule, key, requestId) is { } limited => ValueTask.FromResult<ProjectAccessOutcome>(limited),
            AuthenticatedApiKey key when MissingScope(rule, key) is { } missing => ValueTask.FromResult<ProjectAccessOutcome>(InsufficientScope(missing, requestId)),
            AuthenticatedApiKey when fence.Refuse(projectId, null, rule.MinimumRole, rule.KeyScope, context.Request.Method, requestId) is { } switching => ValueTask.FromResult<ProjectAccessOutcome>(switching),
            AuthenticatedApiKey => LookupProjectForKeyAsync(projectId, requestId, cancellationToken),
            AuthenticatedUser user when fence.Refuse(projectId, user.UserId, rule.MinimumRole, ApiKeyScopes.None, context.Request.Method, requestId) is { } switching => ValueTask.FromResult<ProjectAccessOutcome>(switching),
            AuthenticatedUser user => LookupProjectForUserAsync(projectId, user.UserId, rule.MinimumRole, requestId, cancellationToken),
        };
    }

    private ValueTask<ProjectAccessOutcome> AuthorizeInferredProjectAsync(
        HttpContext context,
        CallerIdentity caller,
        CancellationToken cancellationToken)
    {
        var rule = ProjectAccessPolicy.For(context);
        var requestId = context.TraceIdentifier;
        return caller switch
        {
            UnauthorizedCaller u => ValueTask.FromResult<ProjectAccessOutcome>(
                new AccessDenied(u.StatusCode, new ApiError(u.Code, u.Reason, requestId))),
            AuthenticatedUser => ValueTask.FromResult<ProjectAccessOutcome>(new AccessDenied(
                StatusCodes.Status403Forbidden,
                new ApiError(
                    "api_key_required",
                    "Routes without /projects/{projectId} require an API key scoped to one project. Use /projects/{projectId}/... with a user session.",
                    requestId))),
            AuthenticatedApiKey when rule.SessionOnly => ValueTask.FromResult<ProjectAccessOutcome>(SessionRequired(requestId)),
            AuthenticatedApiKey key when KeyRouteDenial(context, rule, key, requestId) is { } limited => ValueTask.FromResult<ProjectAccessOutcome>(limited),
            AuthenticatedApiKey key when MissingScope(rule, key) is { } missing => ValueTask.FromResult<ProjectAccessOutcome>(InsufficientScope(missing, requestId)),
            AuthenticatedApiKey key when fence.Refuse(key.ProjectId, null, rule.MinimumRole, rule.KeyScope, context.Request.Method, requestId) is { } switching => ValueTask.FromResult<ProjectAccessOutcome>(switching),
            AuthenticatedApiKey key => LookupProjectForKeyAsync(key.ProjectId, requestId, cancellationToken),
        };
    }

    private static ApiKeyScopes? MissingScope(ProjectAccessRule rule, AuthenticatedApiKey key) =>
        rule.Allows(key.Scopes) ? null : rule.KeyScope;

    private static AccessDenied InsufficientScope(ApiKeyScopes missing, string? requestId = null) =>
        new(
            StatusCodes.Status403Forbidden,
            new ApiError("insufficient_scope", $"This API key lacks the '{ApiKeyScopePolicy.Describe(missing)}' scope required for this operation.", requestId));

    private static AccessDenied SessionRequired(string? requestId = null) =>
        new(
            StatusCodes.Status403Forbidden,
            new ApiError("owner_session_required", "This operation requires a signed-in project member's user session; project API keys are not accepted.", requestId));

    public static void MarkAuthorizedProject(HttpContext context, string projectId)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Features.Get<ParsedDatabaseRouteFeature>() is { } route)
        {
            route.AuthorizedProjectId = projectId;
            return;
        }

        context.Items[AnalyticsProjectItem] = projectId;
    }

    public static void MarkAuthorizedDatabase(HttpContext context, string database)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Features.Get<ParsedDatabaseRouteFeature>() is { } route)
        {
            route.AuthorizedDatabase = database;
            return;
        }

        context.Items[AnalyticsDatabaseItem] = database;
    }

    internal static void ClearAuthorizedProject(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Features.Get<ParsedDatabaseRouteFeature>() is { } route)
        {
            route.AuthorizedProjectId = null;
        }

        context.Features.Get<IItemsFeature>()?.Items.Remove(AnalyticsProjectItem);
    }

    internal static string? GetAuthorizedProject(HttpContext context, ParsedDatabaseRouteFeature? route = null)
    {
        route ??= context.Features.Get<ParsedDatabaseRouteFeature>();
        if (route?.AuthorizedProjectId is { } projectId)
        {
            return projectId;
        }

        return context.Features.Get<IItemsFeature>()?.Items is { } items
            && items.TryGetValue(AnalyticsProjectItem, out var stamped)
            && stamped is string itemProject
                ? itemProject
                : null;
    }

    internal static string? GetAuthorizedDatabase(HttpContext context, ParsedDatabaseRouteFeature? route = null)
    {
        route ??= context.Features.Get<ParsedDatabaseRouteFeature>();
        if (route?.AuthorizedDatabase is { } database)
        {
            return database;
        }

        return context.Features.Get<IItemsFeature>()?.Items is { } items
            && items.TryGetValue(AnalyticsDatabaseItem, out var stamped)
            && stamped is string itemDatabase
                ? itemDatabase
                : null;
    }

    private static AuthorizedProjectAccess Stamp(HttpContext context, AuthorizedProjectAccess granted)
    {
        MarkAuthorizedProject(context, granted.Project.Id);
        return granted;
    }

    internal static bool TryExtractBearerTokenSpan(HttpContext context, out ReadOnlySpan<char> token)
    {
        var authValues = context.Request.Headers.Authorization;
        if (authValues.Count == 0)
        {
            token = default;
            return false;
        }

        var raw = authValues.Count == 1 ? authValues[0] : authValues.ToString();
        if (raw is not { Length: > 7 } || !raw.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            token = default;
            return false;
        }

        token = raw.AsSpan(7).Trim();
        return token.Length > 0;
    }

    public static string? ExtractBearerToken(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var authValues = context.Request.Headers.Authorization;
        if (authValues.Count == 0)
        {
            return null;
        }

        var raw = authValues.Count == 1 ? authValues[0] : authValues.ToString();
        if (raw is not { Length: > 7 } || !raw.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var token = raw.AsSpan(7).Trim();
        return token.Length > 0 ? token.ToString() : null;
    }

    public static bool TryExtractBearerTokenWithPrefix(HttpContext context, string prefix, [NotNullWhen(true)] out string? token)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrEmpty(prefix);
        var authValues = context.Request.Headers.Authorization;
        if (authValues.Count > 0)
        {
            var raw = authValues.Count == 1 ? authValues[0] : authValues.ToString();
            if (raw is { Length: > 7 } && raw.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                var span = raw.AsSpan(7).Trim();
                if (span.StartsWith(prefix, StringComparison.Ordinal))
                {
                    token = span.ToString();
                    return true;
                }
            }
        }

        token = null;
        return false;
    }

    public static string? ExtractToken(HttpContext context)
    {
        if (ExtractBearerToken(context) is { } bearer)
        {
            return bearer;
        }

        if (context.Request.Cookies.TryGetValue(SessionCookieName, out var cookie) && cookie.Length > 0)
        {
            return cookie;
        }

        return null;
    }

    public static IResult ErrorResult(int statusCode, string code, string message) =>
        new ApiErrorResult(statusCode, code, message);

    public static IResult UnknownRouteResult() =>
        ErrorResult(StatusCodes.Status404NotFound, "not_found", "The requested resource was not found.");

    public static IResult StorageErrorResult(string detail) =>
        new ApiErrorResult(StatusCodes.Status500InternalServerError, "storage_error", detail);

    public static IResult MapEngineError(CollectionNotFound nf) =>
        ErrorResult(StatusCodes.Status404NotFound, "collection_not_found", $"Collection '{nf.Name}' not found.");

    public static IResult MapEngineError(DocumentNotFound nf) =>
        ErrorResult(StatusCodes.Status404NotFound, "document_not_found", $"Document '{nf.Id}' not found in '{nf.Collection}'.");

    public static IResult MapEngineError(CollectionAlreadyExists exists) =>
        ErrorResult(StatusCodes.Status409Conflict, "collection_exists", $"Collection '{exists.Name}' already exists.");

    public static IResult MapEngineError(EngineValidationFailure v) => v.Kind switch
    {
        ExpressionOverflow => ErrorResult(StatusCodes.Status422UnprocessableEntity, "expression_overflow", v.Message),
        InvalidRequest or ResponseBudgetExceeded => ErrorResult(StatusCodes.Status400BadRequest, "validation_error", SanitizeValidationMessage(v.Message)),
    };

    public static IResult MapEngineError(UniqueConstraintFailure u) =>
        ErrorResult(StatusCodes.Status409Conflict, "unique_violation", "A document with this unique value already exists.");

    public static IResult MapEngineError(ForeignKeyFailure fk) =>
        ErrorResult(StatusCodes.Status409Conflict, "foreign_key_violation", SanitizeForeignKeyMessage(fk.Detail));

    public static IResult MapEngineError(StorageFailure s) =>
        DocumentEngine.AsExpressionOverflow(s) is { } overflow ? MapEngineError(overflow) : new StorageFailureResult(s);

    internal static string SanitizeValidationMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return "The request is invalid.";
        }

        if (message.Contains("NOT NULL constraint failed", StringComparison.OrdinalIgnoreCase))
        {
            return ExtractConstraintFieldName(message) is { } field
                ? $"Field '{field}' is required."
                : "A required field is missing or null.";
        }

        if (message.Contains("CHECK constraint failed", StringComparison.OrdinalIgnoreCase))
        {
            return "A field value violates a collection constraint.";
        }

        if (message.Contains("FOREIGN KEY constraint failed", StringComparison.OrdinalIgnoreCase))
        {
            return "A referenced document does not exist or is still referenced by another document.";
        }

        if (message.Contains("UNIQUE constraint failed", StringComparison.OrdinalIgnoreCase))
        {
            return "A document with this unique value already exists.";
        }

        if (ContainsInternalStorageDetail(message))
        {
            var dropIdx = message.IndexOf("cannot be dropped:", StringComparison.OrdinalIgnoreCase);
            if (dropIdx >= 0)
            {
                return $"{message[..dropIdx]}cannot be dropped because an index or constraint still depends on it.";
            }

            return "The request violated a schema or storage constraint.";
        }

        return message;
    }

    internal static string SanitizeForeignKeyMessage(string? detail)
    {
        if (string.IsNullOrWhiteSpace(detail)
            || detail.Contains("constraint failed", StringComparison.OrdinalIgnoreCase)
            || ContainsInternalStorageDetail(detail))
        {
            return "A referenced document does not exist or is still referenced by another document.";
        }

        return detail;
    }

    internal static string SanitizeStorageDetail(string? detail) =>
        string.IsNullOrWhiteSpace(detail) || ContainsInternalStorageDetail(detail)
            ? ApiErrorResult.InternalStorageMessage
            : detail;

    private static bool ContainsInternalStorageDetail(string message) =>
        message.Contains("sqlite", StringComparison.OrdinalIgnoreCase)
        || message.Contains("ts_c_", StringComparison.OrdinalIgnoreCase)
        || message.Contains("_ts_", StringComparison.OrdinalIgnoreCase);

    private static string? ExtractConstraintFieldName(string message)
    {
        var marker = message.IndexOf(".f_", StringComparison.Ordinal);
        if (marker < 0)
        {
            return null;
        }

        var start = marker + 3;
        var end = start;
        while (end < message.Length && (char.IsAsciiLetterOrDigit(message[end]) || message[end] == '_'))
        {
            end++;
        }

        return end > start ? message[start..end] : null;
    }

    private sealed record CachedCaller(CallerIdentity Identity);

    private ValueTask<ProjectAccessOutcome> LookupProjectForKeyAsync(
        string projectId,
        string? requestId,
        CancellationToken cancellationToken)
    {
        if (systemStore.TryGetCachedProject(projectId, out var project))
        {
            return ValueTask.FromResult<ProjectAccessOutcome>(new AuthorizedProjectAccess(project));
        }

        return LookupProjectForKeySlowAsync(projectId, requestId, cancellationToken);
    }

    private async ValueTask<ProjectAccessOutcome> LookupProjectForKeySlowAsync(
        string projectId,
        string? requestId,
        CancellationToken cancellationToken)
    {
        var lookup = await systemStore.GetProjectAsync(projectId, cancellationToken);
        return lookup switch
        {
            ProjectInfo project => new AuthorizedProjectAccess(project),
            SystemNotFound nf => new AccessDenied(StatusCodes.Status404NotFound, new ApiError("project_not_found", nf.Message, requestId)),
            SystemStorageError s => new AccessDenied(StatusCodes.Status500InternalServerError, new ApiError("storage_error", SanitizeStorageDetail(s.Message), requestId)),
        };
    }
}
