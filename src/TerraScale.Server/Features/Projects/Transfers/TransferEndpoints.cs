using System.Text.Json;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Transfers;

public sealed record StartTransferRequest(
    string? ProjectId,
    string? ToEmail,
    string? ConfirmName,
    string? PreviousOwnerRole = null,
    string? Note = null,
    string? Password = null,
    string? Code = null);

public readonly record struct RecipientEmail(string? Email);

public readonly union RecipientEmailOutcome(RecipientEmail, SystemStorageError);

internal static class TransferHttp
{
    public const string Tag = "Projects";
    public const string Root = "/ownership-transfers";

    public static async ValueTask<RecipientEmailOutcome> VerifiedEmailAsync(AuthStore authStore, string userId, CancellationToken cancellationToken) =>
        await authStore.GetUserByIdAsync(userId, cancellationToken) switch
        {
            UserInfo { EmailVerified: true } user => new RecipientEmail(AccountRules.NormalizeEmail(user.Email)),
            UserInfo or UserNotFound => new RecipientEmail(null),
            SystemStorageError s => s,
        };

    public static ProjectAuthorityCommand Command(string kind, AuthenticatedUser user, string? projectId = null, string? transferId = null, bool secondFactor = false, object? payload = null) =>
        new(
            kind,
            string.Empty,
            user.UserId,
            user.Email,
            projectId,
            transferId,
            secondFactor,
            payload is null ? null : JsonSerializer.SerializeToElement(payload, payload.GetType(), ServerJson.Options));

    public static ProjectAuthorityCommand Anonymous(string kind, object payload) =>
        new(kind, string.Empty, string.Empty, string.Empty, Payload: JsonSerializer.SerializeToElement(payload, payload.GetType(), ServerJson.Options));

    public static async ValueTask<bool> SecondFactorAsync(AccountStepUp stepUp, HttpContext context, string userId, CancellationToken cancellationToken) =>
        await stepUp.RequirementsAsync(userId, RequestAuth.ExtractToken(context), cancellationToken) switch
        {
            AccountStepUpRequirements { CodeRequired: true } => true,
            AccountStepUpRequirements => false,
            UserNotFound => false,
            SystemStorageError => false,
        };

    public static IResult NotFound() =>
        RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "transfer_not_found", "Transfer not found.");

    public static string RouteId(HttpContext context) => context.Request.RouteValues["transferId"]?.ToString() ?? string.Empty;
}

public sealed class StartTransferEndpoint(RequestAuth auth, AccountStepUp stepUp, TimeProvider timeProvider, SystemStore systemStore, ProjectRouter router)
    : Endpoint<StartTransferRequest, IResult>
{
    public override void Configure()
    {
        Post(TransferHttp.Root);
        AuthenticateInHandler();
        Tags(TransferHttp.Tag);
        Summary("Offer a project to another account");
        Description(
            "Offers the project to the account with the given email address. Only the project owner can do this. Nothing changes until the receiver accepts; " +
            "the project then moves after a hold of 24 hours, or about a minute when the owner confirmed with a second factor and made no change to their account in the last 7 days. " +
            "confirmName must repeat the project name. previousOwnerRole is leave (default), admin, member or viewer. note is optional plain text of up to 140 characters without links or email addresses. " +
            AccountStepUpHttp.Summary);
        Produces<TransferView>(StatusCodes.Status201Created);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status402PaymentRequired);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status429TooManyRequests);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(StartTransferRequest request, CancellationToken cancellationToken) =>
        AccountStepUpHttp.WithStepUpAsync(
            auth,
            stepUp,
            timeProvider,
            HttpContext,
            new AccountStepUpRequest(request.Password, request.Code),
            user => StartAsync(user, request, cancellationToken),
            cancellationToken);

    private async ValueTask<IResult> StartAsync(AuthenticatedUser user, StartTransferRequest request, CancellationToken cancellationToken)
    {
        if (request.ProjectId is not { Length: > 0 } projectId || request.ToEmail is not { Length: > 0 } toEmail)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", "projectId and toEmail are required.");
        }

        switch (await systemStore.GetProjectAsync(projectId, cancellationToken))
        {
            case ProjectInfo project when !string.Equals(project.OwnerId, user.UserId, StringComparison.Ordinal):
                return RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, "forbidden", "Only the project owner can transfer it.");
            case ProjectInfo project when !string.Equals(request.ConfirmName?.Trim(), project.Name, StringComparison.Ordinal):
                return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "confirm_name_mismatch", $"Type the project name '{project.Name}' to confirm.");
            case ProjectInfo:
                break;
            case SystemNotFound nf:
                return RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "project_not_found", nf.Message);
            case SystemStorageError s:
                return RequestAuth.StorageErrorResult(s.Message);
        }

        var secondFactor = await TransferHttp.SecondFactorAsync(stepUp, HttpContext, user.UserId, cancellationToken);
        var reply = await router.RunAsync(
            TransferHttp.Command(
                ProjectAuthorityKinds.CreateTransfer,
                user,
                projectId,
                secondFactor: secondFactor,
                payload: new TransferCreatePayload(toEmail, request.PreviousOwnerRole ?? PreviousOwnerRoles.Leave, request.Note)),
            cancellationToken);
        return ProjectRouter.ToResult(HttpContext, reply);
    }
}

