using TerraScale.Dashboard.Pages.Auth.Models;
using TerraScale.Dashboard.Pages.Auth.ViewModels;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;

namespace TerraScale.Dashboard.Pages.Auth.Endpoints;

public sealed class MagicLinkPageEndpoint(DashboardSession session) : EndpointWithoutRequest<IResult>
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

        var email = DashboardUrls.Query(HttpContext, "email").Trim();
        return AuthRenderer.MagicLink(new MagicLinkPageModel(
            next,
            email.Length > 0 ? email : null,
            token.Length > 0 ? token : null));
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
                AuthFailed failed => AuthRenderer.MagicLink(new MagicLinkPageModel(next, Error: failed.Error)),
            };
        }

        var email = form["email"].Trim();
        var flow = next == DashboardUrls.AppHome ? Guid.Empty : Guid.NewGuid();
        var client = flow == Guid.Empty ? sdk.Anonymous(HttpContext) : sdk.ForMagicLink(HttpContext, flow);
        var requested = await AuthViewModel.RequestMagicLinkAsync(client, email, cancellationToken);
        if (requested is PasswordlessRequestSent && flow != Guid.Empty)
        {
            DashboardCookies.SetMagicLinkNext(HttpContext, flow, next);
        }

        return requested switch
        {
            PasswordlessRequestSent sent => AuthRenderer.MagicLink(new MagicLinkPageModel(next, email, Sent: sent.Message)),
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
