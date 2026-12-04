using System.Security.Cryptography;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public readonly record struct ValidatedOidcToken(string Subject, string ClientId, string Scope);

public readonly record struct InvalidOidcToken(string Reason);

public readonly union ValidateJwtOutcome(ValidatedOidcToken, InvalidOidcToken);

public sealed class OidcKeyService(AuthStore authStore, CryptoService crypto, ServerConfig config, TimeProvider timeProvider)
{
    public const string Algorithm = SecurityAlgorithms.RsaSha256;
    public const string AccessTokenType = "at+jwt";
    public const string IdTokenType = "JWT";

    private const int RsaKeySize = 2048;

    private static readonly TimeSpan AllowedClockSkew = TimeSpan.FromSeconds(30);

    private readonly Lock _gate = new();
    private readonly JsonWebTokenHandler _handler = new();
    private SigningMaterial[] _keys = [];

    private sealed record SigningMaterial(RsaSecurityKey SecurityKey, JwkKey Jwk);

    private readonly record struct KeyImportFailed(string Reason);

    private readonly union KeyImportOutcome(SigningMaterial, KeyImportFailed);

    public async ValueTask<AuthInitializeOutcome> InitializeAsync(CancellationToken cancellationToken)
    {
        var listed = await authStore.ListActiveSigningKeysAsync(cancellationToken);
        return listed switch
        {
            IReadOnlyList<StoredSigningKey> stored when stored.Count > 0 => LoadKeys(stored),
            IReadOnlyList<StoredSigningKey> => await GenerateKeyAsync(cancellationToken),
            SystemStorageError s => new AuthInitializeFailed(nameof(OidcKeyService), s.Message),
        };
    }

    public JwksResponse GetJwks() => new(CurrentKeys().Select(key => key.Jwk).ToArray());

