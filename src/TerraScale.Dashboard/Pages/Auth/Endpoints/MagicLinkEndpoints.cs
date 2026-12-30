using TerraScale.Dashboard.Pages.Auth.Models;
using TerraScale.Dashboard.Pages.Auth.ViewModels;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;

namespace TerraScale.Dashboard.Pages.Auth.Endpoints;

public sealed class MagicLinkPageEndpoint(DashboardSession session, PlatformLoginPage platform) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get(DashboardUrls.LoginMagic);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var token = DashboardUrls.Query(HttpContext, "token").Trim();
        var next = token.Length > 0 && Guid.TryParseExact(DashboardUrls.Query(HttpContext, "flow"), "N", out var flow)
            ? DashboardCookies.MagicLinkNext(HttpContext, flow)
            : AuthRequest.NextFrom(HttpContext);
        if (await session.ResolveAsync(HttpContext, cancellationToken) is DashboardUser)
        {
            return Results.Redirect(next);
        }

        if (!(await platform.GetAsync(cancellationToken)).Methods.MagicLink)
        {
            return Results.Redirect(DashboardUrls.WithNext(DashboardUrls.Login, next));
        }

        if (token.Length == 0 && AuthPageState.Read(HttpContext, DashboardUrls.LoginMagic) is { } outcome)
        {
            return AuthRenderer.MagicLink(new MagicLinkPageModel(next, outcome.Email, Sent: outcome.Sent, Error: outcome.Error, AgeSeconds: outcome.AgeSeconds));
        }

        var email = DashboardUrls.Query(HttpContext, "email").Trim();
        return AuthRenderer.MagicLink(new MagicLinkPageModel(
            next,
            email.Length > 0 ? email : null,
            token.Length > 0 ? token : null,
            EndsKeys: AuthRequest.EndsKeys(DashboardUrls.Query(HttpContext, AuthRequest.EndsKeysField))));
    }
}

public sealed class MagicLinkSubmitEndpoint(DashboardSdkFactory sdk) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post(DashboardUrls.LoginMagic);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var form = await DashboardForm.ReadAsync(HttpContext, cancellationToken);
        var next = AuthRequest.NextFrom(HttpContext, form);
        if (form["step"] == "prepare")
        {
            return AuthRenderer.MagicLink(new MagicLinkPageModel(next, form["email"]));
        }

        var token = form["token"].Trim();
        if (token.Length > 0)
        {
            var verified = await AuthViewModel.VerifyMagicLinkAsync(sdk.Anonymous(HttpContext), token, next, cancellationToken);
            return verified switch
            {
                AuthSignedIn signedIn => Complete(signedIn),
                AuthMfaRequired challenge => RequireMfa(challenge),
                AuthFieldsWrong wrong => AuthRenderer.MagicLink(new MagicLinkPageModel(next, Fields: wrong.Fields)),
                AuthFailed failed => AuthRenderer.MagicLink(new MagicLinkPageModel(next, Token: failed.Error.StatusCode is 429 or >= 500 ? token : null, Error: failed.Error, EndsKeys: AuthRequest.EndsKeys(form[AuthRequest.EndsKeysField]))),
            };
        }

        var email = form["email"].Trim();
        var flow = next == DashboardUrls.AppHome ? Guid.Empty : Guid.NewGuid();
        var client = flow == Guid.Empty ? sdk.Anonymous(HttpContext) : sdk.ForEmailFlow(HttpContext, flow);
        var requested = await AuthViewModel.RequestMagicLinkAsync(client, email, cancellationToken);
        if (requested is AuthEmailRequested && flow != Guid.Empty)
        {
            DashboardCookies.SetEmailNext(HttpContext, flow, next, reset: false);
        }

        return requested switch
        {
            AuthEmailRequested => new AuthPageState(email, Sent: true).Redirect(HttpContext, DashboardUrls.LoginMagic, next),
            AuthFieldsWrong wrong => AuthRenderer.MagicLink(new MagicLinkPageModel(next, email, Fields: wrong.Fields)),
            AuthFailed failed when form["step"] == "resend" => new AuthPageState(email, Sent: true, failed.Error).Redirect(HttpContext, DashboardUrls.LoginMagic, next),
            AuthFailed failed => AuthRenderer.MagicLink(new MagicLinkPageModel(next, email, Error: failed.Error)),
        };
    }

    private IResult RequireMfa(AuthMfaRequired challenge)
    {
        return AuthRenderer.SeeOther(AuthRequest.BeginMfa(HttpContext, challenge.ChallengeToken, challenge.Next));
    }

    private IResult Complete(AuthSignedIn signedIn)
    {
        DashboardSession.SignIn(HttpContext, signedIn.Token);
        return AuthRenderer.SeeOther(signedIn.Next);
    }
}
