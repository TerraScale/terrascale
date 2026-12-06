using Microsoft.AspNetCore.Http.HttpResults;
using TerraScale.Dashboard.Pages.Auth;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Razor;

namespace TerraScale.Dashboard.Pages.Team;

public static class AcceptInviteEndpoints
{
    public const string Route = "/invites/accept";
    public const string TokenField = "token";
    public const int MaxTokenLength = 128;

    public static string ReturnPath(string token) => $"{Route}?{TokenField}={Uri.EscapeDataString(token)}";

    public static RazorComponentResult<AcceptInvitePage> Page(DashboardUser? user, string token, DashboardError? error, int statusCode = StatusCodes.Status200OK) =>
        RazorResults.Page<AcceptInvitePage>(
            DashboardResponses.Parameters(
                (nameof(AcceptInvitePage.User), user),
                (nameof(AcceptInvitePage.Token), token),
                (nameof(AcceptInvitePage.Error), error)),
            statusCode);

    public static DashboardError MissingToken() =>
        new("Invite link incomplete", "This invite link is missing its token. Open the full link from your invite.", StatusCodes.Status400BadRequest, DashboardTones.Warn, ApiErrorCodes.ValidationError, null);

    public static string TokenOf(string raw) => raw.Length is > 0 and <= MaxTokenLength ? raw : string.Empty;
}

public sealed class AcceptInvitePageEndpoint(DashboardSession session) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get(AcceptInviteEndpoints.Route);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        OAuthConsentPageEndpoint.ApplyFrameProtection(HttpContext);
        var token = AcceptInviteEndpoints.TokenOf(DashboardUrls.Query(HttpContext, AcceptInviteEndpoints.TokenField));
        if (token.Length == 0)
        {
            return AcceptInviteEndpoints.Page(null, string.Empty, AcceptInviteEndpoints.MissingToken(), StatusCodes.Status400BadRequest);
        }

        return await session.ResolveAsync(HttpContext, cancellationToken) switch
        {
            DashboardUser user => AcceptInviteEndpoints.Page(user, token, null),
            DashboardAnonymous => Results.Redirect(DashboardUrls.LoginFor(AcceptInviteEndpoints.ReturnPath(token))),
            DashboardUnavailable unavailable => AcceptInviteEndpoints.Page(null, string.Empty, DashboardErrorMapper.Map(unavailable.Failure), StatusCodes.Status503ServiceUnavailable),
        };
    }
}

public sealed class AcceptInviteSubmitEndpoint(DashboardSession session, DashboardSdkFactory sdk) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post(AcceptInviteEndpoints.Route);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        OAuthConsentPageEndpoint.ApplyFrameProtection(HttpContext);
        var form = await DashboardForm.ReadAsync(HttpContext, cancellationToken);
        var token = AcceptInviteEndpoints.TokenOf(form[AcceptInviteEndpoints.TokenField]);
        if (token.Length == 0)
        {
            return AcceptInviteEndpoints.Page(null, string.Empty, AcceptInviteEndpoints.MissingToken(), StatusCodes.Status400BadRequest);
        }

        return await session.ResolveAsync(HttpContext, cancellationToken) switch
        {
            DashboardUser user => await AcceptAsync(user, token, cancellationToken),
            DashboardAnonymous => Results.Redirect(DashboardUrls.LoginFor(AcceptInviteEndpoints.ReturnPath(token))),
            DashboardUnavailable unavailable => AcceptInviteEndpoints.Page(null, string.Empty, DashboardErrorMapper.Map(unavailable.Failure), StatusCodes.Status503ServiceUnavailable),
        };
    }

    private async ValueTask<IResult> AcceptAsync(DashboardUser user, string token, CancellationToken cancellationToken)
    {
        var accepted = await sdk.ForToken(HttpContext, user.Token).Projects.AcceptInviteAsync(token, cancellationToken);
        return accepted switch
        {
            AcceptedProjectInviteResponse joined => Joined(joined),
            ApiFailure failure => Failed(user, token, DashboardErrorMapper.Map(failure)),
        };
    }

    private IResult Joined(AcceptedProjectInviteResponse joined)
    {
        DashboardCookies.SetProject(HttpContext, joined.ProjectId);
        return Results.Redirect(DashboardTabs.PageUrl(TeamView.Key, joined.ProjectId));
    }

    private static RazorComponentResult<AcceptInvitePage> Failed(DashboardUser user, string token, DashboardError error) =>
        AcceptInviteEndpoints.Page(user, token, error, error.StatusCode is >= 400 and < 600 ? error.StatusCode : StatusCodes.Status400BadRequest);
}
