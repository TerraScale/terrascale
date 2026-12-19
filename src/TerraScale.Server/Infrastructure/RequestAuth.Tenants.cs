using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Projects.Members;

namespace TerraScale.Server.Infrastructure;

public readonly record struct TenantAccessGranted(ProjectInfo Project, DatabaseInfo Database, TenantInfo Tenant);

public readonly record struct OrdinaryDatabaseScope;

public readonly union TenantAccessOutcome(TenantAccessGranted, AccessDenied);

public readonly union TenantScopeOutcome(OrdinaryDatabaseScope, TenantAccessGranted, AccessDenied);

public sealed partial class RequestAuth
{
    private readonly record struct TenantCallerAdmitted;

    private readonly union TenantCallerOutcome(TenantCallerAdmitted, AccessDenied);

    public static AccessDenied TenantDatabaseHidden(string databaseName) =>
        new(StatusCodes.Status404NotFound, new ApiError("database_not_found", $"Database '{databaseName}' not found."));

    public async ValueTask<TenantAccessOutcome> AuthorizeTenantDatabaseAsync(
        HttpContext context,
        ProjectInfo project,
        DatabaseInfo database,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(database);
        return TenantAccess.Verify(project.Id, database) switch
        {
            VerifiedTenantBinding bound => await AuthorizeBoundTenantAsync(context, project, database, bound.Binding, cancellationToken),
            OrdinaryDatabaseBinding => TenantDatabaseHidden(database.Name),
            TenantBindingMismatch mismatch => TenantDatabaseHidden(mismatch.DatabaseName),
        };
    }

    public async ValueTask<TenantScopeOutcome> AuthorizeDatabaseScopeAsync(
        HttpContext context,
        ProjectInfo project,
        string databaseName,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(project);
        var lookup = await systemStore.GetDatabaseByNameAsync(project.Id, databaseName, cancellationToken);
        return lookup switch
        {
            DatabaseInfo { Tenant: null } => new OrdinaryDatabaseScope(),
            DatabaseInfo database => await AuthorizeTenantDatabaseAsync(context, project, database, cancellationToken) switch
            {
                TenantAccessGranted granted => granted,
                AccessDenied denied => denied,
            },
            SystemNotFound when TenantAccess.IsTenantHandle(databaseName) => TenantDatabaseHidden(databaseName),
            SystemNotFound => new OrdinaryDatabaseScope(),
            SystemStorageError s => new AccessDenied(StatusCodes.Status500InternalServerError, new ApiError("storage_error", s.Message)),
        };
    }

    private async ValueTask<TenantAccessOutcome> AuthorizeBoundTenantAsync(
        HttpContext context,
        ProjectInfo project,
        DatabaseInfo database,
        TenantDatabaseBinding binding,
        CancellationToken cancellationToken)
    {
        var caller = await ResolveCallerAsync(context, cancellationToken);
        TenantCallerOutcome admitted = caller switch
        {
            UnauthorizedCaller u => new AccessDenied(StatusCodes.Status401Unauthorized, new ApiError("unauthorized", u.Reason)),
            AuthenticatedApiKey key => AdmitTenantKey(project, database, key),
            AuthenticatedUser user => await AdmitTenantUserAsync(project, database, user, cancellationToken),
        };
        return admitted switch
        {
            TenantCallerAdmitted => await ConfirmTenantAsync(project, database, binding, cancellationToken),
            AccessDenied denied => denied,
        };
    }

    private static TenantCallerOutcome AdmitTenantKey(ProjectInfo project, DatabaseInfo database, AuthenticatedApiKey key) =>
        !project.IsPlatform && string.Equals(key.ProjectId, project.Id, StringComparison.Ordinal)
        && (key.Scopes & ApiKeyScopes.TenancyManage) == ApiKeyScopes.TenancyManage
            ? new TenantCallerAdmitted()
            : TenantDatabaseHidden(database.Name);

    private async ValueTask<TenantCallerOutcome> AdmitTenantUserAsync(
        ProjectInfo project,
        DatabaseInfo database,
        AuthenticatedUser user,
        CancellationToken cancellationToken)
    {
        if (string.Equals(user.UserId, project.OwnerId, StringComparison.Ordinal))
        {
            return new TenantCallerAdmitted();
        }

        if (project.IsPlatform)
        {
            return TenantDatabaseHidden(database.Name);
        }

        var membership = await team.GetMembershipAsync(project.Id, user.UserId, cancellationToken);
        return membership switch
        {
            ProjectMembership member when member.Role >= ProjectRole.Admin => new TenantCallerAdmitted(),
            ProjectMembership => TenantDatabaseHidden(database.Name),
            ProjectNonMember => TenantDatabaseHidden(database.Name),
            SystemStorageError s => new AccessDenied(StatusCodes.Status500InternalServerError, new ApiError("storage_error", s.Message)),
        };
    }

    private async ValueTask<TenantAccessOutcome> ConfirmTenantAsync(
        ProjectInfo project,
        DatabaseInfo database,
        TenantDatabaseBinding binding,
        CancellationToken cancellationToken)
    {
        var tenant = await systemStore.GetTenantAsync(project.Id, binding.TenantId, cancellationToken);
        return tenant switch
        {
            TenantInfo found when string.Equals(found.ProjectId, project.Id, StringComparison.Ordinal) =>
                new TenantAccessGranted(project, database, found),
            TenantInfo => TenantDatabaseHidden(database.Name),
            SystemNotFound => TenantDatabaseHidden(database.Name),
            SystemStorageError s => new AccessDenied(StatusCodes.Status500InternalServerError, new ApiError("storage_error", s.Message)),
        };
    }
}
