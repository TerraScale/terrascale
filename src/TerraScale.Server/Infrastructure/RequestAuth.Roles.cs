using TerraScale.Server.Features.Projects.Members;

namespace TerraScale.Server.Infrastructure;

public sealed partial class RequestAuth
{
    public ValueTask<ProjectRoleOutcome> AuthorizeUserRoleAsync(
        HttpContext context,
        string projectId,
        CancellationToken cancellationToken) =>
        AuthorizeUserRoleAsync(context, projectId, ProjectAccessPolicy.For(context).MinimumRole, cancellationToken);

    internal async ValueTask<ProjectRoleOutcome> AuthorizeUserRoleAsync(
        HttpContext context, string projectId, ProjectRole minimum, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var caller = await ResolveCallerAsync(context, cancellationToken);
        var requestId = context.TraceIdentifier;
        return caller switch
        {
            AuthenticatedUser user when fence.Refuse(projectId, user.UserId, minimum, ApiKeyScopes.None, context.Request.Method, requestId) is { } switching => switching,
            AuthenticatedUser user => await GrantUserRoleAsync(context, user, projectId, minimum, requestId, cancellationToken),
            AuthenticatedApiKey => SessionRequired(requestId),
            UnauthorizedCaller u => new AccessDenied(StatusCodes.Status401Unauthorized, new ApiError(u.Code, u.Reason, requestId)),
        };
    }

    private async ValueTask<ProjectRoleOutcome> GrantUserRoleAsync(
        HttpContext context,
        AuthenticatedUser user,
        string projectId,
        ProjectRole minimum,
        string? requestId,
        CancellationToken cancellationToken)
    {
        var access = await LookupProjectForUserAsync(projectId, user.UserId, minimum, requestId, cancellationToken);
        return access switch
        {
            AuthorizedProjectAccess granted => new ProjectRoleGranted(user, Stamp(context, granted).Project, ProjectRoles.Parse(granted.Project.Role)),
            AccessDenied denied => denied,
        };
    }

    private async ValueTask<ProjectAccessOutcome> LookupProjectForUserAsync(
        string projectId,
        string userId,
        ProjectRole required,
        string? requestId,
        CancellationToken cancellationToken)
    {
        var lookup = await systemStore.GetProjectAsync(projectId, cancellationToken);
        return lookup switch
        {
            ProjectInfo project when project.OwnerId == userId => new AuthorizedProjectAccess(project with { Role = ProjectRoles.Owner }),
            ProjectInfo { IsPlatform: true } => new AccessDenied(StatusCodes.Status403Forbidden, new ApiError("platform_owner_only", "Only the platform owner can access this project.", requestId)),
            ProjectInfo project => await AuthorizeMemberAsync(project, userId, required, requestId, cancellationToken),
            SystemNotFound nf => new AccessDenied(StatusCodes.Status404NotFound, new ApiError("project_not_found", nf.Message, requestId)),
            SystemStorageError s => new AccessDenied(StatusCodes.Status500InternalServerError, new ApiError("storage_error", SanitizeStorageDetail(s.Message), requestId)),
        };
    }

    private async ValueTask<ProjectAccessOutcome> AuthorizeMemberAsync(
        ProjectInfo project,
        string userId,
        ProjectRole required,
        string? requestId,
        CancellationToken cancellationToken)
    {
        var membership = await LookupMembershipAsync(project.Id, userId, cancellationToken);
        return membership switch
        {
            ProjectMembership member when member.Role >= required && member.Role != ProjectRole.None =>
                new AuthorizedProjectAccess(project with { Role = ProjectRoles.Name(member.Role) }),
            ProjectMembership member => new AccessDenied(
                StatusCodes.Status403Forbidden,
                new ApiError("insufficient_role", ProjectRoles.InsufficientMessage(member.Role, required), requestId)),
            ProjectNonMember => new AccessDenied(StatusCodes.Status403Forbidden, new ApiError("forbidden", "You do not have access to this project.", requestId)),
            SystemStorageError s => new AccessDenied(StatusCodes.Status500InternalServerError, new ApiError("storage_error", SanitizeStorageDetail(s.Message), requestId)),
        };
    }

    internal async ValueTask<bool> CanUserReadProjectAsync(string projectId, string userId, CancellationToken cancellationToken) =>
        await systemStore.GetProjectAsync(projectId, cancellationToken) switch
        {
            ProjectInfo project => await CanUserReadProjectAsync(project, userId, cancellationToken),
            SystemNotFound or SystemStorageError => false,
        };

    internal async ValueTask<bool> CanUserReadProjectAsync(ProjectInfo project, string userId, CancellationToken cancellationToken)
    {
        if (string.Equals(project.OwnerId, userId, StringComparison.Ordinal))
        {
            var deleted = await systemStore.IsUserDeletedAsync(userId, cancellationToken);
            return deleted switch
            {
                bool gone => !gone,
                SystemStorageError => false,
            };
        }

        if (project.IsPlatform)
        {
            return false;
        }

        var membership = await LookupMembershipAsync(project.Id, userId, cancellationToken);
        return membership switch
        {
            ProjectMembership member => member.Role >= ProjectRole.Viewer && member.Role != ProjectRole.None,
            ProjectNonMember => false,
            SystemStorageError => false,
        };
    }

    private ValueTask<MembershipLookupOutcome> LookupMembershipAsync(string projectId, string userId, CancellationToken cancellationToken)
    {
        if (authCache.FindMembership(projectId, userId) is { } cached)
        {
            return ValueTask.FromResult<MembershipLookupOutcome>(cached);
        }

        return LookupMembershipSlowAsync(projectId, userId, cancellationToken);
    }

    private async ValueTask<MembershipLookupOutcome> LookupMembershipSlowAsync(string projectId, string userId, CancellationToken cancellationToken)
    {
        var epoch = authCache.Epoch;
        var found = await team.GetMembershipAsync(projectId, userId, cancellationToken);
        return found switch
        {
            ProjectMembership member => authCache.RememberMembership(member, epoch),
            ProjectNonMember nonMember => nonMember,
            SystemStorageError failure => failure,
        };
    }
}
