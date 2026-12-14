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

public sealed class OAuthConsentTokens(CryptoService crypto, ServerConfig config, TimeProvider timeProvider, AuthStore authStore)
{
    public const int MaxConsumedTracked = 100_000;

    private const int MaxTokenLength = 8192;

    private readonly Lock _consumedGate = new();
    private readonly Dictionary<string, long> _consumed = new(StringComparer.Ordinal);
    private readonly PriorityQueue<string, long> _consumedExpiry = new();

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

    public async ValueTask<OAuthConsentVerifyOutcome> VerifyAsync(string token, string userId, string sessionToken, CancellationToken cancellationToken)
    {
        var verified = Verify(token, userId, sessionToken);
        if (verified is not OAuthConsentPayload payload)
        {
            return verified;
        }

        var consumed = await authStore.IsConsentConsumedAsync(payload.Jti, cancellationToken);
        return consumed switch
        {
            bool used when used => new OAuthConsentInvalid("The consent request was already used. Start the sign-in again from the application."),
            bool => payload,
            SystemStorageError => new OAuthConsentInvalid("The consent request could not be verified. Try again in a moment."),
        };
    }

    public async ValueTask<ConsentConsumedOutcome> TryConsumeAsync(OAuthConsentPayload payload, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (!TryConsume(payload))
        {
            return false;
        }

        return await authStore.TryConsumeConsentAsync(
            payload.Jti,
            DateTimeOffset.FromUnixTimeSeconds(payload.ExpiresAt),
            cancellationToken);
    }

    public OAuthConsentVerifyOutcome ReadSigned(string token)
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

        return payload.ExpiresAt <= timeProvider.GetUtcNow().ToUnixTimeSeconds()
            ? new OAuthConsentInvalid("The consent request expired. Start the sign-in again from the application.")
            : payload;
    }

    private OAuthConsentVerifyOutcome Verify(string token, string userId, string sessionToken) =>
        ReadSigned(token) switch
        {
            OAuthConsentPayload payload when !string.Equals(payload.UserId, userId, StringComparison.Ordinal)
                || !FixedEquals(payload.SessionBinding, SessionBinding(sessionToken)) =>
                new OAuthConsentInvalid("The consent request belongs to a different session."),
            OAuthConsentPayload payload when IsConsumed(payload.Jti) =>
                new OAuthConsentInvalid("The consent request was already used. Start the sign-in again from the application."),
            OAuthConsentPayload payload => payload,
            OAuthConsentInvalid invalid => invalid,
        };

    private bool TryConsume(OAuthConsentPayload payload)
    {
        var now = timeProvider.GetUtcNow().ToUnixTimeSeconds();
        lock (_consumedGate)
        {
            PruneConsumed(now);
            if (_consumed.ContainsKey(payload.Jti))
            {
                return false;
            }

            while (_consumed.Count >= MaxConsumedTracked && _consumedExpiry.TryDequeue(out var evicted, out _))
            {
                _consumed.Remove(evicted);
            }

            _consumed[payload.Jti] = payload.ExpiresAt;
            _consumedExpiry.Enqueue(payload.Jti, payload.ExpiresAt);
            return true;
        }
    }

    public int ConsumedTracked
    {
        get
        {
            lock (_consumedGate)
            {
                return _consumed.Count;
            }
        }
    }

    private bool IsConsumed(string jti)
    {
        lock (_consumedGate)
        {
            return _consumed.TryGetValue(jti, out var expiresAt) && expiresAt > timeProvider.GetUtcNow().ToUnixTimeSeconds();
        }
    }

    private void PruneConsumed(long now)
    {
        while (_consumedExpiry.TryPeek(out var jti, out var expiresAt) && expiresAt <= now)
        {
            _consumedExpiry.Dequeue();
            _consumed.Remove(jti);
        }
    }

    public string CsrfToken(string consentToken, string sessionToken) =>
        CryptoService.Base64UrlEncode(crypto.SignConsent(Encoding.UTF8.GetBytes($"csrf|{SessionBinding(sessionToken)}|{consentToken}")));

    public bool VerifyCsrf(string consentToken, string sessionToken, string csrfToken) =>
        csrfToken.Length > 0 && FixedEquals(CsrfToken(consentToken, sessionToken), csrfToken);

    private string SessionBinding(string sessionToken) => crypto.HashToken($"consent-session|{sessionToken}");

    private static bool FixedEquals(string left, string right) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(left), Encoding.UTF8.GetBytes(right));
}
