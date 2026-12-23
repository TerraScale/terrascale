using Microsoft.AspNetCore.Http.HttpResults;
using TerraScale.Dashboard.Pages.Team.Models;
using TerraScale.Dashboard.Pages.Team.ViewModels;
using TerraScale.Dashboard.Pages.Team.Views;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Razor;

namespace TerraScale.Dashboard.Pages.Team.Endpoints;

internal static class AcceptInviteRenderer
{
    public static RazorComponentResult<AcceptInvitePage> Page(AcceptInviteModel model, int statusCode = StatusCodes.Status200OK) =>
        RazorResults.Page<AcceptInvitePage>(
            DashboardResponses.Parameters((nameof(AcceptInvitePage.Model), model)),
            statusCode);

    public static void Protect(HttpContext context)
    {
        DashboardResponses.ApplyFrameProtection(context);
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["Referrer-Policy"] = "strict-origin";
    }

    public static async ValueTask<IResult> PreviewAsync(
        TerraScaleClient client,
        DashboardUser user,
        string token,
        CancellationToken cancellationToken,
        InviteAcceptFailed? acceptFailure = null) =>
        await client.Projects.PreviewInviteAsync(token, cancellationToken) switch
        {
            ProjectInvitePreview preview => Page(new AcceptInviteModel(user, token, preview, acceptFailure?.Error), acceptFailure?.StatusCode ?? StatusCodes.Status200OK),
            ApiFailure failure => FailedPreview(user, token, PreviewError(failure)),
        };

    private static RazorComponentResult<AcceptInvitePage> FailedPreview(DashboardUser user, string token, DashboardError error) =>
        Page(new AcceptInviteModel(user, token, null, error), error.StatusCode);

    private static DashboardError PreviewError(ApiFailure failure) =>
        failure.Code == ApiErrorCodes.InviteEmailMismatch
            ? new DashboardError("This invitation is for another address", "Sign in with the email address that received it.", StatusCodes.Status403Forbidden, DashboardTones.Warn, failure.Code)
            : failure.Code == ApiErrorCodes.InviteNotFound
            ? new DashboardError("This invitation no longer works", "It was already used, withdrawn or has ended. Ask the person who invited you to send a new one.", StatusCodes.Status404NotFound, DashboardTones.Warn, failure.Code)
            : DashboardErrorMapper.Map(failure);
}

public sealed class AcceptInvitePageEndpoint(DashboardSession session, DashboardSdkFactory sdk) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get(TeamRoutes.AcceptInviteRoute);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        AcceptInviteRenderer.Protect(HttpContext);
        var token = TeamRoutes.TokenOf(DashboardUrls.Query(HttpContext, TeamRoutes.TokenField));
        if (token.Length == 0)
        {
            return AcceptInviteRenderer.Page(new AcceptInviteModel(null, string.Empty, null, TeamRoutes.MissingTokenError()), StatusCodes.Status400BadRequest);
        }

        return await session.ResolveAsync(HttpContext, cancellationToken) switch
        {
            DashboardUser user => await AcceptInviteRenderer.PreviewAsync(sdk.ForToken(HttpContext, user.Token), user, token, cancellationToken),
            DashboardAnonymous => Results.Redirect(DashboardUrls.LoginFor(TeamRoutes.AcceptInviteReturnPath(token))),
            DashboardUnavailable unavailable => AcceptInviteRenderer.Page(new AcceptInviteModel(null, string.Empty, null, DashboardErrorMapper.Map(unavailable.Failure)), StatusCodes.Status503ServiceUnavailable),
        };
    }
}

public sealed class AcceptInviteSubmitEndpoint(DashboardSession session, DashboardSdkFactory sdk) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post(TeamRoutes.AcceptInviteRoute);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        AcceptInviteRenderer.Protect(HttpContext);
        var form = await DashboardForm.ReadAsync(HttpContext, cancellationToken);
        var token = TeamRoutes.TokenOf(form[TeamRoutes.TokenField]);
        if (token.Length == 0)
        {
            return AcceptInviteRenderer.Page(new AcceptInviteModel(null, string.Empty, null, TeamRoutes.MissingTokenError()), StatusCodes.Status400BadRequest);
        }

        return await session.ResolveAsync(HttpContext, cancellationToken) switch
        {
            DashboardUser user => await AcceptAsync(user, token, cancellationToken),
            DashboardAnonymous => Results.Redirect(DashboardUrls.LoginFor(TeamRoutes.AcceptInviteReturnPath(token))),
            DashboardUnavailable unavailable => AcceptInviteRenderer.Page(new AcceptInviteModel(null, string.Empty, null, DashboardErrorMapper.Map(unavailable.Failure)), StatusCodes.Status503ServiceUnavailable),
        };
    }

    private async ValueTask<IResult> AcceptAsync(DashboardUser user, string token, CancellationToken cancellationToken) =>
        await TeamViewModel.AcceptInviteAsync(sdk.ForToken(HttpContext, user.Token), token, cancellationToken) switch
        {
            InviteAccepted accepted => Joined(accepted),
            InviteAcceptFailed failed => await AcceptInviteRenderer.PreviewAsync(sdk.ForToken(HttpContext, user.Token), user, token, cancellationToken, failed),
        };

    private IResult Joined(InviteAccepted accepted)
    {
        DashboardCookies.SetProject(HttpContext, accepted.ProjectId);
        return Results.Redirect(accepted.RedirectUrl);
    }
}
