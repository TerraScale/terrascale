using TerraScale.Dashboard.Pages.Auth.Models;
using TerraScale.Dashboard.Pages.Auth.ViewModels;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;

namespace TerraScale.Dashboard.Pages.Auth.Endpoints;

public sealed class VerifyEmailPageEndpoint(DashboardSession session, DashboardSdkFactory sdk) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get(DashboardUrls.VerifyEmail);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var user = await VerifyEmailRequest.UserAsync(session, HttpContext, cancellationToken);
        if (AuthPageState.Read(HttpContext, DashboardUrls.VerifyEmail) is { } result)
        {
            return AuthRenderer.VerifyEmail(new VerifyEmailPageModel(
                result.Sent ? VerifyEmailStep.Sent : VerifyEmailStep.Done, Email: user?.Email, Early: result.Early, Error: result.Error, AgeSeconds: result.AgeSeconds));
        }

        var token = DashboardUrls.Query(HttpContext, "token").Trim();
        return AuthRenderer.VerifyEmail(token.Length == 0
            ? VerifyEmailRequest.Unusable(user, null)
            : new VerifyEmailPageModel(VerifyEmailStep.Confirm, token, Early: await VerifyEmailRequest.EarlyAsync(sdk, HttpContext, user, cancellationToken)));
    }
}

public sealed class VerifyEmailSubmitEndpoint(DashboardSession session, DashboardSdkFactory sdk) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post(DashboardUrls.VerifyEmail);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var form = await DashboardForm.ReadAsync(HttpContext, cancellationToken);
        var user = await VerifyEmailRequest.UserAsync(session, HttpContext, cancellationToken);
        var client = sdk.ForSession(HttpContext);
        if (form["step"] == "resend")
        {
            return user is null
                ? AuthRenderer.SeeOther(DashboardUrls.LoginFor(DashboardUrls.AppHome))
                : await ResendAsync(client, user, cancellationToken);
        }

        var token = form["token"].Trim();
        var early = await VerifyEmailRequest.EarlyAsync(sdk, HttpContext, user, cancellationToken);
        return await AuthViewModel.VerifyEmailAsync(client, token, cancellationToken) switch
        {
            EmailVerifiedDone => new AuthPageState(Early: early).Redirect(HttpContext, DashboardUrls.VerifyEmail, DashboardUrls.AppHome),
            EmailVerifyMissingToken => AuthRenderer.VerifyEmail(VerifyEmailRequest.Unusable(user, null)),
            AuthFailed { Error.StatusCode: 429 or >= 500 } failed => AuthRenderer.VerifyEmail(new VerifyEmailPageModel(VerifyEmailStep.Confirm, token, Early: early, Error: failed.Error)),
            AuthFailed failed => AuthRenderer.VerifyEmail(VerifyEmailRequest.Unusable(user, failed.Error)),
        };
    }

    private async ValueTask<IResult> ResendAsync(TerraScaleClient client, DashboardUser user, CancellationToken cancellationToken) =>
        await client.Auth.ResendVerificationAsync(cancellationToken) switch
        {
            ResendVerificationResponse { AlreadyVerified: true } => AuthRenderer.VerifyEmail(new VerifyEmailPageModel(VerifyEmailStep.AlreadyVerified, Email: user.Email)),
            ResendVerificationResponse => new AuthPageState(Sent: true).Redirect(HttpContext, DashboardUrls.VerifyEmail, DashboardUrls.AppHome),
            ApiFailure failure => new AuthPageState(Sent: true, Error: DashboardErrorMapper.Map(failure)).Redirect(HttpContext, DashboardUrls.VerifyEmail, DashboardUrls.AppHome),
        };
}

internal static class VerifyEmailRequest
{
    public static async ValueTask<DashboardUser?> UserAsync(DashboardSession session, HttpContext context, CancellationToken cancellationToken) =>
        await session.ResolveAsync(context, cancellationToken) switch
        {
            DashboardUser user => user,
            DashboardAnonymous => null,
            DashboardUnavailable => null,
        };

    public static VerifyEmailPageModel Unusable(DashboardUser? user, DashboardError? error) =>
        user is { Info.EmailVerified: true }
            ? new VerifyEmailPageModel(VerifyEmailStep.AlreadyVerified, Email: user.Email)
            : new VerifyEmailPageModel(VerifyEmailStep.LinkUnusable, Email: user?.Email, Error: error);

    public static async ValueTask<EarlyCredentials> EarlyAsync(DashboardSdkFactory sdk, HttpContext context, DashboardUser? user, CancellationToken cancellationToken) =>
        user switch
        {
            null => EarlyCredentials.Unknown,
            { Info.EmailVerified: true } => EarlyCredentials.None,
            _ => await EarlyCredentialLookup.FindAsync(sdk.ForToken(context, user.Token), cancellationToken),
        };
}
