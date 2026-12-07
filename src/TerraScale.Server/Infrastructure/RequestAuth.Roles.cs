using TerraScale.Server.Features.Projects.Members;

namespace TerraScale.Server.Infrastructure;

public sealed partial class RequestAuth
{
    public async ValueTask<ProjectRoleOutcome> AuthorizeUserRoleAsync(
        HttpContext context,
        string projectId,
        ProjectRole minimum,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var caller = await ResolveCallerAsync(context, cancellationToken);
        return caller switch
        {
            AuthenticatedUser user => await GrantUserRoleAsync(context, user, projectId, minimum, cancellationToken),
            AuthenticatedApiKey => new AccessDenied(
                StatusCodes.Status403Forbidden,
                new ApiError("owner_session_required", "This operation requires a signed-in project member's user session; project API keys are not accepted.")),
            UnauthorizedCaller u => new AccessDenied(StatusCodes.Status401Unauthorized, new ApiError("unauthorized", u.Reason)),
        };
    }

    private async ValueTask<ProjectRoleOutcome> GrantUserRoleAsync(
        HttpContext context,
        AuthenticatedUser user,
        string projectId,
        ProjectRole minimum,
        CancellationToken cancellationToken)
    {
        var access = await LookupProjectForUserAsync(projectId, user.UserId, minimum, cancellationToken);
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
        CancellationToken cancellationToken)
    {
        var lookup = await systemStore.GetProjectAsync(projectId, cancellationToken);
        return lookup switch
        {
            ProjectInfo project when project.OwnerId == userId => new AuthorizedProjectAccess(project with { Role = ProjectRoles.Owner }),
            ProjectInfo project => await AuthorizeMemberAsync(project, userId, required, cancellationToken),
            SystemNotFound nf => new AccessDenied(StatusCodes.Status404NotFound, new ApiError("project_not_found", nf.Message)),
            SystemStorageError s => new AccessDenied(StatusCodes.Status500InternalServerError, new ApiError("storage_error", s.Message)),
        };
    }

    private async ValueTask<ProjectAccessOutcome> AuthorizeMemberAsync(
        ProjectInfo project,
        string userId,
        ProjectRole required,
        CancellationToken cancellationToken)
    {
        var membership = await LookupMembershipAsync(project.Id, userId, cancellationToken);
        return membership switch
        {
            ProjectMembership member when member.Role >= required && member.Role != ProjectRole.None =>
                new AuthorizedProjectAccess(project with { Role = ProjectRoles.Name(member.Role) }),
            ProjectMembership member => new AccessDenied(
                StatusCodes.Status403Forbidden,
                new ApiError("insufficient_role", ProjectRoles.InsufficientMessage(member.Role, required))),
            ProjectNonMember => new AccessDenied(StatusCodes.Status403Forbidden, new ApiError("forbidden", "You do not have access to this project.")),
            SystemStorageError s => new AccessDenied(StatusCodes.Status500InternalServerError, new ApiError("storage_error", s.Message)),
        };
    }

    private async ValueTask<MembershipLookupOutcome> LookupMembershipAsync(string projectId, string userId, CancellationToken cancellationToken)
    {
        if (authCache.FindMembership(projectId, userId) is { } cached)
        {
            return cached;
        }

        var generation = authCache.Generation;
        var found = await team.GetMembershipAsync(projectId, userId, cancellationToken);
        return found switch
        {
            ProjectMembership member => authCache.RememberMembership(member, generation),
            ProjectNonMember nonMember => nonMember,
            SystemStorageError failure => failure,
        };
    }
}
