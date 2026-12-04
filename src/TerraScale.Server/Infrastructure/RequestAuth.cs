using TerraScale.Engine;

namespace TerraScale.Server.Infrastructure;

public readonly record struct AuthorizedProjectAccess(ProjectInfo Project);

public readonly record struct AccessDenied(int StatusCode, ApiError Error);

public readonly union ProjectAccessOutcome(AuthorizedProjectAccess, AccessDenied);

public sealed class RequestAuth(SystemStore systemStore)
{
    public const string SessionCookieName = "ts_session";

    public const string AnalyticsProjectItem = "ts.analytics.project";

    public const string AnalyticsDatabaseItem = "ts.analytics.database";

    public async ValueTask<CallerIdentity> ResolveCallerAsync(HttpContext context, CancellationToken cancellationToken)
    {
        var token = ExtractToken(context);
        if (token is null)
        {
            return new UnauthorizedCaller("Missing authentication credentials.");
        }
        return await systemStore.AuthenticateBearerAsync(token, cancellationToken);
    }

    public async ValueTask<ProjectAccessOutcome> AuthorizeProjectAsync(
        HttpContext context,
        string projectId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var caller = await ResolveCallerAsync(context, cancellationToken);
        ProjectAccessOutcome access = caller switch
        {
            UnauthorizedCaller u => new AccessDenied(StatusCodes.Status401Unauthorized, new ApiError("unauthorized", u.Reason)),
            AuthenticatedApiKey key when key.ProjectId != projectId =>
                new AccessDenied(StatusCodes.Status403Forbidden, new ApiError("forbidden", "API key does not have access to this project.")),
            AuthenticatedApiKey key when MissingScope(context, key) is { } missing =>
                new AccessDenied(
                    StatusCodes.Status403Forbidden,
                    new ApiError("insufficient_scope", $"This API key lacks the '{ApiKeyScopePolicy.Describe(missing)}' scope required for this operation.")),
            AuthenticatedApiKey => await LookupProjectForAccessAsync(projectId, ownerId: null, cancellationToken),
            AuthenticatedUser user => await LookupProjectForAccessAsync(projectId, user.UserId, cancellationToken),
        };
        return access switch
        {
            AuthorizedProjectAccess granted => Stamp(context, granted),
            AccessDenied denied => denied,
        };
    }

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

    private async ValueTask<ProjectAccessOutcome> LookupProjectForAccessAsync(
        string projectId,
        string? ownerId,
        CancellationToken cancellationToken)
    {
        var lookup = await systemStore.GetProjectAsync(projectId, cancellationToken);
        return lookup switch
        {
            ProjectInfo project when ownerId is null || project.OwnerId == ownerId => new AuthorizedProjectAccess(project),
            ProjectInfo => new AccessDenied(StatusCodes.Status403Forbidden, new ApiError("forbidden", "You do not own this project.")),
            SystemNotFound nf => new AccessDenied(StatusCodes.Status404NotFound, new ApiError("project_not_found", nf.Message)),
            SystemStorageError s => new AccessDenied(StatusCodes.Status500InternalServerError, new ApiError("storage_error", s.Message)),
        };
    }
}
