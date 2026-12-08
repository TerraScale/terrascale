using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public readonly record struct AuthorizedDatabase(ProjectInfo Project, DatabaseInfo Database, string EngineKey);

public readonly union DatabaseAccessOutcome(AuthorizedDatabase, AccessDenied);

public readonly record struct AuthorizedDocumentRead(ProjectInfo Project, DatabaseInfo Database, string EngineKey, bool EdgeCacheable);

public readonly union DatabaseReadAccessOutcome(AuthorizedDocumentRead, AccessDenied);

public sealed class DatabaseAccess(RequestAuth auth, SystemStore systemStore, EdgeReadToken edgeReadToken)
{
    private const string EdgeTokenPrefix = EdgeReadToken.Version + ".";

    public async ValueTask<DatabaseAccessOutcome> AuthorizeAsync(HttpContext context, CancellationToken cancellationToken)
    {
        var projectId = RouteValue(context, "projectId");
        var databaseName = RouteValue(context, "database");
        var projectAccess = await auth.AuthorizeProjectAsync(context, projectId, cancellationToken);
        DatabaseAccessOutcome access = projectAccess switch
        {
            AccessDenied denied => denied,
            AuthorizedProjectAccess ok => await ResolveDatabaseAsync(context, ok.Project, databaseName, cancellationToken),
        };
        return access switch
        {
            AuthorizedDatabase granted => Stamp(context, granted),
            AccessDenied denied => denied,
        };
    }

    public async ValueTask<DatabaseReadAccessOutcome> AuthorizeDocumentReadAsync(HttpContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var projectId = RouteValue(context, "projectId");
        var databaseName = RouteValue(context, "database");

        if (edgeReadToken.IsConfigured
            && context.Request.Headers.TryGetValue(ReadCacheHeaders.EdgeAuthHeader, out var edgeAuthValues)
            && edgeAuthValues.Count > 0)
        {
            if (edgeAuthValues.Count != 1)
            {
                return DenyNoStore(context, StatusCodes.Status401Unauthorized, "malformed_edge_auth", "Edge auth header is malformed.");
            }

            return edgeReadToken.VerifyEdgeAuth(edgeAuthValues[0], projectId, context.Request.Path.Value ?? string.Empty) switch
            {
                EdgeAuthInvalid invalid => DenyNoStore(context, StatusCodes.Status401Unauthorized, invalid.Code, invalid.Reason),
                EdgeAuthVerified verified => await ResolveEdgeReadDatabaseAsync(context, verified.ProjectId, databaseName, cancellationToken),
            };
        }

        if (RequestAuth.ExtractBearerToken(context) is { } bearer
            && bearer.StartsWith(EdgeTokenPrefix, StringComparison.Ordinal))
        {
            var expectedProjectId = string.IsNullOrEmpty(projectId) ? null : projectId;
            return edgeReadToken.VerifyToken(bearer, expectedProjectId, EdgeReadToken.ReadScope) switch
            {
                EdgeReadTokenClaims claims => await ResolveEdgeReadDatabaseAsync(context, claims.ProjectId, databaseName, cancellationToken),
                EdgeReadTokenInvalid invalid => DenyNoStore(
                    context,
                    invalid.Code is "project_mismatch" or "insufficient_scope"
                        ? StatusCodes.Status403Forbidden
                        : StatusCodes.Status401Unauthorized,
                    invalid.Code,
                    invalid.Reason),
            };
        }

        var access = await AuthorizeAsync(context, cancellationToken);
        return access switch
        {
            AccessDenied denied => DenyNoStore(context, denied),
            AuthorizedDatabase db => await CompleteCredentialReadAsync(context, db, cancellationToken),
        };
    }

    private async ValueTask<DatabaseReadAccessOutcome> CompleteCredentialReadAsync(
        HttpContext context,
        AuthorizedDatabase db,
        CancellationToken cancellationToken)
    {
        ReadCacheHeaders.ApplyNoStore(context.Response);
        if (edgeReadToken.IsConfigured && !PlatformIdentity.IsSystemDatabase(db.Project.Id, db.Database.Name))
        {
            var callerId = await CredentialAttribution.ResolveAsync(auth, context, cancellationToken);
            if (callerId is { Length: > 0 })
            {
                switch (edgeReadToken.Issue(db.Project.Id, callerId))
                {
                    case IssuedEdgeReadToken issued:
                        context.Response.Headers[ReadCacheHeaders.ReadTokenHeader] = issued.Token;
                        break;
                    case EdgeReadTokenDisabled:
                        break;
                }
            }
        }

        return new AuthorizedDocumentRead(db.Project, db.Database, db.EngineKey, EdgeCacheable: false);
    }

