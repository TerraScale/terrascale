using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed record PendingAuthCode(
    string ClientId,
    string UserId,
    string RedirectUri,
    string Scope,
    string CodeChallenge,
    string CodeChallengeMethod,
    string? Nonce,
    string FamilyId);

public readonly record struct IssuedAuthCode(string Code);

public readonly union AuthCodeCreateOutcome(IssuedAuthCode, SystemStorageError);

public readonly record struct AuthCodeGrant(string UserId, string Scope, string? Nonce, string FamilyId, long FamilyHlc, string? CredentialFingerprint);

public readonly record struct AuthCodeInvalid(string Reason);

public readonly union AuthCodeConsumeOutcome(AuthCodeGrant, AuthCodeInvalid, SystemStorageError);

public readonly record struct IssuedRefreshToken(string Token);

public readonly union RefreshTokenIssueOutcome(IssuedRefreshToken, RefreshTokenInvalid, SystemStorageError);

public readonly record struct RotatedRefreshToken(string UserId, string GrantedScope, string IssuedScope, string Token, OAuthGrantOrigin Origin);

public readonly record struct RefreshTokenInvalid(string Reason);

public readonly record struct RefreshScopeInvalid(string Reason);

public readonly union RefreshTokenRotateOutcome(RotatedRefreshToken, RefreshTokenInvalid, RefreshScopeInvalid, SystemStorageError);

public readonly record struct RefreshTokenRevoked(int Revoked);

public readonly union RefreshTokenRevokeOutcome(RefreshTokenRevoked, SystemStorageError);

public sealed partial class AuthStore
{
    private const int MaxFamilyTokensRevoked = 1000;
    private const string IssuedHlcField = "issued_hlc";
    private const string FamilyHlcField = "family_hlc";
    private const string CredentialFingerprintField = "cred_fp";

    private readonly Lock _refreshGate = new();
    private readonly HashSet<string> _refreshInFlight = new(StringComparer.Ordinal);
    private readonly HashSet<string> _codesInFlight = new(StringComparer.Ordinal);

    public async ValueTask<AuthCodeCreateOutcome> CreateAuthCodeAsync(PendingAuthCode pending, CancellationToken cancellationToken)
    {
        var user = await engine.GetDocumentAsync(SystemDb, UsersCol, pending.UserId, cancellationToken: cancellationToken);
        var fingerprint = user is StoredDocument userDoc ? ledger.CredentialFingerprint(GetOptionalString(userDoc, "password_hash")) : null;
        var code = crypto.GenerateUrlSafeToken(32);
        var payload = Payload(writer =>
        {
            writer.WriteNumber(IssuedHlcField, ledger.NextHlc());
            if (fingerprint is not null)
            {
                writer.WriteString(CredentialFingerprintField, fingerprint);
            }

            writer.WriteString("code_hash", crypto.HashToken(code));
            writer.WriteString("client_id", pending.ClientId);
            writer.WriteString("user_id", pending.UserId);
            writer.WriteString("redirect_uri", pending.RedirectUri);
            writer.WriteString("scope", pending.Scope);
            writer.WriteString("code_challenge", pending.CodeChallenge);
            writer.WriteString("code_challenge_method", pending.CodeChallengeMethod);
            if (pending.Nonce is { } nonce)
            {
                writer.WriteString("nonce", nonce);
            }
            writer.WriteString("expires_at", FormatTimestamp(timeProvider.GetUtcNow().Add(config.Oidc.AuthCodeLifetime)));
            writer.WriteBoolean("consumed", false);
            writer.WriteString(FamilyIdField, pending.FamilyId);
        });
        var inserted = await InsertAsync(OAuthCodesCol, payload, cancellationToken);
        return inserted switch
        {
            StoredDocument => new IssuedAuthCode(code),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            SystemStorageError s => s,
        };
    }

