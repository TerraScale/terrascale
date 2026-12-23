using Microsoft.AspNetCore.Http.HttpResults;
using TerraScale.Dashboard.Pages.Transfers.Models;
using TerraScale.Dashboard.Pages.Transfers.Views;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Razor;

namespace TerraScale.Dashboard.Pages.Transfers.Endpoints;

internal static class TransferPages
{
    public static void Protect(HttpContext context)
    {
        DashboardResponses.ApplyFrameProtection(context);
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["Referrer-Policy"] = "same-origin";
    }

    public static RazorComponentResult<TransferReviewPage> Review(TransferPageModel model, int statusCode = StatusCodes.Status200OK) =>
        RazorResults.Page<TransferReviewPage>(DashboardResponses.Parameters((nameof(TransferReviewPage.Model), model)), statusCode);

    public static RazorComponentResult<TransferAccessPage> Access(TransferAccessModel model, int statusCode = StatusCodes.Status200OK) =>
        RazorResults.Page<TransferAccessPage>(DashboardResponses.Parameters((nameof(TransferAccessPage.Model), model)), statusCode);

    public static RazorComponentResult<TransferLinkPage> Link(TransferLinkModel model, int statusCode = StatusCodes.Status200OK) =>
        RazorResults.Page<TransferLinkPage>(DashboardResponses.Parameters((nameof(TransferLinkPage.Model), model)), statusCode);

    public static async ValueTask<IResult> LoadAsync(TerraScaleClient client, DashboardUser user, string transferId, CancellationToken cancellationToken, DashboardError? error = null, string? notice = null)
    {
        var transfer = await client.Projects.GetTransferAsync(transferId, cancellationToken);
        if (transfer is ApiFailure failure)
        {
            return Review(new TransferPageModel(user, transferId, null, null, false, NotFoundOr(failure)), StatusCodes.Status404NotFound);
        }

        var info = transfer switch
        {
            ProjectTransferInfo value => value,
            ApiFailure => null,
        };
        var incomingOpen = info is { Direction: "incoming", State: "pending" or "accepting" or "scheduled" };
        var review = incomingOpen
            ? await client.Projects.ReviewTransferAsync(transferId, cancellationToken) switch
            {
                ProjectTransferReview value => value,
                ApiFailure => null,
            }
            : null;
        var mfa = incomingOpen || info is { Direction: "outgoing" }
            ? await client.Auth.GetMfaStatusAsync(cancellationToken) switch
            {
                MfaStatus status => status.Enabled,
                ApiFailure => false,
            }
            : false;
        return Review(new TransferPageModel(user, transferId, review?.Transfer ?? info, review, mfa, error, notice), error?.StatusCode ?? StatusCodes.Status200OK);
    }

    public static DashboardError Reason(ApiFailure failure)
    {
        var mapped = DashboardErrorMapper.Map(failure);
        return failure.Message is { Length: > 0 } message && mapped.StatusCode is >= 400 and < 500 or StatusCodes.Status503ServiceUnavailable
            ? mapped with { Message = message }
            : mapped;
    }

    public static DashboardError NotFoundOr(ApiFailure failure) =>
        failure.Code == "transfer_not_found"
            ? new DashboardError("Transfer unavailable", "This transfer does not exist, or it was offered to a different account. Sign in with the address the offer was sent to.", StatusCodes.Status404NotFound, DashboardTones.Warn, failure.Code)
            : TransferPages.Reason(failure);
}

public sealed class TransferReviewPageEndpoint(DashboardSession session, DashboardSdkFactory sdk) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get(TransferRoutes.Review);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        TransferPages.Protect(HttpContext);
        var transferId = TransferRoutes.IdOf(DashboardUrls.Route(HttpContext, "transferId"));
        return await session.ResolveAsync(HttpContext, cancellationToken) switch
        {
            DashboardUser user when transferId.Length == 0 => TransferPages.Review(new TransferPageModel(user, transferId, null, null, false, MissingId()), StatusCodes.Status404NotFound),
            DashboardUser user => await TransferPages.LoadAsync(sdk.ForToken(HttpContext, user.Token), user, transferId, cancellationToken),
            DashboardAnonymous => Results.Redirect(DashboardUrls.LoginFor(DashboardUrls.CurrentPathAndQuery(HttpContext))),
            DashboardUnavailable unavailable => Results.Content(unavailable.Failure.Message, "text/plain", statusCode: StatusCodes.Status503ServiceUnavailable),
        };
    }

    internal static DashboardError MissingId() =>
        new("Transfer unavailable", "This link is incomplete. Open the full link from the email.", StatusCodes.Status404NotFound, DashboardTones.Warn, "transfer_not_found");
}

