using TerraScale.Endpoints;
using TerraScale.Server.Features.Analytics;
using TerraScale.Server.Features.Projects.Members;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Features.Tenancy;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class DatabaseDirectoryEndpoint(
    RequestAuth auth,
    SystemStore systemStore,
    ServerConfig config,
    PeerDiscovery discovery,
    AnalyticsStore? analytics = null,
    ReplicationCoordinator? replication = null) : Endpoint<DatabaseDirectoryQuery, IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/database-directory");
        AuthenticateInHandler();
        Tags("Databases");
        Summary("List project database directory");
        Description(
            "Lists project databases with bounded indexed keyset pagination, name and exact canonical handle search, "
            + "optional single-tenant or explicit cross-tenant scoping for admins, and batched tenant metadata, 24h traffic and storage state. "
            + "revision changes with every change of a database: an equal revision means that nothing changed, a different one that something may have changed, "
            + "and none that the answering region holds no copy. onlyRevisions=true leaves out the traffic, storage and tenant details and answers faster.");
        Produces<DatabaseDirectoryPage>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    public override async ValueTask<IResult> HandleAsync(DatabaseDirectoryQuery request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedProjectAccess granted => await HandleAuthorizedAsync(granted.Project, request, cancellationToken),
        };
    }

    private async ValueTask<IResult> HandleAuthorizedAsync(
        ProjectInfo project,
        DatabaseDirectoryQuery request,
        CancellationToken cancellationToken)
    {
        var caller = await auth.ResolveCallerAsync(HttpContext, cancellationToken);
        var isAdmin = caller switch
        {
            AuthenticatedUser => ProjectRoles.Parse(project.Role) >= ProjectRole.Admin,
            AuthenticatedApiKey key => key.IsTenantAdmin,
            UnauthorizedCaller => false,
        };
        var includeSystem = !PlatformIdentity.IsPlatformProject(project.Id)
            || caller switch
            {
                AuthenticatedUser user => string.Equals(user.UserId, project.OwnerId, StringComparison.Ordinal),
                AuthenticatedApiKey => false,
                UnauthorizedCaller => false,
            };

        if (DatabaseDirectoryQueryParser.HasTenantFilter(request))
        {
            if (PlatformIdentity.IsPlatformProject(project.Id) && !includeSystem)
            {
                return RequestAuth.ErrorResult(
                    StatusCodes.Status403Forbidden,
                    "platform_owner_only",
                    "Only the signed-in platform owner can inspect platform databases.");
            }

            if (!isAdmin && await LimitedKeySelectionAsync(caller, project, request, cancellationToken) is { } refused)
            {
                return refused;
            }
        }
        else if (caller is AuthenticatedApiKey { ReachesProjectDatabases: false })
        {
            var denied = RequestAuth.ProjectDatabasesDenied();
            return RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message);
        }

        var parsed = DatabaseDirectoryQueryParser.Parse(request, isAdmin);
        return parsed switch
        {
            SystemValidation invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", invalid.Message),
            ParsedDatabaseDirectoryQuery valid => await ReadDirectoryPageAsync(project, valid, includeSystem, request.OnlyRevisions, cancellationToken),
        };
    }

    private async ValueTask<IResult> ReadDirectoryPageAsync(
        ProjectInfo project,
        ParsedDatabaseDirectoryQuery query,
        bool includeSystem,
        bool onlyRevisions,
        CancellationToken cancellationToken)
    {
        var spec = new DatabaseDirectorySpec(query.Mode, query.Search, query.Limit, query.Cursor, includeSystem);
        var outcome = await systemStore.QueryDatabaseDirectoryAsync(project.Id, spec, cancellationToken);
        return outcome switch
        {
            SystemValidation invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", invalid.Message),
            SystemStorageError error => RequestAuth.StorageErrorResult(error.Message),
            DatabaseDirectorySlice slice when onlyRevisions => DatabaseDirectoryEnricher.RespondWithRevisions(config, discovery, replication, slice),
            DatabaseDirectorySlice slice => await DatabaseDirectoryEnricher.EnrichAndRespondAsync(
                systemStore,
                config,
                discovery,
                analytics,
                replication,
                project.Id,
                slice,
                cancellationToken),
        };
    }

    private async ValueTask<IResult?> LimitedKeySelectionAsync(
        CallerIdentity caller,
        ProjectInfo project,
        DatabaseDirectoryQuery request,
        CancellationToken cancellationToken)
    {
        if (caller is not AuthenticatedApiKey key || key.TenantAccess.IsNone)
        {
            return DenyTenantSelection(caller, project);
        }

        if (request.AcrossTenants || DatabaseDirectoryQueryParser.Clean(request.TenantId) is not { } tenantId)
        {
            var limited = RequestAuth.TenantListLimited();
            return RequestAuth.ErrorResult(limited.StatusCode, limited.Error.Code, limited.Error.Message);
        }

        return await systemStore.GetTenantAsync(project.Id, tenantId, includeDatabaseCount: false, cancellationToken) switch
        {
            TenantInfo tenant when key.Reaches(tenant) => null,
            TenantInfo or SystemNotFound => TenancyHttp.HiddenTenant(tenantId),
            SystemStorageError error => RequestAuth.StorageErrorResult(error.Message),
        };
    }

    private static IResult DenyTenantSelection(CallerIdentity caller, ProjectInfo project) => caller switch
    {
        AuthenticatedUser => RequestAuth.ErrorResult(
            StatusCodes.Status403Forbidden,
            "insufficient_role",
            ProjectRoles.InsufficientMessage(ProjectRoles.Parse(project.Role), ProjectRole.Admin)),
        AuthenticatedApiKey => RequestAuth.ErrorResult(
            StatusCodes.Status403Forbidden,
            "insufficient_scope",
            $"This API key lacks the '{ApiKeyScopePolicy.Describe(ApiKeyScopes.TenancyManage)}' scope required for this operation."),
        UnauthorizedCaller u => RequestAuth.ErrorResult(StatusCodes.Status401Unauthorized, u.Code, u.Reason),
    };
}
