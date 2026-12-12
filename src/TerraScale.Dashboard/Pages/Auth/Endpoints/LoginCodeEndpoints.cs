using TerraScale.Dashboard.Pages.Auth.Models;
using TerraScale.Dashboard.Pages.Auth.ViewModels;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;

namespace TerraScale.Dashboard.Pages.Auth.Endpoints;

public sealed class LoginCodePageEndpoint(DashboardSession session) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get(DashboardUrls.LoginCode);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var next = AuthRequest.NextFrom(HttpContext);
        if (await session.ResolveAsync(HttpContext, cancellationToken) is DashboardUser)
        {
            return Results.Redirect(next);
        }

        var email = DashboardUrls.Query(HttpContext, "email").Trim();
        return AuthRenderer.LoginCode(new LoginCodePageModel(next, email.Length > 0 ? email : null));
    }
}

public sealed class LoginCodeSubmitEndpoint(DashboardSdkFactory sdk) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post(DashboardUrls.LoginCode);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var form = await DashboardForm.ReadAsync(HttpContext, cancellationToken);
        var next = AuthRequest.NextFrom(HttpContext, form);
        var step = form["step"].Trim();
        var email = form["email"].Trim();
        if (step == "prepare")
        {
            return AuthRenderer.LoginCode(new LoginCodePageModel(next, email));
        }

        if (string.Equals(step, "verify", StringComparison.Ordinal))
        {
            var code = form["code"].Trim();
            var verified = await AuthViewModel.VerifyLoginCodeAsync(sdk.Anonymous(HttpContext), email, code, next, cancellationToken);
            return verified switch
            {
                AuthSignedIn signedIn => Complete(signedIn),
                AuthMfaRequired challenge => RequireMfa(challenge),
                AuthFailed failed => AuthRenderer.LoginCode(new LoginCodePageModel(next, email, ShowCodeForm: true, Error: failed.Error)),
            };
        }

        var resend = string.Equals(step, "resend", StringComparison.Ordinal) && email.Length > 0;
        var requested = await AuthViewModel.RequestLoginCodeAsync(sdk.Anonymous(HttpContext), email, cancellationToken);
        return requested switch
        {
            PasswordlessRequestSent sent => AuthRenderer.LoginCode(new LoginCodePageModel(next, email, sent.Message, ShowCodeForm: true)),
            AuthFailed failed => AuthRenderer.LoginCode(new LoginCodePageModel(next, email, ShowCodeForm: resend, Error: failed.Error)),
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
