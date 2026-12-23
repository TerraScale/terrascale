using TerraScale.Dashboard.Pages.Auth.Models;
using TerraScale.Dashboard.Pages.Auth.ViewModels;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;

namespace TerraScale.Dashboard.Pages.Auth.Endpoints;

public sealed class MfaChallengePageEndpoint : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get(DashboardUrls.LoginMfa);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var next = AuthRequest.NextFrom(HttpContext);
        return ValueTask.FromResult(AuthRequest.ReadMfa(HttpContext, next) is not { } challenge
            ? AuthRenderer.SeeOther(DashboardUrls.WithNext(DashboardUrls.Login, next))
            : Render(challenge, AuthPageState.Read(HttpContext, DashboardUrls.LoginMfa)));
    }

    private static IResult Render(AuthMfaRequired challenge, AuthPageState? result) =>
        AuthRenderer.MfaChallenge(new MfaChallengePageModel(challenge.Next, Error: result?.Error, Fields: result?.Fields));
}

public sealed class MfaChallengeSubmitEndpoint(DashboardSdkFactory sdk) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post(DashboardUrls.LoginMfa);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var form = await DashboardForm.ReadAsync(HttpContext, cancellationToken);
        var next = AuthRequest.NextFrom(HttpContext, form);
        if (AuthRequest.ReadMfa(HttpContext, DashboardUrls.AppHome) is not { } challenge)
        {
            return AuthRenderer.SeeOther(DashboardUrls.WithNext(DashboardUrls.Login, next));
        }

        var outcome = await AuthViewModel.CompleteMfaAsync(
            sdk.Anonymous(HttpContext),
            challenge.ChallengeToken,
            NormalizeCode(form["code"]),
            challenge.Next,
            cancellationToken);
        return outcome switch
        {
            AuthSignedIn signedIn => Complete(signedIn),
            MfaChallengeExpired => Expired(challenge.Next),
            AuthFieldsWrong wrong => new AuthPageState(Fields: wrong.Fields).Redirect(HttpContext, DashboardUrls.LoginMfa, DashboardUrls.AppHome),
            AuthFailed failed => new AuthPageState(Error: failed.Error).Redirect(HttpContext, DashboardUrls.LoginMfa, DashboardUrls.AppHome),
        };
    }

    private IResult Complete(AuthSignedIn signedIn)
    {
        AuthRequest.ClearMfa(HttpContext);
        DashboardSession.SignIn(HttpContext, signedIn.Token);
        return AuthRenderer.SeeOther(signedIn.Next);
    }

    private IResult Expired(string next)
    {
        AuthRequest.ClearMfa(HttpContext);
        return AuthRenderer.MfaChallenge(new MfaChallengePageModel(next, Expired: true));
    }

    private static string NormalizeCode(string raw)
    {
        var trimmed = raw.Trim();
        if (trimmed.Length == 0)
        {
            return string.Empty;
        }

        var count = 0;
        foreach (var ch in trimmed)
        {
            if (!char.IsWhiteSpace(ch))
            {
                count++;
            }
        }

        if (count == trimmed.Length)
        {
            return trimmed;
        }

        return string.Create(count, trimmed, static (span, source) =>
        {
            var index = 0;
            foreach (var ch in source)
            {
                if (!char.IsWhiteSpace(ch))
                {
                    span[index++] = ch;
                }
            }
        });
    }
}
