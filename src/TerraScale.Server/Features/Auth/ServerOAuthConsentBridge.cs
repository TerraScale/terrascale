using Microsoft.AspNetCore.WebUtilities;
using TerraScale.Ui.Runtime;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class ServerOAuthConsentBridge(AuthStore authStore, OAuthConsentTokens consentTokens) : IOAuthConsentBridge
{
    public async ValueTask<OAuthConsentLookup> LookupAsync(
        string userId,
        string sessionToken,
        string requestToken,
        CancellationToken cancellationToken)
    {
        if (requestToken.Length == 0)
        {
            return new OAuthConsentRejected("The authorization request is missing. Return to the application and start sign-in again.");
        }

        var verified = await consentTokens.VerifyAsync(requestToken, userId, sessionToken, cancellationToken);
        return verified switch
        {
            OAuthConsentPayload payload => await ForClientAsync(payload, requestToken, sessionToken, cancellationToken),
            OAuthConsentInvalid invalid => new OAuthConsentRejected(invalid.Reason),
        };
    }

    private async ValueTask<OAuthConsentLookup> ForClientAsync(
        OAuthConsentPayload payload,
        string requestToken,
        string sessionToken,
        CancellationToken cancellationToken)
    {
        var lookup = await authStore.GetOAuthClientByClientIdAsync(payload.ClientId, cancellationToken);
        return lookup switch
        {
            OAuthClientRecord client => new OAuthConsentView(
                client.Info.Name,
                client.Info.ClientId,
                payload.RedirectUri,
                OAuthScopes.Parse(payload.Scope),
                requestToken,
                consentTokens.CsrfToken(requestToken, sessionToken),
                QueryHelpers.AddQueryString("/oauth/authorize", new Dictionary<string, string?>
                {
                    ["client_id"] = payload.ClientId,
                    ["redirect_uri"] = payload.RedirectUri,
                    ["response_type"] = "code",
                    ["scope"] = payload.Scope,
                    ["state"] = payload.State,
                    ["nonce"] = payload.Nonce,
                    ["code_challenge"] = payload.CodeChallenge,
                    ["code_challenge_method"] = payload.CodeChallengeMethod,
                })),
            OAuthClientNotFound => new OAuthConsentRejected("The application requesting access no longer exists."),
            SystemStorageError => new OAuthConsentRejected("The authorization request could not be loaded. Try again in a moment."),
        };
    }
}
