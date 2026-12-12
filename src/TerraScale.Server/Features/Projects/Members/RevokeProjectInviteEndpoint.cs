using TerraScale.Endpoints;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Members;

public sealed class RevokeProjectInviteEndpoint(RequestAuth auth, ProjectTeamStore team, BillingStore billingStore, AuditStore audit) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/projects/{projectId}/invites/{inviteId}");
        AuthenticateInHandler();
        Tags(ProjectTeamHttp.Tag);
        Summary("Revoke project invite");
        Description("Revokes a pending invite so its token can no longer be accepted. Requires the user session of the project owner or an admin; only the owner can revoke admin invites.");
        Produces<DeletedResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var projectId = ProjectTeamHttp.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeUserRoleAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => ProjectTeamHttp.Denied(denied),
            ProjectRoleGranted granted => await RevokeAsync(granted, ProjectTeamHttp.RouteValue(HttpContext, "inviteId"), cancellationToken),
        };
    }

    private async ValueTask<IResult> RevokeAsync(ProjectRoleGranted granted, string inviteId, CancellationToken cancellationToken)
    {
        await using var lease = await billingStore.AcquireOwnerQuotaGateAsync(granted.Project.OwnerId, cancellationToken);
        var invite = await team.GetPendingInviteAsync(granted.Project.Id, inviteId, cancellationToken);
        return invite switch
        {
            ProjectInviteInfo pending when pending.Role == ProjectRoles.Admin && granted.Role != ProjectRole.Owner =>
                ProjectTeamHttp.InsufficientRole("Only the project owner can revoke admin invites."),
            ProjectInviteInfo pending => await DeleteAsync(pending, cancellationToken),
            SystemNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "invite_not_found", nf.Message),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
    }

    private async ValueTask<IResult> DeleteAsync(ProjectInviteInfo invite, CancellationToken cancellationToken)
    {
        var removed = await team.RevokeInviteAsync(invite, cancellationToken);
        return removed switch
        {
            bool => await CompleteAsync(invite),
            SystemNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "invite_not_found", nf.Message),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
    }

    private async ValueTask<IResult> CompleteAsync(ProjectInviteInfo invite)
    {
        await audit.RecordAsync(
            HttpContext,
            invite.ProjectId,
            AuditActions.InviteRevoked,
            AuditTargets.Invite,
            invite.Id,
            AuditStore.Details(("email", invite.Email), ("role", invite.Role)));
        return ProjectTeamHttp.Json(new DeletedResponse(invite.Id));
    }
}