    public async ValueTask<AuthCodeConsumeOutcome> ConsumeAuthCodeAsync(
        string code,
        string clientId,
        string redirectUri,
        string codeVerifier,
        CancellationToken cancellationToken)
    {
        var codeHash = crypto.HashToken(code);
        if (!TryClaim(_codesInFlight, codeHash))
        {
            return new AuthCodeInvalid("Authorization code is already being redeemed.");
        }

        try
        {
            var found = await FindOneAsync(OAuthCodesCol, Eq("code_hash", codeHash), cancellationToken);
            return found switch
            {
                StoredDocument doc when GetOptionalBool(doc, "consumed") => await RejectCodeReplayAsync(doc, clientId, cancellationToken),
                StoredDocument doc => await RedeemAuthCodeAsync(doc, codeHash, clientId, redirectUri, codeVerifier, cancellationToken),
                NoMatchingDocument => new AuthCodeInvalid("Authorization code is invalid."),
                SystemStorageError s => s,
            };
        }
        finally
        {
            Release(_codesInFlight, codeHash);
        }
    }

    public async ValueTask<RefreshTokenIssueOutcome> IssueRefreshTokenAsync(
        string clientId,
        string userId,
        string scope,
        AuthCodeGrant grant,
        CancellationToken cancellationToken)
    {
        var denied = await ledger.IsGrantDeniedAsync(grant.FamilyId, clientId, userId, grant.FamilyHlc, AuthLedger.Fingerprint(grant.CredentialFingerprint), cancellationToken);
        if (denied is not false)
        {
            return denied switch
            {
                bool => new RefreshTokenInvalid("The authorization grant was revoked."),
                SystemStorageError s => s,
            };
        }

        var token = crypto.GenerateSecretToken("ts_rt");
        var origin = new OAuthGrantOrigin(grant.FamilyId, grant.FamilyHlc, grant.CredentialFingerprint);
        var inserted = await InsertAsync(RefreshTokensCol, RefreshTokenPayload(token, clientId, userId, scope, origin, parentTokenId: null), cancellationToken);
        return inserted switch
        {
            StoredDocument => new IssuedRefreshToken(token),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            SystemStorageError s => s,
        };
    }

    public async ValueTask<RefreshTokenRotateOutcome> RotateRefreshTokenAsync(
        string refreshToken,
        string clientId,
        string? requestedScope,
        CancellationToken cancellationToken)
    {
        var tokenHash = crypto.HashToken(refreshToken);
        if (!TryClaim(_refreshInFlight, tokenHash))
        {
            return new RefreshTokenInvalid("Refresh token is already being redeemed.");
        }

        try
        {
            var found = await FindRefreshTokenAsync(refreshToken, tokenHash, cancellationToken);
            return found switch
            {
                StoredDocument doc => await RotateFoundRefreshTokenAsync(doc, tokenHash, clientId, requestedScope, cancellationToken),
                NoMatchingDocument => new RefreshTokenInvalid("Refresh token is invalid."),
                SystemStorageError s => s,
            };
        }
        finally
        {
            Release(_refreshInFlight, tokenHash);
        }
    }

    public async ValueTask<RefreshTokenRevokeOutcome> RevokeRefreshTokenAsync(string refreshToken, string clientId, CancellationToken cancellationToken)
    {
        var found = await FindRefreshTokenAsync(refreshToken, crypto.HashToken(refreshToken), cancellationToken);
        return found switch
        {
            StoredDocument doc when string.Equals(GetString(doc, "client_id"), clientId, StringComparison.Ordinal) =>
                await RevokeTokenFamilyAsync(doc, cancellationToken),
            StoredDocument => new RefreshTokenRevoked(0),
            NoMatchingDocument => new RefreshTokenRevoked(0),
            SystemStorageError s => s,
        };
    }

    private bool TryClaim(HashSet<string> inFlight, string key)
    {
        lock (_refreshGate)
        {
            return inFlight.Add(key);
        }
    }

    private void Release(HashSet<string> inFlight, string key)
    {
        lock (_refreshGate)
        {
            inFlight.Remove(key);
        }
    }

