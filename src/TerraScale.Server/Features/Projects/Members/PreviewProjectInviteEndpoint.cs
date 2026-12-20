using TerraScale.Endpoints;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Members;

public sealed class PreviewProjectInviteEndpoint(RequestAuth auth, ProjectTeamStore team)
    : Endpoint<AcceptProjectInviteRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/invites/preview");
        AuthenticateInHandler();
        Tags(ProjectTeamHttp.Tag);
        Summary("Preview project invite");
        Description("Returns the project name, offered role and expiry for an unused, unexpired invitation. The signed-in user's email must match the invite. Previewing does not accept or consume the invitation. Requires a user session.");
        Produces<ProjectInvitePreview>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status402PaymentRequired);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override async ValueTask<IResult> HandleAsync(AcceptProjectInviteRequest request, CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        var caller = await auth.ResolveCallerAsync(HttpContext, cancellationToken);
        return caller switch
        {
            AuthenticatedUser user => await PreviewAsync(user, request.Token, cancellationToken),
            AuthenticatedApiKey => RequestAuth.ErrorResult(
                StatusCodes.Status403Forbidden,
                "owner_session_required",
                "Previewing an invite requires the invited user's session. Sign in to review the invitation."),
            UnauthorizedCaller u => RequestAuth.ErrorResult(StatusCodes.Status401Unauthorized, "unauthorized", u.Reason),
        };
    }

    private async ValueTask<IResult> PreviewAsync(AuthenticatedUser user, string? token, CancellationToken cancellationToken) =>
        await team.PreviewInviteAsync(user, token, cancellationToken) switch
        {
            ProjectInvitePreview preview => ProjectTeamHttp.Json(preview),
            SystemNotFound missing => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "invite_not_found", missing.Message),
            InviteEmailMismatch mismatch => RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, "invite_email_mismatch", mismatch.Message),
            PlanLimitExceeded exceeded => PlanQuotaHttp.Exceeded(exceeded),
            SystemConflict conflict => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "conflict", conflict.Message),
            SystemStorageError storage => RequestAuth.StorageErrorResult(storage.Message),
        };
}
