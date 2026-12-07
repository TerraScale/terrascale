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
}

public sealed class AcceptInvitePageEndpoint(DashboardSession session) : EndpointWithoutRequest<IResult>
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
        DashboardResponses.ApplyFrameProtection(HttpContext);
        var token = TeamRoutes.TokenOf(DashboardUrls.Query(HttpContext, TeamRoutes.TokenField));
        if (token.Length == 0)
        {
            return AcceptInviteRenderer.Page(new AcceptInviteModel(null, string.Empty, TeamRoutes.MissingTokenError()), StatusCodes.Status400BadRequest);
        }

        return await session.ResolveAsync(HttpContext, cancellationToken) switch
        {
            DashboardUser user => AcceptInviteRenderer.Page(new AcceptInviteModel(user, token, null)),
            DashboardAnonymous => Results.Redirect(DashboardUrls.LoginFor(TeamRoutes.AcceptInviteReturnPath(token))),
            DashboardUnavailable unavailable => AcceptInviteRenderer.Page(new AcceptInviteModel(null, string.Empty, DashboardErrorMapper.Map(unavailable.Failure)), StatusCodes.Status503ServiceUnavailable),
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
        DashboardResponses.ApplyFrameProtection(HttpContext);
        var form = await DashboardForm.ReadAsync(HttpContext, cancellationToken);
        var token = TeamRoutes.TokenOf(form[TeamRoutes.TokenField]);
        if (token.Length == 0)
        {
            return AcceptInviteRenderer.Page(new AcceptInviteModel(null, string.Empty, TeamRoutes.MissingTokenError()), StatusCodes.Status400BadRequest);
        }

        return await session.ResolveAsync(HttpContext, cancellationToken) switch
        {
            DashboardUser user => await AcceptAsync(user, token, cancellationToken),
            DashboardAnonymous => Results.Redirect(DashboardUrls.LoginFor(TeamRoutes.AcceptInviteReturnPath(token))),
            DashboardUnavailable unavailable => AcceptInviteRenderer.Page(new AcceptInviteModel(null, string.Empty, DashboardErrorMapper.Map(unavailable.Failure)), StatusCodes.Status503ServiceUnavailable),
        };
    }

    private async ValueTask<IResult> AcceptAsync(DashboardUser user, string token, CancellationToken cancellationToken) =>
        await TeamViewModel.AcceptInviteAsync(sdk.ForToken(HttpContext, user.Token), token, cancellationToken) switch
        {
            InviteAccepted accepted => Joined(accepted),
            InviteAcceptFailed failed => AcceptInviteRenderer.Page(new AcceptInviteModel(user, token, failed.Error), failed.StatusCode),
        };

    private IResult Joined(InviteAccepted accepted)
    {
        DashboardCookies.SetProject(HttpContext, accepted.ProjectId);
        return Results.Redirect(accepted.RedirectUrl);
    }
}
