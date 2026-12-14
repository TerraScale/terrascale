using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class OpenIdConfigurationEndpoint(ServerConfig config) : EndpointWithoutRequest<IResult>
{
    private static readonly string[] ResponseTypes = ["code"];
    private static readonly string[] SubjectTypes = ["public"];
    private static readonly string[] SigningAlgorithms = [OidcKeyService.Algorithm];
    private static readonly string[] ClientAuthMethods = ["none", "client_secret_basic", "client_secret_post"];
    private static readonly string[] GrantTypes = ["authorization_code", "refresh_token"];
    private static readonly string[] CodeChallengeMethods = [AuthStore.PkceMethod];
    private static readonly string[] Claims = ["sub", "iss", "aud", "exp", "iat", "email", "email_verified", "name", "nonce"];

    public override void Configure()
    {
        Get("/.well-known/openid-configuration");
        AllowAnonymous();
        Tags("OAuth");
        Summary("Get OpenID configuration");
        Description("OpenID Connect discovery document listing issuer, endpoints, scopes and supported grants. No authentication.");
        Produces<OpenIdConfigurationResponse>(StatusCodes.Status200OK);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var baseUrl = config.PublicUrl;
        var document = new OpenIdConfigurationResponse(
            config.Oidc.Issuer,
            $"{baseUrl}/oauth/authorize",
            $"{baseUrl}/oauth/token",
            $"{baseUrl}/oauth/userinfo",
            $"{baseUrl}/.well-known/jwks.json",
            ResponseTypes,
            SubjectTypes,
            SigningAlgorithms,
            OAuthScopes.Supported,
            ClientAuthMethods,
            GrantTypes,
            CodeChallengeMethods,
            Claims,
            $"{baseUrl}/oauth/revoke",
            ClientAuthMethods,
            true,
            ["query"]);
        return ValueTask.FromResult(Results.Json(document, ServerJson.Options));
    }
}
