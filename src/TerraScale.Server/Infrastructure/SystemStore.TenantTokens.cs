using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Server.Infrastructure;

public sealed partial class SystemStore
{
    private const string TokenRefused = "Tenant token is no longer valid: its key was revoked, rotated or expired.";

    internal ValueTask<CallerIdentity> AuthenticateTenantTokenAsync(ReadOnlySpan<char> token, CancellationToken cancellationToken)
    {
        return TenantTokens.Parse(token) switch
        {
            TenantTokenClaims claims => AuthenticateTenantClaimsAsync(claims, cancellationToken),
            TenantTokenMalformed malformed => ValueTask.FromResult<CallerIdentity>(new UnauthorizedCaller(malformed.Reason)),
        };
    }

    private ValueTask<CallerIdentity> AuthenticateTenantClaimsAsync(TenantTokenClaims claims, CancellationToken cancellationToken)
    {
        if (TenantTokens.LifetimeProblem(claims.IssuedAt, claims.ExpiresAt, timeProvider.GetUtcNow().ToUnixTimeSeconds()) is { } problem)
        {
            return ValueTask.FromResult<CallerIdentity>(new UnauthorizedCaller(problem));
        }

        if (authCache.FindTokenSigner(claims.KeyId) is { } cached && authCache.FindTenantCutoff(claims.TenantId) is { } cutoff)
        {
            return ValueTask.FromResult(AdmitTenantToken(cached, cutoff, claims));
        }

        return AuthenticateTenantTokenSlowAsync(claims, cancellationToken);
    }

    private async ValueTask<CallerIdentity> AuthenticateTenantTokenSlowAsync(TenantTokenClaims claims, CancellationToken cancellationToken)
    {
        var cutoff = authCache.FindTenantCutoff(claims.TenantId) is { } known
            ? known
            : await LoadTenantCutoffAsync(claims.TenantId, cancellationToken) switch
            {
                TenantTokenCutoff loaded => loaded,
                SystemStorageError => (TenantTokenCutoff?)null,
            };
        if (cutoff is not { } notBefore)
        {
            return new UnauthorizedCaller("Auth storage unavailable.");
        }

        if (authCache.FindTokenSigner(claims.KeyId) is { } cached)
        {
            return AdmitTenantToken(cached, notBefore, claims);
        }

        return await LoadTokenSignerAsync(claims.KeyId, cancellationToken) switch
        {
            TokenSigner loaded => AdmitTenantToken(loaded, notBefore, claims),
            UnauthorizedCaller failure => failure,
        };
    }

    private readonly union TokenSignerOutcome(TokenSigner, UnauthorizedCaller);

    private async ValueTask<TokenSignerOutcome> LoadTokenSignerAsync(string keyId, CancellationToken cancellationToken)
    {
        var epoch = authCache.Epoch;
        var found = await engine.GetDocumentAsync(SystemDb, ApiKeysCol, keyId, cancellationToken: cancellationToken);
        return found switch
        {
            StoredDocument doc => await ReadKeyLedgerAsync(doc.Id, null, cancellationToken) switch
            {
                ApiKeyLedgerState state => await RememberProjectSignerAsync(doc, state, epoch, cancellationToken),
                SystemStorageError => new UnauthorizedCaller("Auth storage unavailable."),
            },
            DocumentNotFound => authCache.RememberTokenSigner(keyId, new TokenSigner(InactiveSigner(keyId), Active: false), epoch),
            CollectionNotFound => new UnauthorizedCaller("Auth store unavailable."),
            EngineValidationFailure => new UnauthorizedCaller(TokenRefused),
            StorageFailure => new UnauthorizedCaller("Auth storage unavailable."),
        };
    }

    private async ValueTask<TokenSignerOutcome> RememberProjectSignerAsync(StoredDocument doc, ApiKeyLedgerState state, AuthCacheEpoch epoch, CancellationToken cancellationToken) =>
        await ReadKeyProjectAsync(GetString(doc, "project_id"), cancellationToken) switch
        {
            bool live => authCache.RememberTokenSigner(doc.Id, new TokenSigner(ToCachedApiKey(doc, state.LastUsedAt), live && !state.Revoked), epoch),
            SystemStorageError => new UnauthorizedCaller("Auth storage unavailable."),
        };

    private static CachedApiKey InactiveSigner(string keyId) =>
        new(keyId, string.Empty, string.Empty, ApiKeyScopes.None, null, null, null);

