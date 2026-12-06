using TerraScale.Endpoints;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;
using TerraScale.Server.Infrastructure.Mail;

namespace TerraScale.Server.Features.Projects.Members;

public sealed class InviteProjectMemberEndpoint(
    RequestAuth auth,
    ProjectTeamStore team,
    AuditStore audit,
    ServerConfig config,
    AuthMailContent mailContent,
    MailOutbox mailOutbox)
    : Endpoint<InviteProjectMemberRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/members/invite");
        AuthenticateInHandler();
        Tags(ProjectTeamHttp.Tag);
        Summary("Invite project member");
        Description("Creates a 7-day invite for an email address with role admin, member or viewer and returns the one-time invite token and accept URL. Requires the user session of the project owner or an admin; only the owner can invite admins. Re-inviting an email replaces its pending invite.");
        Produces<CreatedProjectInviteResponse>(StatusCodes.Status201Created);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override async ValueTask<IResult> HandleAsync(InviteProjectMemberRequest request, CancellationToken cancellationToken)
    {
        var projectId = ProjectTeamHttp.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeUserRoleAsync(HttpContext, projectId, ProjectRole.Admin, cancellationToken);
        return access switch
        {
            AccessDenied denied => ProjectTeamHttp.Denied(denied),
            ProjectRoleGranted granted => await InviteAsync(granted, request, cancellationToken),
        };
    }

    private async ValueTask<IResult> InviteAsync(ProjectRoleGranted granted, InviteProjectMemberRequest request, CancellationToken cancellationToken)
    {
        var role = ProjectRoles.ParseAssignable(request.Role);
        if (role == ProjectRole.None)
        {
            return ProjectTeamHttp.InvalidRole();
        }

        if (role == ProjectRole.Admin && granted.Role != ProjectRole.Owner)
        {
            return ProjectTeamHttp.InsufficientRole("Only the project owner can invite admins.");
        }

        var created = await team.CreateInviteAsync(granted.Project, request.Email, role, granted.User.Email, cancellationToken);
        return created switch
        {
            CreatedProjectInvite invite => await CompleteAsync(granted, invite, cancellationToken),
            SystemConflict c => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "conflict", c.Message),
            SystemValidation v => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", v.Message),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
    }

    private async ValueTask<IResult> CompleteAsync(ProjectRoleGranted granted, CreatedProjectInvite created, CancellationToken cancellationToken)
    {
        await audit.RecordAsync(
            HttpContext,
            granted.Project.Id,
            AuditActions.MemberInvited,
            AuditTargets.Invite,
            created.Invite.Id,
            AuditStore.Details(("email", created.Invite.Email), ("role", created.Invite.Role)));
        var acceptUrl = $"{config.PublicUrl.TrimEnd('/')}/invites/accept?token={Uri.EscapeDataString(created.Token)}";
        if (mailOutbox.IsConfigured)
        {
            var mail = await mailContent.ProjectInviteAsync(
                created.Invite.Email,
                granted.Project.Name,
                granted.User.Email,
                created.Invite.Role,
                acceptUrl,
                cancellationToken);
            _ = mailOutbox.TryEnqueue(mail);
        }

        return ProjectTeamHttp.Json(new CreatedProjectInviteResponse(created.Invite, created.Token, acceptUrl), StatusCodes.Status201Created);
    }
}
