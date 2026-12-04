using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed record OAuthConsentPayload(
    string ClientId,
    string RedirectUri,
    string Scope,
    string? State,
    string? Nonce,
    string CodeChallenge,
    string CodeChallengeMethod,
    string UserId,
    string SessionBinding,
    long ExpiresAt,
    string Jti);

public sealed record OAuthConsentRequestParameters(
    string ClientId,
    string RedirectUri,
    string Scope,
    string? State,
    string? Nonce,
    string CodeChallenge,
    string CodeChallengeMethod);

public readonly record struct OAuthConsentInvalid(string Reason);

public readonly union OAuthConsentVerifyOutcome(OAuthConsentPayload, OAuthConsentInvalid);

public sealed class OAuthConsentTokens(CryptoService crypto, ServerConfig config, TimeProvider timeProvider)
{
    private const int MaxTokenLength = 8192;

    public string Issue(OAuthConsentRequestParameters request, string userId, string sessionToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var payload = new OAuthConsentPayload(
            request.ClientId,
            request.RedirectUri,
            request.Scope,
            request.State,
            request.Nonce,
            request.CodeChallenge,
            request.CodeChallengeMethod,
            userId,
            SessionBinding(sessionToken),
            timeProvider.GetUtcNow().Add(config.Oidc.AuthCodeLifetime).ToUnixTimeSeconds(),
            crypto.GenerateUrlSafeToken(16));
        var body = JsonSerializer.SerializeToUtf8Bytes(payload, ServerJson.Options);
        return $"{CryptoService.Base64UrlEncode(body)}.{CryptoService.Base64UrlEncode(crypto.SignConsent(body))}";
    }

    public OAuthConsentVerifyOutcome Verify(string token, string userId, string sessionToken)
    {
        if (token.Length is 0 or > MaxTokenLength || token.Split('.') is not [var encodedBody, var encodedSignature])
        {
            return new OAuthConsentInvalid("The consent request is malformed.");
        }
        if (!CryptoService.TryBase64UrlDecode(encodedBody, out var body)
            || !CryptoService.TryBase64UrlDecode(encodedSignature, out var signature)
            || !crypto.VerifyConsentSignature(body, signature))
        {
            return new OAuthConsentInvalid("The consent request signature is invalid.");
        }

        OAuthConsentPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<OAuthConsentPayload>(body, ServerJson.Options);
        }
        catch (JsonException)
        {
            return new OAuthConsentInvalid("The consent request payload is invalid.");
        }

        if (payload is null)
        {
            return new OAuthConsentInvalid("The consent request payload is empty.");
        }
        if (payload.ExpiresAt <= timeProvider.GetUtcNow().ToUnixTimeSeconds())
        {
            return new OAuthConsentInvalid("The consent request expired. Start the sign-in again from the application.");
        }
        if (!string.Equals(payload.UserId, userId, StringComparison.Ordinal)
            || !FixedEquals(payload.SessionBinding, SessionBinding(sessionToken)))
        {
            return new OAuthConsentInvalid("The consent request belongs to a different session.");
        }

        return payload;
    }

    public string CsrfToken(string consentToken, string sessionToken) =>
        CryptoService.Base64UrlEncode(crypto.SignConsent(Encoding.UTF8.GetBytes($"csrf|{SessionBinding(sessionToken)}|{consentToken}")));

    public bool VerifyCsrf(string consentToken, string sessionToken, string csrfToken) =>
        csrfToken.Length > 0 && FixedEquals(CsrfToken(consentToken, sessionToken), csrfToken);

    private string SessionBinding(string sessionToken) => crypto.HashToken($"consent-session|{sessionToken}");

    private static bool FixedEquals(string left, string right) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(left), Encoding.UTF8.GetBytes(right));
}
