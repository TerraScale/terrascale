using TerraScale.Endpoints;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Transfers;

public sealed class StartAdminTransferEndpoint(RequestAuth auth, AccountStepUp stepUp, TimeProvider timeProvider, SystemStore systemStore, ProjectRouter router)
    : Endpoint<AdminTransferRequest, IResult>
{
    public const int MinReasonLength = 20;
    public const int MaxReasonLength = 500;
    public const int MinProofLength = 8;
    public const int MaxProofLength = 500;

    public override void Configure()
    {
        Post("/admin/ownership-transfers");
        AuthenticateInHandler();
        Tags(TransferHttp.Tag);
        Summary("Start a support transfer of a project");
        Description(
            "For the verified platform owner only. Offers a customer's project to another account when its owner cannot, for example after leaving a company, losing access, or to reverse a wrongful transfer. " +
            $"reason ({MinReasonLength}-{MaxReasonLength} characters) is shown to both sides; proof ({MinProofLength}-{MaxProofLength} characters) is a reference to the evidence, such as a support case, and is kept in the audit log only. " +
            "The receiver must accept. The move happens 72 hours after acceptance, and the current owner cannot cancel it; only this platform owner can. keepPlanOverride keeps a complimentary plan on the project. " +
            AccountStepUpHttp.Summary);
        Produces<TransferView>(StatusCodes.Status201Created);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(AdminTransferRequest request, CancellationToken cancellationToken) =>
        AccountStepUpHttp.WithStepUpAsync(
            auth,
            stepUp,
            timeProvider,
            HttpContext,
            new AccountStepUpRequest(request.Password, request.Code),
            user => StartAsync(user, request, cancellationToken),
            cancellationToken);

    private async ValueTask<IResult> StartAsync(AuthenticatedUser user, AdminTransferRequest request, CancellationToken cancellationToken)
    {
        if (await ProjectPlanAccess.AuthorizeOwnerAsync(auth, systemStore, HttpContext, cancellationToken) is AccessDenied denied)
        {
            return OwnerSessionAccess.Denied(denied);
        }

        if (request.ProjectId is not { Length: > 0 } projectId || request.ToEmail is not { Length: > 0 } toEmail)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", "projectId and toEmail are required.");
        }

        var reason = request.Reason?.Trim() ?? string.Empty;
        var proof = request.Proof?.Trim() ?? string.Empty;
        if (reason.Length is < MinReasonLength or > MaxReasonLength || reason.Any(char.IsControl))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", $"reason must be {MinReasonLength}-{MaxReasonLength} characters of plain text.");
        }

        if (proof.Length is < MinProofLength or > MaxProofLength || proof.Any(char.IsControl))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", $"proof must be {MinProofLength}-{MaxProofLength} characters, such as a support case reference.");
        }

        var reply = await router.RunAsync(
            TransferHttp.Command(
                ProjectAuthorityKinds.AdminTransfer,
                user,
                projectId,
                payload: new TransferCreatePayload(toEmail, request.PreviousOwnerRole ?? PreviousOwnerRoles.Leave, null, reason, proof, request.KeepPlanOverride)),
            cancellationToken);
        return ProjectRouter.ToResult(HttpContext, reply);
    }
}

public sealed class CancelAdminTransferEndpoint(RequestAuth auth, SystemStore systemStore, ProjectRouter router) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post("/admin/ownership-transfers/{transferId}/cancel");
        AuthenticateInHandler();
        Tags(TransferHttp.Tag);
        Summary("Cancel any project transfer");
        Description("For the verified platform owner only. Cancels an open transfer, including a support transfer, before the project moves.");
        Produces<TransferCancelled>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        await ProjectPlanAccess.AuthorizeOwnerAsync(auth, systemStore, HttpContext, cancellationToken) switch
        {
            AccessDenied denied => OwnerSessionAccess.Denied(denied),
            OwnerSessionGranted granted => ProjectRouter.ToResult(
                HttpContext,
                await router.RunAsync(TransferHttp.Command(ProjectAuthorityKinds.AdminCancelTransfer, granted.User, transferId: TransferHttp.RouteId(HttpContext)), cancellationToken)),
        };
}