public sealed class ListTransfersEndpoint(RequestAuth auth, AuthStore authStore, TransferStore store, TimeProvider time) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get(TransferHttp.Root);
        AuthenticateInHandler();
        Tags(TransferHttp.Tag);
        Summary("List project transfers");
        Description("Lists the transfers offered to the signed-in user's email address (incoming) and the ones they started (outgoing). Requires a user session.");
        Produces<TransferListResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        AccountAccess.WithUserAsync(auth, HttpContext, user => ListAsync(user, cancellationToken), cancellationToken);

    private async ValueTask<IResult> ListAsync(AuthenticatedUser user, CancellationToken cancellationToken)
    {
        var verified = await TransferHttp.VerifiedEmailAsync(authStore, user.UserId, cancellationToken);
        if (verified is SystemStorageError verifyFailure)
        {
            return RequestAuth.StorageErrorResult(verifyFailure.Message);
        }

        var incoming = verified is RecipientEmail { Email: { } email }
            ? await store.ListToEmailAsync(email, cancellationToken)
            : (TransferListOutcome)(IReadOnlyList<ProjectTransfer>)[];
        var outgoing = await store.ListFromUserAsync(user.UserId, cancellationToken);
        return (incoming, outgoing) switch
        {
            (IReadOnlyList<ProjectTransfer> inbox, IReadOnlyList<ProjectTransfer> sent) => Results.Json(
                new TransferListResponse(
                    inbox.Select(transfer => TransferService.ToView(Shown(transfer), user.UserId, outgoing: false)).ToArray(),
                    sent.Select(transfer => TransferService.ToView(Shown(transfer), user.UserId, outgoing: true)).ToArray()),
                ServerJson.Options),
            (SystemStorageError s, _) => RequestAuth.StorageErrorResult(s.Message),
            (_, SystemStorageError s) => RequestAuth.StorageErrorResult(s.Message),
        };
    }

    private ProjectTransfer Shown(ProjectTransfer transfer) =>
        transfer is { State: TransferStates.Pending } && transfer.ExpiresAt <= time.GetUtcNow() ? transfer with { State = TransferStates.Expired } : transfer;
}

public sealed class GetTransferEndpoint(RequestAuth auth, AuthStore authStore, TransferStore store) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get(TransferHttp.Root + "/{transferId}");
        AuthenticateInHandler();
        Tags(TransferHttp.Tag);
        Summary("Get a project transfer");
        Description("Returns the transfer to its sender and to its receiver. Anyone else gets 404. Requires a user session.");
        Produces<TransferView>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        AccountAccess.WithUserAsync(auth, HttpContext, user => GetAsync(user, cancellationToken), cancellationToken);

    private async ValueTask<IResult> GetAsync(AuthenticatedUser user, CancellationToken cancellationToken) =>
        await TransferHttp.VerifiedEmailAsync(authStore, user.UserId, cancellationToken) switch
        {
            RecipientEmail verified => await GetAsync(user, verified.Email, cancellationToken),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };

    private async ValueTask<IResult> GetAsync(AuthenticatedUser user, string? verifiedEmail, CancellationToken cancellationToken) =>
        await store.GetAsync(TransferHttp.RouteId(HttpContext), cancellationToken) switch
        {
            ProjectTransfer transfer when TransferService.IsRecipient(transfer, verifiedEmail) => Results.Json(TransferService.ToView(transfer, user.UserId, outgoing: false), ServerJson.Options),
            ProjectTransfer transfer when string.Equals(transfer.FromUserId, user.UserId, StringComparison.Ordinal) => Results.Json(TransferService.ToView(transfer, user.UserId, outgoing: true), ServerJson.Options),
            ProjectTransfer => TransferHttp.NotFound(),
            TransferNotFound => TransferHttp.NotFound(),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
}

