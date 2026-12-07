using TerraScale.Engine;
using TerraScale.Server.Features.Projects.Members;

namespace TerraScale.Server.Infrastructure;

public readonly record struct AuthorizedProjectAccess(ProjectInfo Project);

public readonly record struct AccessDenied(int StatusCode, ApiError Error);

public readonly union ProjectAccessOutcome(AuthorizedProjectAccess, AccessDenied);

public readonly record struct ProjectRoleGranted(AuthenticatedUser User, ProjectInfo Project, ProjectRole Role);

public readonly union ProjectRoleOutcome(ProjectRoleGranted, AccessDenied);

public sealed partial class RequestAuth(SystemStore systemStore, ProjectTeamStore team, AuthCache authCache)
{
    public const string SessionCookieName = "ts_session";

    public const string AnalyticsProjectItem = "ts.analytics.project";

    public const string AnalyticsDatabaseItem = "ts.analytics.database";

    private const string CallerItem = "ts.auth.caller";

    public async ValueTask<CallerIdentity> ResolveCallerAsync(HttpContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Items.TryGetValue(CallerItem, out var cached) && cached is CachedCaller hit)
        {
            return hit.Identity;
        }

        var token = ExtractToken(context);
        CallerIdentity caller = token is null
            ? new UnauthorizedCaller("Missing authentication credentials.")
            : await systemStore.AuthenticateBearerAsync(token, cancellationToken);
        context.Items[CallerItem] = new CachedCaller(caller);
        return caller;
    }

    public static void InvalidateCallerCache(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Items.Remove(CallerItem);
        context.Items.Remove(AccessItem);
    }

    public async ValueTask<ProjectAccessOutcome> AuthorizeProjectAsync(
        HttpContext context,
        string projectId,
        CancellationToken cancellationToken)
    {
        var access = await DecideProjectAccessAsync(context, projectId, cancellationToken);
        return access switch
        {
            AuthorizedProjectAccess granted => Stamp(context, granted),
            AccessDenied denied => denied,
        };
    }

    private async ValueTask<ProjectAccessOutcome> EvaluateProjectAccessAsync(
        HttpContext context,
        string projectId,
        CancellationToken cancellationToken)
    {
        var caller = await ResolveCallerAsync(context, cancellationToken);
        if (string.IsNullOrEmpty(projectId))
        {
            return await AuthorizeInferredProjectAsync(context, caller, cancellationToken);
        }

        return caller switch
        {
            UnauthorizedCaller u => new AccessDenied(StatusCodes.Status401Unauthorized, new ApiError("unauthorized", u.Reason)),
            AuthenticatedApiKey key when key.ProjectId != projectId =>
                new AccessDenied(StatusCodes.Status403Forbidden, new ApiError("forbidden", "API key does not have access to this project.")),
            AuthenticatedApiKey key when MissingScope(context, key) is { } missing =>
                new AccessDenied(
                    StatusCodes.Status403Forbidden,
                    new ApiError("insufficient_scope", $"This API key lacks the '{ApiKeyScopePolicy.Describe(missing)}' scope required for this operation.")),
            AuthenticatedApiKey => await LookupProjectForKeyAsync(projectId, cancellationToken),
            AuthenticatedUser user => await LookupProjectForUserAsync(projectId, user.UserId, ProjectRoles.RequiredFor(context.Request), cancellationToken),
        };
    }

    private async ValueTask<ProjectAccessOutcome> AuthorizeInferredProjectAsync(
        HttpContext context,
        CallerIdentity caller,
        CancellationToken cancellationToken) =>
        caller switch
        {
            UnauthorizedCaller u => new AccessDenied(StatusCodes.Status401Unauthorized, new ApiError("unauthorized", u.Reason)),
            AuthenticatedUser => new AccessDenied(
                StatusCodes.Status403Forbidden,
                new ApiError(
                    "api_key_required",
                    "Routes without /projects/{projectId} require an API key scoped to one project. Use /projects/{projectId}/... with a user session.")),
            AuthenticatedApiKey key when MissingScope(context, key) is { } missing =>
                new AccessDenied(
                    StatusCodes.Status403Forbidden,
                    new ApiError("insufficient_scope", $"This API key lacks the '{ApiKeyScopePolicy.Describe(missing)}' scope required for this operation.")),
            AuthenticatedApiKey key => await LookupProjectForKeyAsync(key.ProjectId, cancellationToken),
        };

    public static ApiKeyScopes? MissingScope(HttpContext context, AuthenticatedApiKey key)
    {
        ArgumentNullException.ThrowIfNull(context);
        var required = ApiKeyScopePolicy.Required(context.Request);
        return (key.Scopes & required) == required ? null : required;
    }

    public static void MarkAuthorizedProject(HttpContext context, string projectId)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Items[AnalyticsProjectItem] = projectId;
    }

    public static void MarkAuthorizedDatabase(HttpContext context, string database)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Items[AnalyticsDatabaseItem] = database;
    }

    private static AuthorizedProjectAccess Stamp(HttpContext context, AuthorizedProjectAccess granted)
    {
        MarkAuthorizedProject(context, granted.Project.Id);
        return granted;
    }

    public static string? ExtractToken(HttpContext context)
    {
        var header = context.Request.Headers.Authorization.ToString();
        if (header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var token = header["Bearer ".Length..].Trim();
            if (token.Length > 0)
            {
                return token;
            }
        }
        if (context.Request.Cookies.TryGetValue(SessionCookieName, out var cookie) && cookie.Length > 0)
        {
            return cookie;
        }
        return null;
    }

    public static IResult ErrorResult(int statusCode, string code, string message) =>
        new ApiErrorResult(statusCode, code, message);

    public static IResult StorageErrorResult(string detail) =>
        new ApiErrorResult(StatusCodes.Status500InternalServerError, "storage_error", detail);

    public static IResult MapEngineError(CollectionNotFound nf) =>
        ErrorResult(StatusCodes.Status404NotFound, "collection_not_found", $"Collection '{nf.Name}' not found.");

    public static IResult MapEngineError(DocumentNotFound nf) =>
        ErrorResult(StatusCodes.Status404NotFound, "document_not_found", $"Document '{nf.Id}' not found in '{nf.Collection}'.");

    public static IResult MapEngineError(CollectionAlreadyExists exists) =>
        ErrorResult(StatusCodes.Status409Conflict, "collection_exists", $"Collection '{exists.Name}' already exists.");

    public static IResult MapEngineError(EngineValidationFailure v) =>
        ErrorResult(StatusCodes.Status400BadRequest, "validation_error", v.Message);

    public static IResult MapEngineError(UniqueConstraintFailure u) =>
        ErrorResult(StatusCodes.Status409Conflict, "unique_violation", u.Detail);

    public static IResult MapEngineError(ForeignKeyFailure fk) =>
        ErrorResult(StatusCodes.Status409Conflict, "foreign_key_violation", fk.Detail);

    public static IResult MapEngineError(StorageFailure s) =>
        StorageErrorResult(s.Detail);

    private sealed record CachedCaller(CallerIdentity Identity);

    private async ValueTask<ProjectAccessOutcome> LookupProjectForKeyAsync(
        string projectId,
        CancellationToken cancellationToken)
    {
        var lookup = await systemStore.GetProjectAsync(projectId, cancellationToken);
        return lookup switch
        {
            ProjectInfo project => new AuthorizedProjectAccess(project),
            SystemNotFound nf => new AccessDenied(StatusCodes.Status404NotFound, new ApiError("project_not_found", nf.Message)),
            SystemStorageError s => new AccessDenied(StatusCodes.Status500InternalServerError, new ApiError("storage_error", s.Message)),
        };
    }
}
