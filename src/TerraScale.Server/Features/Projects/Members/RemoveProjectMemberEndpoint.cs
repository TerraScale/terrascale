using TerraScale.Endpoints;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Members;

public sealed class RemoveProjectMemberEndpoint(RequestAuth auth, ProjectTeamStore team, AuditStore audit) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/projects/{projectId}/members/{userId}");
        AuthenticateInHandler();
        Tags(ProjectTeamHttp.Tag);
        Summary("Remove project member");
        Description("Removes a member from the project. The owner or an admin can remove members, only the owner can remove admins, and any member can remove themselves to leave the project. The owner cannot be removed.");
        Produces<DeletedResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var projectId = ProjectTeamHttp.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeUserRoleAsync(HttpContext, projectId, ProjectRole.Viewer, cancellationToken);
        return access switch
        {
            AccessDenied denied => ProjectTeamHttp.Denied(denied),
            ProjectRoleGranted granted => await RemoveAsync(granted, ProjectTeamHttp.RouteValue(HttpContext, "userId"), cancellationToken),
        };
    }

    private async ValueTask<IResult> RemoveAsync(ProjectRoleGranted granted, string userId, CancellationToken cancellationToken)
    {
        if (string.Equals(userId, granted.Project.OwnerId, StringComparison.Ordinal))
        {
            return ProjectTeamHttp.OwnerImmutable("The project owner cannot be removed; delete the project instead.");
        }

        var leaving = string.Equals(userId, granted.User.UserId, StringComparison.Ordinal);
        if (!leaving && granted.Role < ProjectRole.Admin)
        {
            return ProjectTeamHttp.InsufficientRole(ProjectRoles.InsufficientMessage(granted.Role, ProjectRole.Admin));
        }

        var membership = await team.GetMembershipAsync(granted.Project.Id, userId, cancellationToken);
        return membership switch
        {
            ProjectMembership member when !leaving && member.Role == ProjectRole.Admin && granted.Role != ProjectRole.Owner =>
                ProjectTeamHttp.InsufficientRole("Only the project owner can remove admins."),
            ProjectMembership member => await DeleteAsync(member, leaving, cancellationToken),
            ProjectNonMember => ProjectTeamHttp.MemberNotFound(userId),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
    }

    private async ValueTask<IResult> DeleteAsync(ProjectMembership member, bool leaving, CancellationToken cancellationToken)
    {
        var removed = await team.RemoveAsync(member, cancellationToken);
        return removed switch
        {
            bool => await CompleteAsync(member, leaving),
            SystemNotFound => ProjectTeamHttp.MemberNotFound(member.UserId),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
    }

    private async ValueTask<IResult> CompleteAsync(ProjectMembership member, bool leaving)
    {
        await audit.RecordAsync(
            HttpContext,
            member.ProjectId,
            AuditActions.MemberRemoved,
            AuditTargets.Member,
            member.UserId,
            AuditStore.Details(("role", ProjectRoles.Name(member.Role)), ("left", leaving ? "true" : null)));
        return ProjectTeamHttp.Json(new DeletedResponse(member.UserId));
    }
}
