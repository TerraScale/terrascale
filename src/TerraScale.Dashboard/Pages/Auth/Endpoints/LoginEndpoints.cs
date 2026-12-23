using TerraScale.Dashboard.Pages.Auth.Models;
using TerraScale.Dashboard.Pages.Auth.ViewModels;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;

namespace TerraScale.Dashboard.Pages.Auth.Endpoints;

public sealed class LoginEndpoint(DashboardSession session, DashboardOptions options) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get(DashboardUrls.Login);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var next = AuthRequest.NextFrom(HttpContext);
        var sessionEnded = string.Equals(DashboardUrls.Query(HttpContext, DashboardUrls.ReasonQuery), DashboardUrls.SessionEndedReason, StringComparison.Ordinal);
        if (HttpContext.Request.Query.ContainsKey("email"))
        {
            return Results.Redirect(DashboardUrls.LoginFor(next, sessionEnded));
        }

        return await session.ResolveAsync(HttpContext, cancellationToken) switch
        {
            DashboardUser => Results.Redirect(next),
            DashboardAnonymous => AuthRenderer.Login(new LoginPageModel(
                options,
                next,
                SessionEnded: sessionEnded)),
            DashboardUnavailable unavailable => AuthRenderer.Login(new LoginPageModel(
                options,
                next,
                Error: DashboardErrorMapper.Map(unavailable.Failure) with { StatusCode = StatusCodes.Status200OK })),
        };
    }
}

public sealed class LoginSubmitEndpoint(DashboardSdkFactory sdk, DashboardOptions options) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post(DashboardUrls.Login);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var form = await DashboardForm.ReadAsync(HttpContext, cancellationToken);
        var next = AuthRequest.NextFrom(HttpContext, form);
        var email = form["email"];
        if (form["step"] == "prepare")
        {
            return AuthRenderer.Login(new LoginPageModel(options, next, email));
        }

        var password = form.Raw("password");
        var outcome = await AuthViewModel.LoginAsync(sdk.Anonymous(HttpContext), email, password, next, cancellationToken);
        return outcome switch
        {
            AuthSignedIn signedIn => Complete(signedIn),
            AuthMfaRequired challenge => RequireMfa(challenge),
            AuthFieldsWrong wrong => AuthRenderer.Login(new LoginPageModel(options, next, email, Fields: wrong.Fields)),
            AuthFailed failed => AuthRenderer.Login(new LoginPageModel(options, next, email, failed.Error)),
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
