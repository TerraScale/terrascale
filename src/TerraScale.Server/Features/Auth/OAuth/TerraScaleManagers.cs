using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OpenIddict.Abstractions;
using OpenIddict.Core;
using TerraScale.Server.Infrastructure;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace TerraScale.Server.Features.Auth.OAuth;

public sealed class TerraScaleApplicationManager(
    IOpenIddictApplicationCache<OAuthApplication> cache,
    ILogger<OpenIddictApplicationManager<OAuthApplication>> logger,
    IOptionsMonitor<OpenIddictCoreOptions> options,
    IOpenIddictApplicationStore<OAuthApplication> store,
    AuthStore authStore)
    : OpenIddictApplicationManager<OAuthApplication>(cache, logger, options, store)
{
    public override async ValueTask<bool> ValidateClientSecretAsync(OAuthApplication application, string secret, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(application);
        ArgumentException.ThrowIfNullOrEmpty(secret);
        return await authStore.VerifyClientSecretAsync(application.Client, secret, cancellationToken) switch
        {
            bool verified => verified,
            SystemStorageError failure => throw new OAuthStorageException(failure.Message),
        };
    }
}

public sealed class TerraScaleTokenManager(
    IOpenIddictTokenCache<OAuthToken> cache,
    ILogger<OpenIddictTokenManager<OAuthToken>> logger,
    IOptionsMonitor<OpenIddictCoreOptions> options,
    IOpenIddictTokenStore<OAuthToken> store,
    OAuthGrantStore grants,
    OAuthIssuerNode issuer)
    : OpenIddictTokenManager<OAuthToken>(cache, logger, options, store)
{
    public override ValueTask UpdateAsync(OAuthToken token, OpenIddictTokenDescriptor descriptor, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(token);
        ArgumentNullException.ThrowIfNull(descriptor);
        if (token is { ReferenceId: null, Type: TokenTypeIdentifiers.Private.AuthorizationCode } && descriptor.ReferenceId is not null)
        {
            descriptor.ReferenceId = issuer.CreateCode();
        }

        return base.UpdateAsync(token, descriptor, cancellationToken);
    }

    public override async ValueTask<bool> TryRedeemAsync(OAuthToken token, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(token);
        return await grants.RedeemTokenAsync(token, cancellationToken) switch
        {
            OAuthTokenRedeemed => true,
            OAuthTokenReplayed => await DenyFamilyAsync(token, cancellationToken),
            SystemStorageError failure => throw new OAuthStorageException(failure.Message),
        };
    }

    private async ValueTask<bool> DenyFamilyAsync(OAuthToken token, CancellationToken cancellationToken) =>
        await grants.DenyTokenFamilyAsync(token, cancellationToken) is { } failure
            ? throw new OAuthStorageException(failure.Message)
            : false;
}
