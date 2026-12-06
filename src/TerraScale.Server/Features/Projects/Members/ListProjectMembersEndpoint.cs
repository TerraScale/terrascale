using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Members;

public sealed class ListProjectMembersEndpoint(RequestAuth auth, ProjectTeamStore team) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/members");
        AuthenticateInHandler();
        Tags(ProjectTeamHttp.Tag);
        Summary("List project members");
        Description("Lists the project owner and members with their roles. Pending invites are included for owners and admins and empty for members and viewers. Requires the user session of any project member; API keys are rejected.");
        Produces<ProjectMembersResponse>(StatusCodes.Status200OK);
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
            ProjectRoleGranted granted => await ListAsync(granted, cancellationToken),
        };
    }

    private async ValueTask<IResult> ListAsync(ProjectRoleGranted granted, CancellationToken cancellationToken)
    {
        var members = await team.ListMembersAsync(granted.Project, cancellationToken);
        return members switch
        {
            IReadOnlyList<ProjectMemberInfo> items when granted.Role >= ProjectRole.Admin => await WithInvitesAsync(granted.Project.Id, items, cancellationToken),
            IReadOnlyList<ProjectMemberInfo> items => ProjectTeamHttp.Json(new ProjectMembersResponse(items, [])),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
    }

    private async ValueTask<IResult> WithInvitesAsync(string projectId, IReadOnlyList<ProjectMemberInfo> members, CancellationToken cancellationToken)
    {
        var invites = await team.ListPendingInvitesAsync(projectId, cancellationToken);
        return invites switch
        {
            IReadOnlyList<ProjectInviteInfo> pending => ProjectTeamHttp.Json(new ProjectMembersResponse(members, pending)),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
    }
}