    private async ValueTask<DatabaseReadAccessOutcome> ResolveEdgeReadDatabaseAsync(
        HttpContext context,
        string projectId,
        string databaseName,
        CancellationToken cancellationToken)
    {
        if (PlatformIdentity.IsSystemDatabase(projectId, databaseName))
        {
            return DenyNoStore(
                context,
                StatusCodes.Status403Forbidden,
                "platform_owner_only",
                "Only the signed-in platform owner can access the internal system database.");
        }

        var projectLookup = await systemStore.GetProjectAsync(projectId, cancellationToken);
        return projectLookup switch
        {
            ProjectInfo project => await ResolveEdgeReadDatabaseForProjectAsync(context, project, databaseName, cancellationToken),
            SystemNotFound nf => DenyNoStore(context, StatusCodes.Status404NotFound, "project_not_found", nf.Message),
            SystemStorageError s => DenyNoStore(context, StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private async ValueTask<DatabaseReadAccessOutcome> ResolveEdgeReadDatabaseForProjectAsync(
        HttpContext context,
        ProjectInfo project,
        string databaseName,
        CancellationToken cancellationToken)
    {
        var lookup = await systemStore.GetDatabaseByNameAsync(project.Id, databaseName, cancellationToken);
        return lookup switch
        {
            DatabaseInfo db => StampEdgeRead(context, project, db),
            SystemNotFound nf => DenyNoStore(context, StatusCodes.Status404NotFound, "database_not_found", nf.Message),
            SystemStorageError s => DenyNoStore(context, StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private static AuthorizedDocumentRead StampEdgeRead(HttpContext context, ProjectInfo project, DatabaseInfo db)
    {
        RequestAuth.MarkAuthorizedProject(context, project.Id);
        RequestAuth.MarkAuthorizedDatabase(context, db.Name);
        var edgeCacheable = !HasBookmarkHeader(context.Request);
        if (!edgeCacheable)
        {
            ReadCacheHeaders.ApplyNoStore(context.Response);
        }

        return new AuthorizedDocumentRead(project, db, SystemStore.ResolveEngineKey(project.Id, db.Name), edgeCacheable);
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
        RequestAuth.MarkAuthorizedDatabase(context, granted.Database.Name);
        return granted;
    }

    public static string RouteValue(HttpContext context, string key) =>
        context.Request.RouteValues.TryGetValue(key, out var val) && val?.ToString() is { } text ? text : string.Empty;

    private async ValueTask<DatabaseAccessOutcome> ResolveDatabaseAsync(
        HttpContext context,
        ProjectInfo project,
        string databaseName,
        CancellationToken cancellationToken)
    {
        if (PlatformIdentity.IsSystemDatabase(project.Id, databaseName))
        {
            var caller = await auth.ResolveCallerAsync(context, cancellationToken);
            if (caller is not AuthenticatedUser user || !string.Equals(user.UserId, project.OwnerId, StringComparison.Ordinal))
            {
                return new AccessDenied(
                    StatusCodes.Status403Forbidden,
                    new ApiError("platform_owner_only", "Only the signed-in platform owner can access the internal system database."));
            }
        }

        var lookup = await systemStore.GetDatabaseByNameAsync(project.Id, databaseName, cancellationToken);
        return lookup switch
        {
            DatabaseInfo db => new AuthorizedDatabase(project, db, SystemStore.ResolveEngineKey(project.Id, db.Name)),
            SystemNotFound nf => new AccessDenied(StatusCodes.Status404NotFound, new ApiError("database_not_found", nf.Message)),
            SystemStorageError s => new AccessDenied(StatusCodes.Status500InternalServerError, new ApiError("storage_error", s.Message)),
        };
    }
}
