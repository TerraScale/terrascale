using TerraScale.Dashboard.Pages.Auth.Models;
using TerraScale.Dashboard.Pages.Auth.ViewModels;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;

namespace TerraScale.Dashboard.Pages.Auth.Endpoints;

public sealed class LoginCodePageEndpoint(DashboardSession session, PlatformLoginPage platform) : EndpointWithoutRequest<IResult>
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

        if (!(await platform.GetAsync(cancellationToken)).Methods.EmailCode)
        {
            return Results.Redirect(DashboardUrls.WithNext(DashboardUrls.Login, next));
        }

        if (AuthPageState.Read(HttpContext, DashboardUrls.LoginCode) is { } outcome)
        {
            return AuthRenderer.LoginCode(new LoginCodePageModel(next, outcome.Email, outcome.Sent, outcome.Error, outcome.Fields, outcome.AgeSeconds));
        }

        var email = DashboardUrls.Query(HttpContext, "email").Trim();
        return AuthRenderer.LoginCode(new LoginCodePageModel(next, email.Length > 0 ? email : null));
    }
}

public sealed class LoginCodeSubmitEndpoint(DashboardSdkFactory sdk, DashboardSession session) : EndpointWithoutRequest<IResult>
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
        if (await session.ResolveAsync(HttpContext, cancellationToken) is DashboardUser)
        {
            return AuthRenderer.SeeOther(next);
        }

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
                AuthFieldsWrong wrong => Outcome(new LoginCodePageModel(next, email, Sent: wrong.Fields.Email is null, Fields: wrong.Fields)),
                AuthFailed failed => Outcome(new LoginCodePageModel(next, email, Sent: true, Error: failed.Error)),
            };
        }

        if (!string.Equals(step, "request", StringComparison.Ordinal)
            && !string.Equals(step, "resend", StringComparison.Ordinal))
        {
            return AuthRenderer.LoginCode(new LoginCodePageModel(next, email));
        }

        var resend = string.Equals(step, "resend", StringComparison.Ordinal) && email.Length > 0;
        var requested = await AuthViewModel.RequestLoginCodeAsync(sdk.Anonymous(HttpContext), email, cancellationToken);
        return requested switch
        {
            AuthEmailRequested => Outcome(new LoginCodePageModel(next, email, Sent: true)),
            AuthFieldsWrong wrong => AuthRenderer.LoginCode(new LoginCodePageModel(next, email, Fields: wrong.Fields)),
            AuthFailed failed => Outcome(new LoginCodePageModel(next, email, Sent: resend, Error: failed.Error)),
        };
    }

    private IResult Outcome(LoginCodePageModel model)
    {
        return new AuthPageState(model.Email, model.Sent, model.Error, model.Fields)
            .Redirect(HttpContext, DashboardUrls.LoginCode, model.Next);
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
