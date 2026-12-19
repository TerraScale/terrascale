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
        TenantDatabaseHidden(databaseName, requestId: null);

    internal static AccessDenied TenantDatabaseHidden(string databaseName, string? requestId) =>
        new(StatusCodes.Status404NotFound, new ApiError("database_not_found", $"Database '{databaseName}' not found.", requestId));

    public ValueTask<TenantAccessOutcome> AuthorizeTenantDatabaseAsync(
        HttpContext context,
        ProjectInfo project,
        DatabaseInfo database,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(database);
        var requestId = context.TraceIdentifier;
        return TenantAccess.Verify(project.Id, database) switch
        {
            VerifiedTenantBinding bound => AuthorizeBoundTenantAsync(context, project, database, bound.Binding, requestId, cancellationToken),
            OrdinaryDatabaseBinding => ValueTask.FromResult<TenantAccessOutcome>(TenantDatabaseHidden(database.Name, requestId)),
            TenantBindingMismatch mismatch => ValueTask.FromResult<TenantAccessOutcome>(TenantDatabaseHidden(mismatch.DatabaseName, requestId)),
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
        var requestId = context.TraceIdentifier;
        var lookup = await systemStore.GetDatabaseByNameAsync(project.Id, databaseName, cancellationToken);
        return lookup switch
        {
            DatabaseInfo { Tenant: null } => new OrdinaryDatabaseScope(),
            DatabaseInfo database => await AuthorizeTenantDatabaseAsync(context, project, database, cancellationToken) switch
            {
                TenantAccessGranted granted => granted,
                AccessDenied denied => denied,
            },
            SystemNotFound when TenantAccess.IsTenantHandle(databaseName) => TenantDatabaseHidden(databaseName, requestId),
            SystemNotFound => new OrdinaryDatabaseScope(),
            SystemStorageError s => new AccessDenied(StatusCodes.Status500InternalServerError, new ApiError("storage_error", SanitizeStorageDetail(s.Message), requestId)),
        };
    }

    private ValueTask<TenantAccessOutcome> AuthorizeBoundTenantAsync(
        HttpContext context,
        ProjectInfo project,
        DatabaseInfo database,
        TenantDatabaseBinding binding,
        string? requestId,
        CancellationToken cancellationToken)
    {
        var callerTask = ResolveCallerAsync(context, cancellationToken);
        if (callerTask.IsCompletedSuccessfully)
        {
            return AuthorizeBoundTenantForCallerAsync(project, database, binding, callerTask.Result, requestId, cancellationToken);
        }

        return AuthorizeBoundTenantSlowAsync(project, database, binding, callerTask, requestId, cancellationToken);
    }

    private async ValueTask<TenantAccessOutcome> AuthorizeBoundTenantSlowAsync(
        ProjectInfo project,
        DatabaseInfo database,
        TenantDatabaseBinding binding,
        ValueTask<CallerIdentity> pendingCaller,
        string? requestId,
        CancellationToken cancellationToken) =>
        await AuthorizeBoundTenantForCallerAsync(project, database, binding, await pendingCaller, requestId, cancellationToken);

    private ValueTask<TenantAccessOutcome> AuthorizeBoundTenantForCallerAsync(
        ProjectInfo project,
        DatabaseInfo database,
        TenantDatabaseBinding binding,
        CallerIdentity caller,
        string? requestId,
        CancellationToken cancellationToken) =>
        caller switch
        {
            UnauthorizedCaller u => ValueTask.FromResult<TenantAccessOutcome>(
                new AccessDenied(StatusCodes.Status401Unauthorized, new ApiError("unauthorized", u.Reason, requestId))),
            AuthenticatedApiKey key => AdmitTenantKey(project, database, key, requestId) switch
            {
                TenantCallerAdmitted => ConfirmTenantAsync(project, database, binding, requestId, cancellationToken),
                AccessDenied denied => ValueTask.FromResult<TenantAccessOutcome>(denied),
            },
            AuthenticatedUser user => AuthorizeBoundTenantForUserAsync(project, database, binding, user, requestId, cancellationToken),
        };

    private ValueTask<TenantAccessOutcome> AuthorizeBoundTenantForUserAsync(
        ProjectInfo project,
        DatabaseInfo database,
        TenantDatabaseBinding binding,
        AuthenticatedUser user,
        string? requestId,
        CancellationToken cancellationToken)
    {
        var admittedTask = AdmitTenantUserAsync(project, database, user, requestId, cancellationToken);
        if (admittedTask.IsCompletedSuccessfully)
        {
            return admittedTask.Result switch
            {
                TenantCallerAdmitted => ConfirmTenantAsync(project, database, binding, requestId, cancellationToken),
                AccessDenied denied => ValueTask.FromResult<TenantAccessOutcome>(denied),
            };
        }

        return FinishTenantUserAsync(project, database, binding, admittedTask, requestId, cancellationToken);
    }

    private async ValueTask<TenantAccessOutcome> FinishTenantUserAsync(
        ProjectInfo project,
        DatabaseInfo database,
        TenantDatabaseBinding binding,
        ValueTask<TenantCallerOutcome> pendingAdmit,
        string? requestId,
        CancellationToken cancellationToken) =>
        await pendingAdmit switch
        {
            TenantCallerAdmitted => await ConfirmTenantAsync(project, database, binding, requestId, cancellationToken),
            AccessDenied denied => denied,
        };

    private static TenantCallerOutcome AdmitTenantKey(ProjectInfo project, DatabaseInfo database, AuthenticatedApiKey key, string? requestId) =>
        !project.IsPlatform && string.Equals(key.ProjectId, project.Id, StringComparison.Ordinal)
        && (key.Scopes & ApiKeyScopes.TenancyManage) == ApiKeyScopes.TenancyManage
            ? new TenantCallerAdmitted()
            : TenantDatabaseHidden(database.Name, requestId);

    private ValueTask<TenantCallerOutcome> AdmitTenantUserAsync(
        ProjectInfo project,
        DatabaseInfo database,
        AuthenticatedUser user,
        string? requestId,
        CancellationToken cancellationToken)
    {
        if (string.Equals(user.UserId, project.OwnerId, StringComparison.Ordinal))
        {
            return ValueTask.FromResult<TenantCallerOutcome>(new TenantCallerAdmitted());
        }

        if (project.IsPlatform)
        {
            return ValueTask.FromResult<TenantCallerOutcome>(TenantDatabaseHidden(database.Name, requestId));
        }

        var membershipTask = LookupMembershipAsync(project.Id, user.UserId, cancellationToken);
        if (membershipTask.IsCompletedSuccessfully)
        {
            return ValueTask.FromResult(MapTenantMembership(database, membershipTask.Result, requestId));
        }

        return FinishAdmitTenantUserAsync(database, membershipTask, requestId);
    }

    private static async ValueTask<TenantCallerOutcome> FinishAdmitTenantUserAsync(
        DatabaseInfo database,
        ValueTask<MembershipLookupOutcome> pendingMembership,
        string? requestId) =>
        MapTenantMembership(database, await pendingMembership, requestId);

    private static TenantCallerOutcome MapTenantMembership(DatabaseInfo database, MembershipLookupOutcome membership, string? requestId) =>
        membership switch
        {
            ProjectMembership member when member.Role >= ProjectRole.Admin => new TenantCallerAdmitted(),
            ProjectMembership => TenantDatabaseHidden(database.Name, requestId),
            ProjectNonMember => TenantDatabaseHidden(database.Name, requestId),
            SystemStorageError s => new AccessDenied(StatusCodes.Status500InternalServerError, new ApiError("storage_error", SanitizeStorageDetail(s.Message), requestId)),
        };

    private ValueTask<TenantAccessOutcome> ConfirmTenantAsync(
        ProjectInfo project,
        DatabaseInfo database,
        TenantDatabaseBinding binding,
        string? requestId,
        CancellationToken cancellationToken)
    {
        if (authCache.FindTenant(project.Id, binding.TenantId) is { } cached)
        {
            return ValueTask.FromResult<TenantAccessOutcome>(new TenantAccessGranted(project, database, cached));
        }

        return ConfirmTenantSlowAsync(project, database, binding, requestId, cancellationToken);
    }

    private async ValueTask<TenantAccessOutcome> ConfirmTenantSlowAsync(
        ProjectInfo project,
        DatabaseInfo database,
        TenantDatabaseBinding binding,
        string? requestId,
        CancellationToken cancellationToken)
    {
        var epoch = authCache.Epoch;
        var tenant = await systemStore.GetTenantAsync(project.Id, binding.TenantId, cancellationToken);
        return tenant switch
        {
            TenantInfo found when string.Equals(found.ProjectId, project.Id, StringComparison.Ordinal) =>
                new TenantAccessGranted(project, database, authCache.RememberTenant(found, epoch)),
            TenantInfo => TenantDatabaseHidden(database.Name, requestId),
            SystemNotFound => TenantDatabaseHidden(database.Name, requestId),
            SystemStorageError s => new AccessDenied(StatusCodes.Status500InternalServerError, new ApiError("storage_error", SanitizeStorageDetail(s.Message), requestId)),
        };
    }
}