    private async ValueTask<FindOneResult> FindRefreshTokenAsync(string refreshToken, string tokenHash, CancellationToken cancellationToken)
    {
        var current = await FindOneAsync(RefreshTokensCol, Eq("token_hash", tokenHash), cancellationToken);
        return current switch
        {
            StoredDocument doc => doc,
            NoMatchingDocument => await FindOneAsync(RefreshTokensCol, Eq("token_hash", crypto.LegacyHashToken(refreshToken)), cancellationToken),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<AuthCodeConsumeOutcome> RejectCodeReplayAsync(StoredDocument doc, string clientId, CancellationToken cancellationToken)
    {
        if (!hardening.RevokeFamilyOnCodeReplay
            || !string.Equals(GetString(doc, "client_id"), clientId, StringComparison.Ordinal)
            || GetOptionalString(doc, FamilyIdField) is not { Length: > 0 } familyId)
        {
            return new AuthCodeInvalid("Authorization code is invalid or was already used.");
        }

        var revoked = await RevokeFamilyByIdAsync(familyId, GetString(doc, "user_id"), cancellationToken);
        return revoked switch
        {
            RefreshTokenRevoked => new AuthCodeInvalid("Authorization code was already used; every token minted from it has been revoked."),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<AuthCodeConsumeOutcome> RedeemAuthCodeAsync(
        StoredDocument doc,
        string codeHash,
        string clientId,
        string redirectUri,
        string codeVerifier,
        CancellationToken cancellationToken)
    {
        var familyId = GetOptionalString(doc, FamilyIdField) is { Length: > 0 } assigned ? assigned : crypto.GenerateUrlSafeToken(16);
        if (ValidateAuthCode(doc, clientId, redirectUri, codeVerifier, familyId) is AuthCodeInvalid invalidBeforeRedeem)
        {
            return invalidBeforeRedeem;
        }

        var userId = GetString(doc, "user_id");
        var redemption = new Redemption(RedemptionKind.AuthCode, codeHash, userId, familyId, null, ParseExpiry(doc));
        var committed = await engine.ExecuteTransactionAsync(
            SystemDb,
            new TransactionRequest(
            [
                new TransactionOperation(
                    TransactionOpKind.Update,
                    OAuthCodesCol,
                    doc.Id,
                    Payload(writer =>
                    {
                        writer.WriteBoolean("consumed", true);
                        writer.WriteString(FamilyIdField, familyId);
                    })),
                ledger.Redeem(redemption),
            ]),
            cancellationToken);
        return committed switch
        {
            TransactionResponse => await ValidateUnlessReusedAsync(doc, codeHash, clientId, redirectUri, codeVerifier, familyId, cancellationToken),
            DocumentNotFound => new AuthCodeInvalid("Authorization code is invalid or was already used."),
            UniqueConstraintFailure => await RejectReplayedCodeAsync(redemption, cancellationToken),
            CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure st => new SystemStorageError(st.Detail),
        };
    }

    private async ValueTask<AuthCodeConsumeOutcome> ValidateUnlessReusedAsync(
        StoredDocument doc,
        string codeHash,
        string clientId,
        string redirectUri,
        string codeVerifier,
        string familyId,
        CancellationToken cancellationToken)
    {
        var reuse = await ledger.ResolveReuseAsync(codeHash, cancellationToken);
        return reuse switch
        {
            SingleRedemption => await UnlessGrantRevokedAsync(ValidateAuthCode(doc, clientId, redirectUri, codeVerifier, familyId), clientId, cancellationToken),
            ReuseDetected => new AuthCodeInvalid("Authorization code was already redeemed on another node; every token minted from it has been revoked."),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<AuthCodeConsumeOutcome> UnlessGrantRevokedAsync(AuthCodeConsumeOutcome validated, string clientId, CancellationToken cancellationToken)
    {
        if (validated is not AuthCodeGrant grant)
        {
            return validated;
        }

        var denied = await ledger.IsGrantDeniedAsync(grant.FamilyId, clientId, grant.UserId, grant.FamilyHlc, AuthLedger.Fingerprint(grant.CredentialFingerprint), cancellationToken);
        return denied switch
        {
            bool revoked when revoked => new AuthCodeInvalid("The authorization grant was revoked."),
            bool => grant,
            SystemStorageError s => s,
        };
    }

    private async ValueTask<AuthCodeConsumeOutcome> RejectReplayedCodeAsync(Redemption redemption, CancellationToken cancellationToken)
    {
        var replay = await ledger.ResolveReplayAsync([redemption], cancellationToken);
        return replay switch
        {
            NoReplay => new AuthCodeInvalid("Authorization code is invalid or was already used."),
            ReuseDetected => new AuthCodeInvalid("Authorization code was already redeemed on this node; every token minted from it has been revoked."),
            SystemStorageError s => s,
        };
    }

    private DateTimeOffset ParseExpiry(StoredDocument doc) =>
        DateTimeOffset.TryParse(GetOptionalString(doc, "expires_at"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var expiresAt)
            ? expiresAt
            : timeProvider.GetUtcNow();

    private AuthCodeConsumeOutcome ValidateAuthCode(StoredDocument doc, string clientId, string redirectUri, string codeVerifier, string familyId)
    {
        if (IsExpired(doc))
        {
            return new AuthCodeInvalid("Authorization code expired.");
        }
        if (!string.Equals(GetString(doc, "client_id"), clientId, StringComparison.Ordinal))
        {
            return new AuthCodeInvalid("Authorization code was issued to another client.");
        }
        if (!string.Equals(GetString(doc, "redirect_uri"), redirectUri, StringComparison.Ordinal))
        {
            return new AuthCodeInvalid("redirect_uri does not match the authorization request.");
        }
        if (!string.Equals(GetString(doc, "code_challenge_method"), PkceMethod, StringComparison.Ordinal)
            || !CryptoService.VerifyPkceS256(codeVerifier, GetString(doc, "code_challenge")))
        {
            return new AuthCodeInvalid("PKCE code_verifier does not match the code_challenge.");
        }

        return new AuthCodeGrant(
            GetString(doc, "user_id"),
            GetString(doc, "scope"),
            GetOptionalString(doc, "nonce"),
            familyId,
            AuthLedger.IssuedHlc(doc, IssuedHlcField),
            GetOptionalString(doc, CredentialFingerprintField));
    }

    private async ValueTask<RefreshTokenRotateOutcome> RotateFoundRefreshTokenAsync(
        StoredDocument found,
        string tokenHash,
        string clientId,
        string? requestedScope,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(GetString(found, "client_id"), clientId, StringComparison.Ordinal))
        {
            return new RefreshTokenInvalid("Refresh token was issued to another client.");
        }
        if (GetBool(found, "revoked"))
        {
            return await RevokeFamilyAfterReuseAsync(found, cancellationToken);
        }
        if (IsExpired(found))
        {
            return new RefreshTokenInvalid("Refresh token expired.");
        }

        var origin = Origin(found);
        var denied = await ledger.IsGrantDeniedAsync(origin.FamilyKey, clientId, GetString(found, "user_id"), origin.FamilyHlc, AuthLedger.Fingerprint(origin.CredentialFingerprint), cancellationToken);
        if (denied is not false)
        {
            return denied switch
            {
                bool => new RefreshTokenInvalid("Refresh token was revoked."),
                SystemStorageError s => s,
            };
        }

        var grantedScope = GetString(found, "scope");
        var issuedScope = grantedScope;
        if (requestedScope is { Length: > 0 })
        {
            var requested = OAuthScopes.Parse(requestedScope);
            if (requested.Length == 0
                || !OAuthScopes.AreSupported(requested)
                || !OAuthScopes.IsSubset(requested, OAuthScopes.Parse(grantedScope)))
            {
                return new RefreshScopeInvalid("The requested scope exceeds the scope originally granted.");
            }

            issuedScope = OAuthScopes.Join(requested);
        }

        return await ReplaceRefreshTokenAsync(found, tokenHash, origin, clientId, grantedScope, issuedScope, cancellationToken);
    }

    private async ValueTask<RefreshTokenRotateOutcome> RevokeFamilyAfterReuseAsync(StoredDocument doc, CancellationToken cancellationToken)
    {
        if (GetOptionalString(doc, FamilyIdField) is not { Length: > 0 } familyId)
        {
            return new RefreshTokenInvalid("Refresh token was already used or revoked.");
        }

        var revoked = await RevokeFamilyByIdAsync(familyId, GetString(doc, "user_id"), cancellationToken);
        return revoked switch
        {
            RefreshTokenRevoked => new RefreshTokenInvalid("Refresh token reuse detected; every token in its family has been revoked."),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<RefreshTokenRevokeOutcome> RevokeTokenFamilyAsync(StoredDocument doc, CancellationToken cancellationToken)
    {
        if (GetOptionalString(doc, FamilyIdField) is { Length: > 0 } familyId)
        {
            return await RevokeFamilyByIdAsync(familyId, GetString(doc, "user_id"), cancellationToken);
        }

        var denied = await ledger.WriteAsync(
            [
                ledger.DenyFamily(Origin(doc).FamilyKey, GetString(doc, "user_id")),
                new TransactionOperation(TransactionOpKind.Update, RefreshTokensCol, doc.Id, Payload(writer => writer.WriteBoolean("revoked", true))),
            ],
            cancellationToken);
        return denied switch
        {
            null => new RefreshTokenRevoked(1),
            { } failure => failure,
        };
    }

    public ValueTask<RefreshTokenRevokeOutcome> RevokeUserRefreshTokensAsync(string userId, CancellationToken cancellationToken) =>
        RevokeAllMatchingAsync(new FilterNode(FilterOperator.And, Children: [Eq("user_id", userId), Eq("revoked", false)]), 0, cancellationToken);

    private async ValueTask<RefreshTokenRevokeOutcome> RevokeAllMatchingAsync(FilterNode filter, int revokedSoFar, CancellationToken cancellationToken)
    {
        var batch = await RevokeMatchingAsync(filter, cancellationToken);
        return batch switch
        {
            RefreshTokenRevoked { Revoked: >= MaxFamilyTokensRevoked } full =>
                await RevokeAllMatchingAsync(filter, revokedSoFar + full.Revoked, cancellationToken),
            RefreshTokenRevoked partial => new RefreshTokenRevoked(revokedSoFar + partial.Revoked),
            SystemStorageError failure => failure,
        };
    }

    public async ValueTask<RefreshTokenRevokeOutcome> RevokeFamilyByIdAsync(string familyId, string userId, CancellationToken cancellationToken)
    {
        if (await ledger.WriteAsync([ledger.DenyFamily(familyId, userId)], cancellationToken) is { } failure)
        {
            return failure;
        }

        return await RevokeAllMatchingAsync(new FilterNode(FilterOperator.And, Children: [Eq(FamilyIdField, familyId), Eq("revoked", false)]), 0, cancellationToken);
    }

    private async ValueTask<RefreshTokenRevokeOutcome> RevokeMatchingAsync(FilterNode filter, CancellationToken cancellationToken)
    {
        var family = await FindManyAsync(RefreshTokensCol, new QueryRequest(Where: filter, Select: ["id"], Limit: MaxFamilyTokensRevoked, IncludeTotal: false), cancellationToken);
        if (family is SystemStorageError familyFailure)
        {
            return familyFailure;
        }

        var active = family is IReadOnlyList<StoredDocument> docs ? docs : [];
        var revoked = 0;
        foreach (var member in active)
        {
            var updated = await UpdateAsync(RefreshTokensCol, member.Id, Payload(writer => writer.WriteBoolean("revoked", true)), cancellationToken);
            if (updated is SystemStorageError failure)
            {
                return failure;
            }

            revoked++;
        }

        return new RefreshTokenRevoked(revoked);
    }

    private async ValueTask<RefreshTokenRotateOutcome> ReplaceRefreshTokenAsync(
        StoredDocument doc,
        string tokenHash,
        OAuthGrantOrigin origin,
        string clientId,
        string grantedScope,
        string issuedScope,
        CancellationToken cancellationToken)
    {
        var userId = GetString(doc, "user_id");
        var familyId = origin.FamilyKey;
        var token = crypto.GenerateSecretToken("ts_rt");
        var redemption = new Redemption(RedemptionKind.RefreshToken, tokenHash, userId, familyId, null, ParseExpiry(doc));
        var request = new TransactionRequest(
        [
            new TransactionOperation(
                TransactionOpKind.Update,
                RefreshTokensCol,
                doc.Id,
                Payload(writer =>
                {
                    writer.WriteBoolean("revoked", true);
                    writer.WriteString(FamilyIdField, familyId);
                })),
            new TransactionOperation(
                TransactionOpKind.Create,
                RefreshTokensCol,
                Data: RefreshTokenPayload(token, clientId, userId, grantedScope, origin, doc.Id)),
            ledger.Redeem(redemption),
        ]);
        var committed = await engine.ExecuteTransactionAsync(SystemDb, request, cancellationToken);
        return committed switch
        {
            TransactionResponse => await RejectIfReusedAsync(tokenHash, new RotatedRefreshToken(userId, grantedScope, issuedScope, token, origin), cancellationToken),
            DocumentNotFound => new RefreshTokenInvalid("Refresh token is invalid."),
            UniqueConstraintFailure => await RejectReplayedRefreshAsync(redemption, cancellationToken),
            CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' not found."),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure st => new SystemStorageError(st.Detail),
        };
    }

    private static OAuthGrantOrigin Origin(StoredDocument doc) =>
        new(
            GetOptionalString(doc, FamilyIdField) is { Length: > 0 } familyId ? familyId : "legacy_" + doc.Id,
            AuthLedger.IssuedHlc(doc, FamilyHlcField),
            GetOptionalString(doc, CredentialFingerprintField));

    private async ValueTask<RefreshTokenRotateOutcome> RejectReplayedRefreshAsync(Redemption redemption, CancellationToken cancellationToken)
    {
        var replay = await ledger.ResolveReplayAsync([redemption], cancellationToken);
        return replay switch
        {
            NoReplay => new RefreshTokenInvalid("Refresh token was already redeemed."),
            ReuseDetected => new RefreshTokenInvalid("Refresh token was already redeemed on this node; every token in its family has been revoked."),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<RefreshTokenRotateOutcome> RejectIfReusedAsync(string tokenHash, RotatedRefreshToken rotated, CancellationToken cancellationToken)
    {
        var reuse = await ledger.ResolveReuseAsync(tokenHash, cancellationToken);
        return reuse switch
        {
            SingleRedemption => rotated,
            ReuseDetected => new RefreshTokenInvalid("Refresh token reuse detected across nodes; every token in its family has been revoked."),
            SystemStorageError s => s,
        };
    }

    private JsonElement RefreshTokenPayload(string token, string clientId, string userId, string scope, OAuthGrantOrigin origin, string? parentTokenId) =>
        Payload(writer =>
        {
            writer.WriteNumber(FamilyHlcField, origin.FamilyHlc);
            if (origin.CredentialFingerprint is { } fingerprint)
            {
                writer.WriteString(CredentialFingerprintField, fingerprint);
            }

            writer.WriteString("token_hash", crypto.HashToken(token));
            writer.WriteString("client_id", clientId);
            writer.WriteString("user_id", userId);
            writer.WriteString("scope", scope);
            writer.WriteString("expires_at", FormatTimestamp(timeProvider.GetUtcNow().Add(config.Oidc.RefreshTokenLifetime)));
            writer.WriteBoolean("revoked", false);
            writer.WriteString(FamilyIdField, origin.FamilyKey);
            if (parentTokenId is not null)
            {
                writer.WriteString(ParentTokenIdField, parentTokenId);
            }
        });
}
