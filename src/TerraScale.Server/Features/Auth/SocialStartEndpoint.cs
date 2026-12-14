using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;
using TerraScale.Ui.Runtime;

namespace TerraScale.Server.Features.Auth;

public sealed class SocialStartEndpoint(AuthPageStore pages, AuthStore authStore, SocialAuthAdapter social, RequestAuth auth) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/auth/social/{provider}/start");
        AllowAnonymous();
        Tags("Auth");
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces(StatusCodes.Status302Found);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        AuthHttp.NoStore(HttpContext);
        var provider = AuthHttp.RouteValue(HttpContext, "provider");
        if (AuthMethods.Social.Contains(provider, StringComparer.Ordinal)
            && await pages.PlatformMethodBlockedAsync(provider, cancellationToken) is { } blocked)
        {
            return blocked;
        }

        var returnUrl = AuthHttp.QueryValue(HttpContext, "returnUrl") ?? AuthHttp.QueryValue(HttpContext, "next");
        if (returnUrl is not null && !AuthHttp.IsSafeReturnUrl(returnUrl))
        {
            return SocialRecovery.Render(HttpContext, RequestAuth.ErrorResult(
                StatusCodes.Status400BadRequest,
                "invalid_return_url",
                "returnUrl and next must be a relative path starting with a single '/'."));
        }

        var currentAccount = AuthHttp.QueryValue(HttpContext, "currentAccount");
        if (HttpContext.Request.Query.ContainsKey("currentAccount") && currentAccount is not ("true" or "false"))
        {
            return SocialRecovery.Render(HttpContext, RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_request", "currentAccount must be true or false."), returnUrl);
        }

        var accountSettings = AuthHttp.SessionCookie(HttpContext) is not null
            && (returnUrl == "/app/account" || returnUrl?.StartsWith("/app/account?", StringComparison.Ordinal) == true);
        var resolved = social.ResolveProvider(provider);
        var result = resolved switch
        {
            SocialProviderReady ready when currentAccount == "true" || accountSettings =>
                await AccountAccess.WithUserAsync(auth, HttpContext, user => StartAsync(ready.Provider, returnUrl, user.UserId, cancellationToken), cancellationToken),
            SocialProviderReady ready => await StartAsync(ready.Provider, returnUrl, null, cancellationToken),
            SocialProviderUnsupported unsupported => Unsupported(unsupported),
            SocialProviderNotConfigured notConfigured => NotConfigured(notConfigured),
        };
        return SocialRecovery.Render(HttpContext, result, returnUrl);
    }

    private async ValueTask<IResult> StartAsync(string provider, string? returnUrl, string? expectedUserId, CancellationToken cancellationToken)
    {
        var created = await authStore.CreateSocialStateAsync(provider, returnUrl, expectedUserId, cancellationToken);
        return created switch
        {
            IssuedSocialState state => RedirectToProvider(provider, state),
            SystemStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }

    private IResult RedirectToProvider(string provider, IssuedSocialState state)
    {
        var url = social.BuildAuthorizationUrl(provider, state.State, state.CodeChallenge, social.CallbackUrl(provider));
        return url switch
        {
            string location => Redirect(location, state.State),
            SocialProviderUnsupported unsupported => Unsupported(unsupported),
            SocialProviderNotConfigured notConfigured => NotConfigured(notConfigured),
        };
    }

    private IResult Redirect(string location, string state)
    {
        AuthHttp.AppendSocialStateCookie(HttpContext, state);
        return Results.Redirect(location);
    }

    private static IResult Unsupported(SocialProviderUnsupported unsupported) =>
        RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "provider_not_supported", $"Social provider '{unsupported.Provider}' is not supported.");

    private static IResult NotConfigured(SocialProviderNotConfigured notConfigured) =>
        RequestAuth.ErrorResult(
            StatusCodes.Status503ServiceUnavailable,
            "provider_not_configured",
            $"Social provider '{notConfigured.Provider}' is not configured on this server.");
}