public sealed class TransferReviewSubmitEndpoint(DashboardSession session, DashboardSdkFactory sdk) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post(TransferRoutes.Review);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        TransferPages.Protect(HttpContext);
        var transferId = TransferRoutes.IdOf(DashboardUrls.Route(HttpContext, "transferId"));
        var form = await DashboardForm.ReadAsync(HttpContext, cancellationToken);
        return await session.ResolveAsync(HttpContext, cancellationToken) switch
        {
            DashboardUser user when transferId.Length == 0 => TransferPages.Review(new TransferPageModel(user, transferId, null, null, false, TransferReviewPageEndpoint.MissingId()), StatusCodes.Status404NotFound),
            DashboardUser user => await SubmitAsync(sdk.ForToken(HttpContext, user.Token), user, transferId, form, cancellationToken),
            DashboardAnonymous => Results.Redirect(DashboardUrls.LoginFor(TransferRoutes.ReviewUrl(transferId))),
            DashboardUnavailable unavailable => Results.Content(unavailable.Failure.Message, "text/plain", statusCode: StatusCodes.Status503ServiceUnavailable),
        };
    }

    private static async ValueTask<IResult> SubmitAsync(TerraScaleClient client, DashboardUser user, string transferId, DashboardForm form, CancellationToken cancellationToken)
    {
        switch (form[TransferRoutes.IntentField])
        {
            case "accept":
                var request = new AcceptProjectTransferRequest(
                    form["confirmName"].Trim(),
                    Optional(form["previousOwnerRole"]),
                    Optional(form["newName"]),
                    Optional(form["password"]),
                    Optional(form["code"]));
                return await client.Projects.AcceptTransferAsync(transferId, request, cancellationToken) switch
                {
                    ProjectTransferInfo accepted => await TransferPages.LoadAsync(client, user, transferId, cancellationToken, notice: Accepted(accepted)),
                    ApiFailure failure => await TransferPages.LoadAsync(client, user, transferId, cancellationToken, TransferPages.Reason(failure)),
                };
            case "decline":
                return await Ended(client, user, transferId, await client.Projects.DeclineTransferAsync(transferId, cancellationToken), "You declined the project. It stays with the sender.", cancellationToken);
            case "cancel":
                return await Ended(client, user, transferId, await client.Projects.CancelTransferAsync(transferId, cancellationToken), "The transfer is cancelled. The project stays yours.", cancellationToken);
        }

        return await TransferPages.LoadAsync(client, user, transferId, cancellationToken);
    }

    private static async ValueTask<IResult> Ended(TerraScaleClient client, DashboardUser user, string transferId, EndProjectTransferOutcome outcome, string notice, CancellationToken cancellationToken) =>
        outcome switch
        {
            ProjectTransferEnded { State: CancelSavedState } => await TransferPages.LoadAsync(client, user, transferId, cancellationToken, notice: CancelSavedNotice),
            ProjectTransferEnded => await TransferPages.LoadAsync(client, user, transferId, cancellationToken, notice: notice),
            ApiFailure failure => await TransferPages.LoadAsync(client, user, transferId, cancellationToken, TransferPages.Reason(failure)),
        };

    public const string CancelSavedState = "cancel_saved";

    public const string CancelSavedNotice = "Your cancellation is saved. The server that decides project ownership is unreachable right now; the cancellation reaches it before any switch, and the project stays yours.";

    private static string Accepted(ProjectTransferInfo accepted) =>
        accepted.SwitchAt is { } at
            ? $"Accepted. The project moves to your account on {TransferRoutes.When(at)}. {(accepted.Kind == "admin" ? "Support" : "The sender")} can still cancel until then."
            : "Accepted.";

    private static string? Optional(string value) => value.Trim() is { Length: > 0 } trimmed ? trimmed : null;
}

