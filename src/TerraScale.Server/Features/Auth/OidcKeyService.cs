using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using OpenIddict.Abstractions;
using OpenIddict.Server;
using TerraScale.Server.Features.Auth.OAuth;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public readonly record struct ValidatedOidcToken(string Subject, string ClientId, string Scope, string? Family = null);

public readonly record struct InvalidOidcToken(string Reason);

public readonly union ValidateJwtOutcome(ValidatedOidcToken, InvalidOidcToken, SystemStorageError);

public sealed class OidcKeyService(
    AuthStore authStore,
    OAuthGrantStore grants,
    AuthLedger ledger,
    OAuthIssuerNode issuer,
    IOptionsMonitorCache<OpenIddictServerOptions> serverOptions,
    CryptoService crypto,
    ServerConfig config,
    TimeProvider timeProvider) : IDisposable, IServerInitializer
{
    int IServerInitializer.Order => 20;

    async ValueTask<StartupOutcome> IServerInitializer.InitializeServerAsync(CancellationToken cancellationToken) =>
        await InitializeAsync(cancellationToken) switch
        {
            AuthReady => new StartupReady(),
            AuthInitializeFailed failed => new StartupFailed(failed.Component, failed.Reason),
        };
    public const string Algorithm = SecurityAlgorithms.RsaSha256;
    public const string AccessTokenType = "at+jwt";

    private const int RsaKeySize = 2048;
    private const string AuthorizationIdClaim = OpenIddictConstants.Claims.Private.AuthorizationId;

    private static readonly TimeSpan AllowedClockSkew = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan KeyReloadInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan UnknownKidReloadInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RetiredKeyGrace = TimeSpan.FromMinutes(5);

    private readonly Lock _gate = new();
    private readonly JsonWebTokenHandler _handler = new();
    private SigningMaterial[] _keys = [];
    private DateTimeOffset _loadedAt = DateTimeOffset.MinValue;
    private DateTimeOffset _lastUnknownKidReload = DateTimeOffset.MinValue;
    private int _reloading;
    private readonly List<(SigningMaterial Material, DateTimeOffset RetiredAt)> _retired = [];
    private bool _disposed;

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

    public async ValueTask<JwksResponse> GetJwksAsync(CancellationToken cancellationToken)
    {
        await ReloadIfStaleAsync(cancellationToken);
        return new JwksResponse(CurrentKeys().Select(key => key.Jwk).ToArray());
    }

    public IReadOnlyList<SecurityKey> SigningKeys() => [.. CurrentKeys().Select(static key => (SecurityKey)key.SecurityKey)];

    public IEnumerable<SecurityKey> ResolveSigningKeys(string? kid)
    {
        var keys = CurrentKeys();
        return [.. keys.Where(key => string.Equals(key.Jwk.Kid, kid, StringComparison.Ordinal)).Concat(keys.Where(key => !string.Equals(key.Jwk.Kid, kid, StringComparison.Ordinal))).Select(static key => (SecurityKey)key.SecurityKey)];
    }

    public async ValueTask RefreshTokenKeysAsync(string token, CancellationToken cancellationToken)
    {
        await ReloadIfStaleAsync(cancellationToken);
        if (TryReadKeyId(token) is { } kid && !HasKey(kid))
        {
            await ReloadForUnknownKidAsync(cancellationToken);
        }
    }

    public async ValueTask<ValidateJwtOutcome> ValidateAccessTokenAsync(string token, CancellationToken cancellationToken)
    {
        await RefreshTokenKeysAsync(token, cancellationToken);
        var parameters = new TokenValidationParameters
        {
            ValidIssuer = config.Oidc.Issuer,
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidAudience = config.Oidc.Issuer,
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

        if (!result.Claims.TryGetValue("sub", out var subjectClaim) || subjectClaim is not string subject
            || !result.Claims.TryGetValue("client_id", out var clientClaim) || clientClaim is not string clientId
            || !result.Claims.TryGetValue("scope", out var scopeClaim) || scopeClaim is not string scope)
        {
            return new InvalidOidcToken("Access token is missing required claims.");
        }

        var tokenClaims = (IReadOnlyDictionary<string, object>)result.Claims;
        var authorizationId = tokenClaims.GetValueOrDefault(AuthorizationIdClaim) as string;
        if (authorizationId is { Length: > 0 })
        {
            var authorization = await FindAuthorizationAsync(authorizationId, result, cancellationToken);
            if (authorization is not OAuthGrantMissing)
            {
                return authorization switch
                {
                    OAuthAuthorization found when found.Status == OpenIddictConstants.Statuses.Valid
                        && string.Equals(found.Subject, subject, StringComparison.Ordinal)
                        && string.Equals(found.ClientId, clientId, StringComparison.Ordinal) => new ValidatedOidcToken(subject, clientId, scope, authorizationId),
                    OAuthAuthorization or OAuthGrantMissing => new InvalidOidcToken("Access token was revoked."),
                    SystemStorageError failure => failure,
                };
            }
        }

        if (tokenClaims.GetValueOrDefault("fid") is not string { Length: > 0 } family
            || (authorizationId is not null && authorizationId != family)
            || tokenClaims.GetValueOrDefault("fhlc") is not string stamp
            || !long.TryParse(stamp, NumberStyles.None, CultureInfo.InvariantCulture, out var hlc)
            || tokenClaims.GetValueOrDefault("cfp") is not string { Length: > 0 } bound
            || tokenClaims.GetValueOrDefault(authorizationId is null ? "jti" : "ts_binding") is not string { Length: > 0 } binding)
        {
            return new InvalidOidcToken("Access token is not bound to an authorization.");
        }

        return await ledger.IsGrantDeniedAsync(family, clientId, subject, hlc, new BoundGrantFingerprint(binding, bound), cancellationToken) switch
        {
            bool denied when denied => new InvalidOidcToken("Access token was revoked."),
            bool => new ValidatedOidcToken(subject, clientId, scope, family),
            SystemStorageError failure => failure,
        };
    }

    private async ValueTask<OAuthAuthorizationLookup> FindAuthorizationAsync(string id, TokenValidationResult token, CancellationToken cancellationToken)
    {
        var found = await grants.FindAuthorizationAsync(id, cancellationToken);
        return found is OAuthGrantMissing
            && token.SecurityToken is JsonWebToken jwt
            && jwt.TryGetPayloadValue<string>(OAuthIssuerNode.Claim, out var node)
            && issuer.IsRecent(jwt.IssuedAt)
            && await issuer.CatchUpAsync(node, cancellationToken)
                ? await grants.FindAuthorizationAsync(id, cancellationToken)
                : found;
    }

    internal async ValueTask ReloadIfStaleAsync(CancellationToken cancellationToken)
    {
        bool stale;
        lock (_gate)
        {
            stale = timeProvider.GetUtcNow() - _loadedAt >= KeyReloadInterval;
        }

        if (stale)
        {
            await ReloadAsync(cancellationToken);
        }
    }

    private async ValueTask ReloadForUnknownKidAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        lock (_gate)
        {
            if (now - _lastUnknownKidReload < UnknownKidReloadInterval)
            {
                return;
            }

            _lastUnknownKidReload = now;
        }

        await ReloadAsync(cancellationToken);
    }

    private async ValueTask ReloadAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _reloading, 1) == 1)
        {
            return;
        }

        try
        {
            var listed = await authStore.ListActiveSigningKeysAsync(cancellationToken);
            var merged = listed switch
            {
                IReadOnlyList<StoredSigningKey> stored => MergeKeys(stored),
                SystemStorageError => null,
            };
            lock (_gate)
            {
                var now = timeProvider.GetUtcNow();
                if (merged is { Length: > 0 } && !_keys.SequenceEqual(merged))
                {
                    RetireDroppedKeys(_keys, merged, now);
                    _keys = merged;
                    serverOptions.TryRemove(Options.DefaultName);
                }

                DisposeExpiredRetiredKeys(now);
                _loadedAt = now;
            }
        }
        finally
        {
            Volatile.Write(ref _reloading, 0);
        }
    }

    private SigningMaterial[] MergeKeys(IReadOnlyList<StoredSigningKey> stored)
    {
        SigningMaterial[] current;
        lock (_gate)
        {
            current = _keys;
        }

        var known = current.ToDictionary(static key => key.Jwk.Kid, StringComparer.Ordinal);
        var merged = new List<SigningMaterial>(stored.Count);
        foreach (var key in stored)
        {
            if (known.TryGetValue(key.Kid, out var existing))
            {
                merged.Add(existing);
                continue;
            }

            var imported = ImportStoredKey(key);
            if (imported is SigningMaterial material)
            {
                merged.Add(material);
            }
        }

        return [.. merged];
    }

    private void RetireDroppedKeys(SigningMaterial[] previous, SigningMaterial[] next, DateTimeOffset now)
    {
        foreach (var key in previous)
        {
            if (!next.Any(candidate => ReferenceEquals(candidate, key)))
            {
                _retired.Add((key, now));
            }
        }
    }

    private void DisposeExpiredRetiredKeys(DateTimeOffset now)
    {
        for (var i = _retired.Count - 1; i >= 0; i--)
        {
            if (now - _retired[i].RetiredAt >= RetiredKeyGrace)
            {
                _retired[i].Material.SecurityKey.Rsa.Dispose();
                _retired.RemoveAt(i);
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            foreach (var key in _keys)
            {
                key.SecurityKey.Rsa.Dispose();
            }

            foreach (var (material, _) in _retired)
            {
                material.SecurityKey.Rsa.Dispose();
            }

            _retired.Clear();
            _keys = [];
        }
    }

    private bool HasKey(string kid)
    {
        lock (_gate)
        {
            return _keys.Any(key => string.Equals(key.Jwk.Kid, kid, StringComparison.Ordinal));
        }
    }

    private static string? TryReadKeyId(string token)
    {
        try
        {
            return new JsonWebToken(token).Kid is { Length: > 0 } kid ? kid : null;
        }
        catch (Exception exception) when (exception is ArgumentException or SecurityTokenException)
        {
            return null;
        }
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
            _loadedAt = timeProvider.GetUtcNow();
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