    public string CreateAccessToken(UserInfo user, string clientId, string scope)
    {
        var now = timeProvider.GetUtcNow();
        return Sign(
            clientId,
            now,
            now.Add(config.Oidc.AccessTokenLifetime),
            AccessTokenType,
            new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["sub"] = user.Id,
                ["email"] = user.Email,
                ["name"] = user.Name,
                ["scope"] = scope,
                ["client_id"] = clientId,
                ["jti"] = crypto.GenerateUrlSafeToken(16),
            });
    }

    public string CreateIdToken(UserInfo user, string clientId, string? nonce)
    {
        var now = timeProvider.GetUtcNow();
        var claims = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["sub"] = user.Id,
            ["email"] = user.Email,
            ["email_verified"] = true,
            ["name"] = user.Name,
        };
        if (nonce is { Length: > 0 })
        {
            claims["nonce"] = nonce;
        }

        return Sign(clientId, now, now.Add(config.Oidc.AccessTokenLifetime), IdTokenType, claims);
    }

    public async ValueTask<ValidateJwtOutcome> ValidateAccessTokenAsync(string token, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var parameters = new TokenValidationParameters
        {
            ValidIssuer = config.Oidc.Issuer,
            ValidateIssuer = true,
            ValidateAudience = false,
            ValidateLifetime = true,
            RequireExpirationTime = true,
            RequireSignedTokens = true,
            ValidateIssuerSigningKey = true,
            IssuerSigningKeys = CurrentKeys().Select(key => key.SecurityKey).ToArray(),
            ValidAlgorithms = [Algorithm],
            ValidTypes = [AccessTokenType],
            ClockSkew = AllowedClockSkew,
            LifetimeValidator = (notBefore, expires, _, _) => IsWithinLifetime(notBefore, expires),
        };

        TokenValidationResult result;
        try
        {
            result = await _handler.ValidateTokenAsync(token, parameters);
        }
        catch (Exception exception) when (exception is ArgumentException or SecurityTokenException)
        {
            return new InvalidOidcToken("Access token is malformed.");
        }

        if (!result.IsValid)
        {
            return new InvalidOidcToken("Access token is invalid or expired.");
        }

        return result.Claims.TryGetValue("sub", out var subjectClaim) && subjectClaim is string subject
            && result.Claims.TryGetValue("client_id", out var clientClaim) && clientClaim is string clientId
            && result.Claims.TryGetValue("scope", out var scopeClaim) && scopeClaim is string scope
            ? new ValidatedOidcToken(subject, clientId, scope)
            : new InvalidOidcToken("Access token is missing required claims.");
    }

    private string Sign(
        string audience,
        DateTimeOffset issuedAt,
        DateTimeOffset expires,
        string tokenType,
        Dictionary<string, object> claims)
    {
        var signingKey = CurrentKeys()[0];
        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = config.Oidc.Issuer,
            Audience = audience,
            IssuedAt = issuedAt.UtcDateTime,
            NotBefore = issuedAt.UtcDateTime,
            Expires = expires.UtcDateTime,
            TokenType = tokenType,
            SigningCredentials = new SigningCredentials(signingKey.SecurityKey, Algorithm),
            Claims = claims,
        };
        return _handler.CreateToken(descriptor);
    }

    private bool IsWithinLifetime(DateTime? notBefore, DateTime? expires)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        return expires is { } expiresAt
            && expiresAt.ToUniversalTime() > now - AllowedClockSkew
            && (notBefore is not { } notBeforeAt || notBeforeAt.ToUniversalTime() <= now + AllowedClockSkew);
    }

    private SigningMaterial[] CurrentKeys()
    {
        lock (_gate)
        {
            return _keys.Length > 0
                ? _keys
                : throw new InvalidOperationException("OidcKeyService.InitializeAsync must complete before tokens are issued or validated.");
        }
    }

    private AuthInitializeOutcome Activate(SigningMaterial[] keys)
    {
        lock (_gate)
        {
            _keys = keys;
        }

        return new AuthReady(nameof(OidcKeyService));
    }

    private AuthInitializeOutcome LoadKeys(IReadOnlyList<StoredSigningKey> stored)
    {
        var imported = stored.Select(ImportStoredKey).ToArray();
        var failures = imported
            .Select(outcome => outcome switch
            {
                SigningMaterial => null,
                KeyImportFailed failed => failed.Reason,
            })
            .OfType<string>()
            .ToArray();
        if (failures.Length > 0)
        {
            return new AuthInitializeFailed(nameof(OidcKeyService), string.Join("; ", failures));
        }

        var keys = imported
            .Select(outcome => outcome switch
            {
                SigningMaterial key => key,
                KeyImportFailed => null,
            })
            .OfType<SigningMaterial>()
            .ToArray();
        return Activate(keys);
    }

    private KeyImportOutcome ImportStoredKey(StoredSigningKey stored)
    {
        var decrypted = crypto.DecryptSecret(stored.EncryptedPrivatePem);
        return decrypted switch
        {
            string pem => ImportPem(stored.Kid, pem),
            SecretDecryptFailed failed => new KeyImportFailed($"Signing key '{stored.Kid}' could not be decrypted: {failed.Reason}"),
        };
    }

    private async ValueTask<AuthInitializeOutcome> GenerateKeyAsync(CancellationToken cancellationToken)
    {
        var created = CreateSigningMaterial(crypto.GenerateUrlSafeToken(16), RSA.Create(RsaKeySize));
        return created switch
        {
            SigningMaterial key => await PersistGeneratedKeyAsync(key, cancellationToken),
            KeyImportFailed failed => new AuthInitializeFailed(nameof(OidcKeyService), failed.Reason),
        };
    }

    private async ValueTask<AuthInitializeOutcome> PersistGeneratedKeyAsync(SigningMaterial key, CancellationToken cancellationToken)
    {
        var encryptedPem = crypto.EncryptSecret(key.SecurityKey.Rsa.ExportPkcs8PrivateKeyPem());
        var saved = await authStore.SaveSigningKeyAsync(key.Jwk, encryptedPem, cancellationToken);
        return saved switch
        {
            StoredSigningKey => Activate([key]),
            SystemStorageError s => new AuthInitializeFailed(nameof(OidcKeyService), s.Message),
        };
    }

    private static KeyImportOutcome ImportPem(string kid, string pem)
    {
        var rsa = RSA.Create();
        try
        {
            rsa.ImportFromPem(pem);
        }
        catch (Exception exception) when (exception is ArgumentException or CryptographicException)
        {
            rsa.Dispose();
            return new KeyImportFailed($"Signing key '{kid}' PEM could not be imported: {exception.Message}");
        }

        return CreateSigningMaterial(kid, rsa);
    }

    private static KeyImportOutcome CreateSigningMaterial(string kid, RSA rsa)
    {
        var parameters = rsa.ExportParameters(includePrivateParameters: false);
        if (parameters.Modulus is not { Length: > 0 } modulus || parameters.Exponent is not { Length: > 0 } exponent)
        {
            return new KeyImportFailed($"Signing key '{kid}' has no RSA public parameters.");
        }

        var jwk = new JwkKey(
            "RSA",
            "sig",
            Algorithm,
            kid,
            CryptoService.Base64UrlEncode(modulus),
            CryptoService.Base64UrlEncode(exponent));
        return new SigningMaterial(new RsaSecurityKey(rsa) { KeyId = kid }, jwk);
    }
}
