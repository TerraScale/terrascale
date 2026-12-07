using TerraScale.Endpoints;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Members;

public sealed class AcceptProjectInviteEndpoint(RequestAuth auth, ProjectTeamStore team, AuditStore audit)
    : Endpoint<AcceptProjectInviteRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/invites/accept");
        AuthenticateInHandler();
        Tags(ProjectTeamHttp.Tag);
        Summary("Accept project invite");
        Description("Joins the project with the invite's role. The invite must be unused and unexpired, and the signed-in user's email must match the invited email. The project owner's member seat quota is re-checked under the owner's gate, so an invite left over from a plan downgrade returns 402 plan_limit_exceeded. Requires a user session; API keys are rejected.");
        Produces<AcceptedProjectInviteResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status402PaymentRequired);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override async ValueTask<IResult> HandleAsync(AcceptProjectInviteRequest request, CancellationToken cancellationToken)
    {
        var caller = await auth.ResolveCallerAsync(HttpContext, cancellationToken);
        return caller switch
        {
            AuthenticatedUser user => await AcceptAsync(user, request.Token, cancellationToken),
            AuthenticatedApiKey => RequestAuth.ErrorResult(
                StatusCodes.Status403Forbidden,
                "owner_session_required",
                "Accepting an invite requires the invited user's session; project API keys are not accepted."),
            UnauthorizedCaller u => RequestAuth.ErrorResult(StatusCodes.Status401Unauthorized, "unauthorized", u.Reason),
        };
    }

    private async ValueTask<IResult> AcceptAsync(AuthenticatedUser user, string? token, CancellationToken cancellationToken)
    {
        var accepted = await team.AcceptInviteAsync(user, token, cancellationToken);
        return accepted switch
        {
            AcceptedProjectInviteResponse joined => await CompleteAsync(user, joined),
            SystemNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "invite_not_found", nf.Message),
            InviteEmailMismatch mismatch => RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, "invite_email_mismatch", mismatch.Message),
            SystemConflict c => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "conflict", c.Message),
            PlanLimitExceeded exceeded => PlanQuotaHttp.Exceeded(exceeded),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
    }

    private async ValueTask<IResult> CompleteAsync(AuthenticatedUser user, AcceptedProjectInviteResponse joined)
    {
        RequestAuth.MarkAuthorizedProject(HttpContext, joined.ProjectId);
        await audit.RecordAsync(
            HttpContext,
            joined.ProjectId,
            AuditActions.MemberJoined,
            AuditTargets.Member,
            user.UserId,
            AuditStore.Details(("email", user.Email), ("role", joined.Role)));
        return ProjectTeamHttp.Json(joined);
    }
}
