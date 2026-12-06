using TerraScale.Endpoints;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Members;

public sealed class UpdateProjectMemberEndpoint(RequestAuth auth, ProjectTeamStore team, AuditStore audit)
    : Endpoint<UpdateProjectMemberRequest, IResult>
{
    public override void Configure()
    {
        Patch("/projects/{projectId}/members/{userId}");
        AuthenticateInHandler();
        Tags(ProjectTeamHttp.Tag);
        Summary("Update project member role");
        Description("Changes a member's role to admin, member or viewer. Requires the user session of the project owner or an admin; only the owner can grant or change the admin role, and the owner's role cannot change.");
        Produces<ProjectMemberRoleResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    public override async ValueTask<IResult> HandleAsync(UpdateProjectMemberRequest request, CancellationToken cancellationToken)
    {
        var projectId = ProjectTeamHttp.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeUserRoleAsync(HttpContext, projectId, ProjectRole.Admin, cancellationToken);
        return access switch
        {
            AccessDenied denied => ProjectTeamHttp.Denied(denied),
            ProjectRoleGranted granted => await UpdateAsync(granted, ProjectTeamHttp.RouteValue(HttpContext, "userId"), request.Role, cancellationToken),
        };
    }

    private async ValueTask<IResult> UpdateAsync(ProjectRoleGranted granted, string userId, string? requestedRole, CancellationToken cancellationToken)
    {
        var role = ProjectRoles.ParseAssignable(requestedRole);
        if (role == ProjectRole.None)
        {
            return ProjectTeamHttp.InvalidRole();
        }

        if (string.Equals(userId, granted.Project.OwnerId, StringComparison.Ordinal))
        {
            return ProjectTeamHttp.OwnerImmutable("The project owner's role cannot be changed.");
        }

        var membership = await team.GetMembershipAsync(granted.Project.Id, userId, cancellationToken);
        return membership switch
        {
            ProjectMembership member when (member.Role == ProjectRole.Admin || role == ProjectRole.Admin) && granted.Role != ProjectRole.Owner =>
                ProjectTeamHttp.InsufficientRole("Only the project owner can grant or change the admin role."),
            ProjectMembership member => await ApplyAsync(member, role, cancellationToken),
            ProjectNonMember => ProjectTeamHttp.MemberNotFound(userId),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
    }

    private async ValueTask<IResult> ApplyAsync(ProjectMembership member, ProjectRole role, CancellationToken cancellationToken)
    {
        var updated = await team.UpdateRoleAsync(member, role, cancellationToken);
        return updated switch
        {
            ProjectMembership changed => await CompleteAsync(member, changed),
            SystemNotFound => ProjectTeamHttp.MemberNotFound(member.UserId),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
    }

    private async ValueTask<IResult> CompleteAsync(ProjectMembership previous, ProjectMembership changed)
    {
        var role = ProjectRoles.Name(changed.Role);
        await audit.RecordAsync(
            HttpContext,
            changed.ProjectId,
            AuditActions.MemberRoleUpdated,
            AuditTargets.Member,
            changed.UserId,
            AuditStore.Details(("from", ProjectRoles.Name(previous.Role)), ("to", role)));
        return ProjectTeamHttp.Json(new ProjectMemberRoleResponse(changed.ProjectId, changed.UserId, role));
    }
}