public sealed class ReviewTransferEndpoint(RequestAuth auth, AuthStore authStore, TransferStore store, TransferReviewBuilder reviews) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get(TransferHttp.Root + "/{transferId}/review");
        AuthenticateInHandler();
        Tags(TransferHttp.Tag);
        Summary("Review a project offered to you");
        Description(
            "For the receiver of an open transfer: what the project contains, what it means for your plan, and whether it fits. " +
            "Before you accept, members, invites and keys are counts only, without names or email addresses; after you accept, details lists them. " +
            "Anyone else gets 404. A closed transfer gets 409 transfer_closed. Requires a user session.");
        Produces<TransferReview>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        AccountAccess.WithUserAsync(auth, HttpContext, user => ReviewAsync(user, cancellationToken), cancellationToken);

    private async ValueTask<IResult> ReviewAsync(AuthenticatedUser user, CancellationToken cancellationToken) =>
        await TransferHttp.VerifiedEmailAsync(authStore, user.UserId, cancellationToken) switch
        {
            RecipientEmail verified => await ReviewAsync(user, verified.Email, cancellationToken),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };

    private async ValueTask<IResult> ReviewAsync(AuthenticatedUser user, string? verifiedEmail, CancellationToken cancellationToken) =>
        await store.GetAsync(TransferHttp.RouteId(HttpContext), cancellationToken) switch
        {
            ProjectTransfer transfer when TransferService.IsRecipient(transfer, verifiedEmail) && transfer.IsOpen => await BuildAsync(transfer, user, cancellationToken),
            ProjectTransfer transfer when TransferService.IsRecipient(transfer, verifiedEmail) =>
                RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "transfer_closed", $"This transfer is already {transfer.State}."),
            ProjectTransfer => TransferHttp.NotFound(),
            TransferNotFound => TransferHttp.NotFound(),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };

    private async ValueTask<IResult> BuildAsync(ProjectTransfer transfer, AuthenticatedUser user, CancellationToken cancellationToken) =>
        await reviews.BuildAsync(transfer, user.UserId, cancellationToken) switch
        {
            TransferReview review => Results.Json(review, ServerJson.Options),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
}

public sealed class AcceptTransferEndpoint(RequestAuth auth, AccountStepUp stepUp, TimeProvider timeProvider, ProjectRouter router)
    : Endpoint<AcceptTransferRequest, IResult>
{
    public override void Configure()
    {
        Post(TransferHttp.Root + "/{transferId}/accept");
        AuthenticateInHandler();
        Tags(TransferHttp.Tag);
        Summary("Accept a project transfer");
        Description(
            "Accepts an offer made to the signed-in user's verified email address. confirmName must repeat the project name. newName is required when the receiver already has a project with that name. " +
            "previousOwnerRole may change what the sender becomes in the project. The project moves at switchAt in the answer. " + AccountStepUpHttp.Summary);
        Produces<TransferView>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status402PaymentRequired);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(AcceptTransferRequest request, CancellationToken cancellationToken) =>
        AccountStepUpHttp.WithStepUpAsync(
            auth,
            stepUp,
            timeProvider,
            HttpContext,
            new AccountStepUpRequest(request.Password, request.Code),
            async user => ProjectRouter.ToResult(
                HttpContext,
                await router.RunAsync(
                    TransferHttp.Command(
                        ProjectAuthorityKinds.AcceptTransfer,
                        user,
                        transferId: TransferHttp.RouteId(HttpContext),
                        payload: new TransferAcceptPayload(request.ConfirmName ?? string.Empty, request.PreviousOwnerRole, request.NewName)),
                    cancellationToken)),
            cancellationToken);
}