public sealed class TransferAccessPageEndpoint(DashboardSession session, DashboardSdkFactory sdk) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get(TransferRoutes.Access);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        TransferPages.Protect(HttpContext);
        var transferId = TransferRoutes.IdOf(DashboardUrls.Route(HttpContext, "transferId"));
        return await session.ResolveAsync(HttpContext, cancellationToken) switch
        {
            DashboardUser user => await LoadAsync(sdk.ForToken(HttpContext, user.Token), user, transferId, cancellationToken),
            DashboardAnonymous => Results.Redirect(DashboardUrls.LoginFor(DashboardUrls.CurrentPathAndQuery(HttpContext))),
            DashboardUnavailable unavailable => Results.Content(unavailable.Failure.Message, "text/plain", statusCode: StatusCodes.Status503ServiceUnavailable),
        };
    }

    internal static async ValueTask<IResult> LoadAsync(TerraScaleClient client, DashboardUser user, string transferId, CancellationToken cancellationToken, DashboardError? error = null, string? notice = null) =>
        transferId.Length == 0
            ? TransferPages.Access(new TransferAccessModel(user, transferId, null, TransferReviewPageEndpoint.MissingId()), StatusCodes.Status404NotFound)
            : await client.Projects.ListInheritedAccessAsync(transferId, cancellationToken) switch
            {
                InheritedAccessInfo access => TransferPages.Access(new TransferAccessModel(user, transferId, access, error, notice), error?.StatusCode ?? StatusCodes.Status200OK),
                ApiFailure failure => TransferPages.Access(new TransferAccessModel(user, transferId, null, TransferPages.NotFoundOr(failure)), StatusCodes.Status404NotFound),
            };
}

public sealed class TransferAccessSubmitEndpoint(DashboardSession session, DashboardSdkFactory sdk, TimeProvider time) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post(TransferRoutes.Access);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        TransferPages.Protect(HttpContext);
        var transferId = TransferRoutes.IdOf(DashboardUrls.Route(HttpContext, "transferId"));
        var form = await DashboardForm.ReadAsync(HttpContext, cancellationToken);
        return await session.ResolveAsync(HttpContext, cancellationToken) switch
        {
            DashboardUser user => await SubmitAsync(sdk.ForToken(HttpContext, user.Token), user, transferId, form, cancellationToken),
            DashboardAnonymous => Results.Redirect(DashboardUrls.LoginFor(TransferRoutes.AccessUrl(transferId))),
            DashboardUnavailable unavailable => Results.Content(unavailable.Failure.Message, "text/plain", statusCode: StatusCodes.Status503ServiceUnavailable),
        };
    }

    private async ValueTask<IResult> SubmitAsync(TerraScaleClient client, DashboardUser user, string transferId, DashboardForm form, CancellationToken cancellationToken)
    {
        var decision = form["decision"];
        DateTimeOffset? revokeAt = decision == InheritedAccessDecisions.RevokeLater && int.TryParse(form["days"], out var days) && days is >= 1 and <= 30
            ? time.GetUtcNow().AddDays(days)
            : null;
        var request = new ReviewInheritedAccessRequest(form["kind"], form["id"], decision, revokeAt);
        return await client.Projects.ReviewInheritedAccessAsync(transferId, request, cancellationToken) switch
        {
            InheritedAccessInfo => await TransferAccessPageEndpoint.LoadAsync(client, user, transferId, cancellationToken, notice: Saved(decision, revokeAt)),
            ApiFailure failure => await TransferAccessPageEndpoint.LoadAsync(client, user, transferId, cancellationToken, TransferPages.Reason(failure)),
        };
    }

    private static string Saved(string decision, DateTimeOffset? revokeAt) => decision switch
    {
        InheritedAccessDecisions.Revoke => "Revoked. Requests with that key now fail.",
        InheritedAccessDecisions.RevokeLater => $"The key stops working on {TransferRoutes.When(revokeAt)}.",
        string => "Kept.",
    };
}

public abstract class TransferLinkPageEndpoint : EndpointWithoutRequest<IResult>
{
    protected abstract string Kind { get; }

