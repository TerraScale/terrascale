using Microsoft.AspNetCore;
using Microsoft.Extensions.Options;
using OpenIddict.Abstractions;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.Server;
using OpenIddict.Server.AspNetCore;
using TerraScale.Dashboard.Pages.Auth.Endpoints;
using TerraScale.Server.Infrastructure;
using static OpenIddict.Abstractions.OpenIddictConstants;
using static OpenIddict.Server.OpenIddictServerEvents;

namespace TerraScale.Server.Features.Auth.OAuth;

public static class OAuthServerSetup
{
    public const string Scheme = OpenIddictServerAspNetCoreDefaults.AuthenticationScheme;

    public static IServiceCollection AddTerraScaleOAuthServer(this IServiceCollection services, ServerConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        services.AddSingleton<OAuthGrantStore>();
        services.AddSingleton<OAuthIssuerNode>();
        services.AddSingleton<Device.DeviceService>();
        services.AddHostedService(static sp => sp.GetRequiredService<Device.DeviceService>());
        services.AddSingleton<IServerInitializer>(static sp => sp.GetRequiredService<OAuthGrantStore>());
        services.AddSingleton<IConfigureOptions<OpenIddictServerOptions>, OAuthServerCredentials>();
        services.AddAuthentication();
        services.AddOpenIddict()
            .AddCore(core =>
            {
                core.SetDefaultApplicationEntity<OAuthApplication>()
                    .SetDefaultAuthorizationEntity<OAuthAuthorization>()
                    .SetDefaultTokenEntity<OAuthToken>()
                    .SetDefaultScopeEntity<OAuthScope>()
                    .ReplaceApplicationStore<OAuthApplication, TerraScaleApplicationStore>(ServiceLifetime.Singleton)
                    .ReplaceAuthorizationStore<OAuthAuthorization, TerraScaleAuthorizationStore>(ServiceLifetime.Singleton)
                    .ReplaceTokenStore<OAuthToken, TerraScaleTokenStore>(ServiceLifetime.Singleton)
                    .ReplaceScopeStore<OAuthScope, TerraScaleScopeStore>(ServiceLifetime.Singleton)
                    .ReplaceApplicationManager<OAuthApplication, TerraScaleApplicationManager>()
                    .ReplaceTokenManager<OAuthToken, TerraScaleTokenManager>()
                    .DisableEntityCaching();
            })
            .AddServer(server =>
            {
                server.SetIssuer(new Uri(config.Oidc.Issuer, UriKind.Absolute))
                    .SetAuthorizationEndpointUris("oauth/authorize")
                    .SetTokenEndpointUris("oauth/token")
                    .SetRevocationEndpointUris("oauth/revoke")
                    .SetConfigurationEndpointUris(Array.Empty<string>())
                    .SetJsonWebKeySetEndpointUris(Array.Empty<string>())
                    .AllowAuthorizationCodeFlow()
                    .AllowRefreshTokenFlow()
                    .RequireProofKeyForCodeExchange()
                    .RegisterScopes([.. OAuthScopes.Supported])
                    .RegisterClaims(Claims.Subject, Claims.Name, Claims.Email, Claims.EmailVerified)
                    .SetAccessTokenLifetime(config.Oidc.AccessTokenLifetime)
                    .SetIdentityTokenLifetime(config.Oidc.AccessTokenLifetime)
                    .SetRefreshTokenLifetime(config.Oidc.RefreshTokenLifetime)
                    .SetAuthorizationCodeLifetime(config.Oidc.AuthCodeLifetime)
                    .SetRefreshTokenReuseLeeway(null)
                    .DisableAccessTokenEncryption()
                    .Configure(options =>
                    {
                        options.CodeChallengeMethods.Remove(CodeChallengeMethods.Plain);
                        options.ResponseModes.IntersectWith([ResponseModes.Query]);
                        options.PromptValues.IntersectWith([PromptValues.None, PromptValues.Consent]);
                    });
                server.UseAspNetCore()
                    .EnableAuthorizationEndpointPassthrough()
                    .EnableTokenEndpointPassthrough()
                    .DisableTransportSecurityRequirement();
                server.RemoveEventHandler(OpenIddictServerAspNetCoreHandlers.ExtractPostRequest<ExtractTokenRequestContext>.Descriptor)
                    .RemoveEventHandler(OpenIddictServerAspNetCoreHandlers.ExtractPostRequest<ExtractRevocationRequestContext>.Descriptor)
                    .RemoveEventHandler(OpenIddictServerHandlers.Revocation.RevokeToken.Descriptor)
                    .AddEventHandler(ExtractJsonOrFormRequest.For<ExtractTokenRequestContext>())
                    .AddEventHandler(ExtractJsonOrFormRequest.For<ExtractRevocationRequestContext>())
                    .AddEventHandler<ValidateTokenContext>(handler => handler
                        .SetOrder(OpenIddictServerHandlers.Protection.ValidateIdentityModelToken.Descriptor.Order - 500)
                        .UseInlineHandler(static context =>
                            context.Token.Contains('.') && context.Transaction.GetHttpRequest() is { } request
                                ? request.HttpContext.RequestServices.GetRequiredService<OidcKeyService>().RefreshTokenKeysAsync(context.Token, context.CancellationToken)
                                : ValueTask.CompletedTask))
                    .AddEventHandler(FetchCodeFromIssuer.Descriptor)
                    .AddEventHandler(FetchRefreshTokenFromIssuer.Descriptor)
                    .AddEventHandler(ReadLegacyGrant.Descriptor)
                    .AddEventHandler(ExtractConsentDecision.Descriptor)
                    .AddEventHandler(AlignTokenIssuer.Descriptor)
                    .AddEventHandler<ProcessSignInContext>(handler => handler
                        .SetOrder(OpenIddictServerHandlers.AttachSignInParameters.Descriptor.Order + 500)
                        .UseInlineHandler(static context =>
                        {
                            if (context.IncludeAccessToken && context.AccessTokenPrincipal is { } access)
                            {
                                context.Response.Scope = string.Join(" ", access.GetScopes());
                            }

                            return ValueTask.CompletedTask;
                        }))
                    .AddEventHandler<ApplyAuthorizationResponseContext>(handler => handler
                        .SetOrder(OpenIddictServerHandlers.Authentication.AttachIssuer.Descriptor.Order + 500)
                        .UseInlineHandler(context =>
                        {
                            if (!string.IsNullOrEmpty(context.RedirectUri))
                            {
                                context.Response.Iss = config.Oidc.Issuer;
                            }

                            return ValueTask.CompletedTask;
                        }))
                    .AddEventHandler<ApplyAuthorizationResponseContext>(handler => handler
                        .SetOrder(OpenIddictServerAspNetCoreHandlers.ProcessLocalErrorResponse<ApplyAuthorizationResponseContext>.Descriptor.Order - 500)
                        .UseInlineHandler(static async context =>
                        {
                            if (!string.IsNullOrEmpty(context.RedirectUri) || context.Response.Error is not { Length: > 0 } error
                                || context.Transaction.GetHttpRequest() is not { } request)
                            {
                                return;
                            }

                            var http = request.HttpContext;
                            OAuthFrameProtection.Apply(http);
                            AuthHttp.NoStore(http);
                            const string message = "The authorization request is invalid or has expired. Start sign-in again from the application.";
                            var result = request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase)
                                ? OAuthConsentPageEndpoint.InvalidRequest(message)
                                : RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, error, message);
                            await result.ExecuteAsync(http);
                            context.HandleRequest();
                        }))
                    .AddEventHandler(RevokeAuthorizationFamily.Descriptor)
                    .AddEventHandler(AttachRevokedFlag.Descriptor);
            });
        return services;
    }
}

public sealed class OAuthServerCredentials(OidcKeyService keys, CryptoService crypto, ServerConfig config) : IConfigureOptions<OpenIddictServerOptions>
{
    private const string EncryptionKeyId = "ts-oauth-enc-v1";

    public void Configure(OpenIddictServerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        foreach (var key in keys.SigningKeys())
        {
            options.SigningCredentials.Add(new SigningCredentials(key, OidcKeyService.Algorithm));
        }

        options.EncryptionCredentials.Add(new EncryptingCredentials(
            new SymmetricSecurityKey(crypto.OAuthTokenEncryptionKey()) { KeyId = EncryptionKeyId },
            SecurityAlgorithms.Aes256KW,
            SecurityAlgorithms.Aes256CbcHmacSha512));
        options.TokenValidationParameters.ValidIssuers = [config.Oidc.Issuer, $"{config.Oidc.Issuer}/"];
        options.TokenValidationParameters.IssuerSigningKeyResolver = (_, _, kid, _) => keys.ResolveSigningKeys(kid);
    }
}