    private CallerIdentity AdmitTenantToken(TokenSigner signer, TenantTokenCutoff cutoff, TenantTokenClaims claims)
    {
        var key = signer.Key;
        if (!signer.Active)
        {
            return new UnauthorizedCaller(TokenRefused) { Code = UnauthorizedCaller.RevokedCode };
        }

        if (claims.IssuedAt <= cutoff.NotBefore)
        {
            return new UnauthorizedCaller("Tenant token was issued before its tenant was deleted.") { Code = UnauthorizedCaller.RevokedCode };
        }

        if (key.TokenKey is not { } signingKey
            || !string.Equals(key.ProjectId, claims.ProjectId, StringComparison.Ordinal)
            || !TenantTokens.SignatureMatches(signingKey, claims))
        {
            return new UnauthorizedCaller(TokenRefused);
        }

        var admitted = AdmitApiKey(key);
        if (admitted is not AuthenticatedApiKey parent)
        {
            return admitted;
        }

        if ((claims.Scopes & ~TenantTokens.AllowedScopes) != ApiKeyScopes.None || (claims.Scopes & ~parent.Scopes) != ApiKeyScopes.None)
        {
            return new UnauthorizedCaller("Tenant token asks for scopes its key no longer holds.");
        }

        if (!parent.TenantAccess.MayMatchTenantId(claims.TenantId))
        {
            return new UnauthorizedCaller("Tenant token names a tenant its key can no longer reach.");
        }

        return parent with
        {
            Scopes = claims.Scopes,
            ProjectDatabases = false,
            TokenTenantId = claims.TenantId,
            TokenExpiresAt = DateTimeOffset.FromUnixTimeSeconds(claims.ExpiresAt),
        };
    }

    public TenantTokenIssueOutcome IssueTenantToken(AuthenticatedApiKey caller, TenantInfo tenant, IReadOnlyList<string>? requestedScopes, int? lifetimeSeconds)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        if (caller.IsTenantToken)
        {
            return new TenantTokenRefused(StatusCodes.Status403Forbidden, "tenant_token_scope", "A tenant token cannot issue tenant tokens.");
        }

        if (authCache.FindTokenSigner(caller.KeyId) is not { Active: true, Key.TokenKey: { } signingKey })
        {
            return new TenantTokenRefused(
                StatusCodes.Status409Conflict,
                "key_cannot_issue_tokens",
                "This key was created before tenant tokens existed. Rotate it or create a new key to issue tenant tokens.");
        }

        if (!caller.TenantAccess.Matches(tenant))
        {
            return new TenantTokenRefused(StatusCodes.Status404NotFound, "tenant_not_found", $"Tenant '{tenant.Id}' not found.");
        }

        var lifetime = lifetimeSeconds ?? TenantTokens.DefaultLifetimeSeconds;
        if (lifetime is < TenantTokens.MinLifetimeSeconds or > TenantTokens.MaxLifetimeSeconds)
        {
            return new TenantTokenRefused(
                StatusCodes.Status400BadRequest,
                "validation_error",
                $"ttlSeconds must be between {TenantTokens.MinLifetimeSeconds} and {TenantTokens.MaxLifetimeSeconds}.");
        }

        var scopes = caller.Scopes & TenantTokens.AllowedScopes;
        if (requestedScopes is { Count: > 0 })
        {
            var parsed = ApiKeyScopePolicy.Parse(requestedScopes);
            if (parsed is not ApiKeyScopesParsed { Scopes: var wanted } || (wanted & ~TenantTokens.AllowedScopes) != ApiKeyScopes.None)
            {
                return new TenantTokenRefused(StatusCodes.Status400BadRequest, "validation_error", "Tenant token scopes may only be db:read, db:write, db:admin and live:subscribe.");
            }

            if ((wanted & ~caller.Scopes) != ApiKeyScopes.None)
            {
                return new TenantTokenRefused(StatusCodes.Status403Forbidden, "insufficient_scope", "A tenant token cannot hold scopes its key does not hold.");
            }

            scopes = wanted;
        }

        if (scopes == ApiKeyScopes.None)
        {
            return new TenantTokenRefused(StatusCodes.Status403Forbidden, "insufficient_scope", "This key holds none of db:read, db:write, db:admin or live:subscribe.");
        }

        var now = timeProvider.GetUtcNow().ToUnixTimeSeconds();
        var expires = now + lifetime;
        var token = TenantTokens.Mint(signingKey, caller.KeyId, caller.ProjectId, tenant.Id, scopes, now, expires);
        return new IssuedTenantToken(token, DateTimeOffset.FromUnixTimeSeconds(expires), ApiKeyScopePolicy.ToNames(scopes));
    }

    public async ValueTask EnsureTokenSignerAsync(string keyId, CancellationToken cancellationToken)
    {
        if (authCache.FindTokenSigner(keyId) is null)
        {
            _ = await LoadTokenSignerAsync(keyId, cancellationToken);
        }
    }

    public bool CanIssueTenantTokens(string keyId) =>
        authCache.FindTokenSigner(keyId) is { Active: true, Key.TokenKey: not null };
}