    public override void Configure()
    {
        Get(Kind == "block" ? TransferRoutes.BlockLink : TransferRoutes.CancelLink);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        TransferPages.Protect(HttpContext);
        var token = TransferRoutes.TokenOf(DashboardUrls.Query(HttpContext, TransferRoutes.TokenField));
        return ValueTask.FromResult<IResult>(token.Length == 0
            ? TransferPages.Link(new TransferLinkModel(Kind, token, false, null, MissingToken()), StatusCodes.Status400BadRequest)
            : TransferPages.Link(new TransferLinkModel(Kind, token, false, null, null)));
    }

    internal static DashboardError MissingToken() =>
        new("Link incomplete", "Open the full link from the email.", StatusCodes.Status400BadRequest, DashboardTones.Warn, "transfer_not_found");
}

public sealed class TransferCancelLinkPageEndpoint : TransferLinkPageEndpoint
{
    protected override string Kind => "cancel";
}

public sealed class TransferBlockLinkPageEndpoint : TransferLinkPageEndpoint
{
    protected override string Kind => "block";
}

public abstract class TransferLinkSubmitEndpoint(DashboardSdkFactory sdk) : EndpointWithoutRequest<IResult>
{
    protected abstract string Kind { get; }

    public override void Configure()
    {
        Post(Kind == "block" ? TransferRoutes.BlockLink : TransferRoutes.CancelLink);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        TransferPages.Protect(HttpContext);
        var kind = Kind;
        var form = await DashboardForm.ReadAsync(HttpContext, cancellationToken);
        var token = TransferRoutes.TokenOf(form[TransferRoutes.TokenField]);
        if (token.Length == 0)
        {
            return TransferPages.Link(new TransferLinkModel(kind, token, false, null, TransferLinkPageEndpoint.MissingToken()), StatusCodes.Status400BadRequest);
        }

        var projects = sdk.Anonymous(HttpContext).Projects;
        return kind == "block"
            ? await projects.BlockTransfersByLinkAsync(token, cancellationToken) switch
            {
                TransferBlockState => TransferPages.Link(new TransferLinkModel(kind, token, true, "Done. TerraScale will not send this address project offers any more. If you want offers again later, write to support@terrascale.tech.", null)),
                ApiFailure failure => TransferPages.Link(new TransferLinkModel(kind, token, false, null, Expired(failure)), StatusCodes.Status404NotFound),
            }
            : await projects.CancelTransferByLinkAsync(token, cancellationToken) switch
            {
                ProjectTransferEnded { State: TransferReviewSubmitEndpoint.CancelSavedState } => TransferPages.Link(new TransferLinkModel(kind, token, true, TransferReviewSubmitEndpoint.CancelSavedNotice, null)),
                ProjectTransferEnded { Cancelled: true } => TransferPages.Link(new TransferLinkModel(kind, token, true, "The transfer is cancelled. The project stays in your account. If you did not start it, change your password now.", null)),
                ProjectTransferEnded { State: "completed" } => TransferPages.Link(new TransferLinkModel(kind, token, false, null, Moved()), StatusCodes.Status409Conflict),
                ProjectTransferEnded => TransferPages.Link(new TransferLinkModel(kind, token, true, "This transfer had already ended, so there was nothing to cancel. The project stays in your account.", null)),
                ApiFailure failure => TransferPages.Link(new TransferLinkModel(kind, token, false, null, Expired(failure)), StatusCodes.Status404NotFound),
            };
    }

    private static DashboardError Moved() =>
        new("Project already moved", "The project has already moved to the new owner, so this link can no longer cancel the transfer. Only the new owner can give it back. If you did not agree to this move, write to support@terrascale.tech now.", StatusCodes.Status409Conflict, DashboardTones.Warn, "transfer_completed");

    private static DashboardError Expired(ApiFailure failure) =>
        failure.Code == "transfer_not_found"
            ? new DashboardError("Link not valid", "This link is not valid any more. Sign in to see your transfers.", StatusCodes.Status404NotFound, DashboardTones.Warn, failure.Code)
            : TransferPages.Reason(failure);
}

public sealed class TransferCancelLinkSubmitEndpoint(DashboardSdkFactory sdk) : TransferLinkSubmitEndpoint(sdk)
{
    protected override string Kind => "cancel";
}

public sealed class TransferBlockLinkSubmitEndpoint(DashboardSdkFactory sdk) : TransferLinkSubmitEndpoint(sdk)
{
    protected override string Kind => "block";
}
