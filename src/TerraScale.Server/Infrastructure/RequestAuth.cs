using TerraScale.Engine;

namespace TerraScale.Server.Infrastructure;

public readonly record struct AuthorizedProjectAccess(ProjectInfo Project);

public readonly record struct AccessDenied(int StatusCode, ApiError Error);

public readonly union ProjectAccessOutcome(AuthorizedProjectAccess, AccessDenied);

public sealed class RequestAuth(SystemStore systemStore)
{
    public const string SessionCookieName = "ts_session";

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
        var caller = await ResolveCallerAsync(context, cancellationToken);
        return caller switch
        {
            UnauthorizedCaller u => new AccessDenied(StatusCodes.Status401Unauthorized, new ApiError("unauthorized", u.Reason)),
            AuthenticatedApiKey key when key.ProjectId != projectId =>
                new AccessDenied(StatusCodes.Status403Forbidden, new ApiError("forbidden", "API key does not have access to this project.")),
            AuthenticatedApiKey => await LookupProjectForAccessAsync(projectId, ownerId: null, cancellationToken),
            AuthenticatedUser user => await LookupProjectForAccessAsync(projectId, user.UserId, cancellationToken),
            null => new AccessDenied(StatusCodes.Status401Unauthorized, new ApiError("unauthorized", "Missing authentication credentials.")),
        };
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
        Results.Json(new ApiError(code, message), ServerJsonContext.Default.ApiError, statusCode: statusCode);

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
        ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Detail);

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