public sealed class DeclineTransferEndpoint(RequestAuth auth, ProjectRouter router) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post(TransferHttp.Root + "/{transferId}/decline");
        AuthenticateInHandler();
        Tags(TransferHttp.Tag);
        Summary("Decline a project transfer");
        Description("Declines an offer made to the signed-in user's email address. Requires a user session.");
        Produces<TransferCancelled>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        AccountAccess.WithUserAsync(
            auth,
            HttpContext,
            async user => ProjectRouter.ToResult(
                HttpContext,
                await router.RunAsync(TransferHttp.Command(ProjectAuthorityKinds.DeclineTransfer, user, transferId: TransferHttp.RouteId(HttpContext)), cancellationToken)),
            cancellationToken);
}

public sealed class CancelTransferEndpoint(RequestAuth auth, ProjectRouter router) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post(TransferHttp.Root + "/{transferId}/cancel");
        AuthenticateInHandler();
        Tags(TransferHttp.Tag);
        Summary("Cancel a project transfer");
        Description("Cancels a transfer the signed-in user started, at any time before the switch. Requires a user session; no second factor is needed to cancel. When the server that decides ownership is unreachable, the cancellation is saved on the server that got it and answers 202 with state cancel_saved; it reaches the deciding server before any switch.");
        Produces<TransferCancelled>(StatusCodes.Status200OK);
        Produces<TransferCancelSaved>(StatusCodes.Status202Accepted);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        AccountAccess.WithUserAsync(
            auth,
            HttpContext,
            async user => ProjectRouter.ToResult(
                HttpContext,
                await router.RunAsync(TransferHttp.Command(ProjectAuthorityKinds.CancelTransfer, user, transferId: TransferHttp.RouteId(HttpContext)), cancellationToken)),
            cancellationToken);
}

public sealed class CancelTransferByLinkEndpoint(ProjectRouter router) : Endpoint<CancelTransferByTokenRequest, IResult>
{
    public override void Configure()
    {
        Post(TransferHttp.Root + "/cancel-link");
        AllowAnonymous();
        Tags(TransferHttp.Tag);
        Summary("Cancel a project transfer from the mail link");
        Description("Cancels the transfer named by the token in the sender's mail, without signing in, at any time before the switch.");
        Produces<TransferCancelled>(StatusCodes.Status200OK);
        Produces<TransferCancelSaved>(StatusCodes.Status202Accepted);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    public override async ValueTask<IResult> HandleAsync(CancelTransferByTokenRequest request, CancellationToken cancellationToken) =>
        request.Token is { Length: > 0 } token
            ? ProjectRouter.ToResult(HttpContext, await router.RunAsync(TransferHttp.Anonymous(ProjectAuthorityKinds.CancelByToken, new TransferTokenPayload(token)), cancellationToken))
            : RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", "token is required.");
}

public sealed class BlockTransfersByLinkEndpoint(ProjectRouter router) : Endpoint<BlockTransfersRequest, IResult>
{
    public override void Configure()
    {
        Post(TransferHttp.Root + "/block-link");
        AllowAnonymous();
        Tags(TransferHttp.Tag);
        Summary("Block project offers to an email address");
        Description("Blocks every further project offer to the address that received the mail with this token, and declines the offer in that mail. The owner of the address can lift the block after signing in.");
        Produces<TransferCancelled>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    public override async ValueTask<IResult> HandleAsync(BlockTransfersRequest request, CancellationToken cancellationToken) =>
        request.Token is { Length: > 0 } token
            ? ProjectRouter.ToResult(HttpContext, await router.RunAsync(TransferHttp.Anonymous(ProjectAuthorityKinds.BlockByToken, new TransferTokenPayload(token)), cancellationToken))
            : RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", "token is required.");
}

public sealed class UnblockTransfersEndpoint(RequestAuth auth, ProjectRouter router) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete(TransferHttp.Root + "/block");
        AuthenticateInHandler();
        Tags(TransferHttp.Tag);
        Summary("Allow project offers again");
        Description("Lifts a block on project offers to the signed-in user's email address. Requires a user session.");
        Produces<DeletedResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        AccountAccess.WithUserAsync(
            auth,
            HttpContext,
            async user => ProjectRouter.ToResult(HttpContext, await router.RunAsync(TransferHttp.Command(ProjectAuthorityKinds.UnblockEmail, user), cancellationToken)),
            cancellationToken);
}
