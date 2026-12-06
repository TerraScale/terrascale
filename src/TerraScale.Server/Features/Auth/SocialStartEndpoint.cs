using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class SocialStartEndpoint(AuthStore authStore, SocialAuthAdapter social) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/auth/social/{provider}/start");
        AllowAnonymous();
        Tags("Auth");
        Metadata(new ExcludeFromDescriptionAttribute());
        Produces(StatusCodes.Status302Found);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var provider = AuthHttp.RouteValue(HttpContext, "provider");
        var returnUrl = AuthHttp.QueryValue(HttpContext, "returnUrl") ?? AuthHttp.QueryValue(HttpContext, "next");
        if (returnUrl is not null && !AuthHttp.IsSafeReturnUrl(returnUrl))
        {
            return RequestAuth.ErrorResult(
                StatusCodes.Status400BadRequest,
                "invalid_return_url",
                "returnUrl and next must be a relative path starting with a single '/'.");
        }

        var resolved = social.ResolveProvider(provider);
        return resolved switch
        {
            SocialProviderReady ready => await StartAsync(ready.Provider, returnUrl, cancellationToken),
            SocialProviderUnsupported unsupported => Unsupported(unsupported),
            SocialProviderNotConfigured notConfigured => NotConfigured(notConfigured),
        };
    }

    private async ValueTask<IResult> StartAsync(string provider, string? returnUrl, CancellationToken cancellationToken)
    {
        var created = await authStore.CreateSocialStateAsync(provider, returnUrl, cancellationToken);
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
