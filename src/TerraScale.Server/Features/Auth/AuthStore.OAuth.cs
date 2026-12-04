using System.Security.Cryptography;
using System.Text;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public readonly record struct OAuthClientRecord(OAuthClientInfo Info, string SecretHash);

public readonly record struct OAuthClientNotFound(string ClientId);

public readonly record struct OAuthClientDeleted(string ClientId);

public readonly union OAuthClientCreateOutcome(CreatedOAuthClientResponse, SystemValidation, SystemStorageError);

public readonly union OAuthClientListOutcome(IReadOnlyList<OAuthClientInfo>, SystemStorageError);

public readonly union OAuthClientLookupOutcome(OAuthClientRecord, OAuthClientNotFound, SystemStorageError);

public readonly union OAuthClientDeleteOutcome(OAuthClientDeleted, OAuthClientNotFound, SystemStorageError);

public sealed record PendingAuthCode(
    string ClientId,
    string UserId,
    string RedirectUri,
    string Scope,
    string CodeChallenge,
    string CodeChallengeMethod,
    string? Nonce);

public readonly record struct IssuedAuthCode(string Code);

public readonly union AuthCodeCreateOutcome(IssuedAuthCode, SystemStorageError);

public readonly record struct AuthCodeGrant(string UserId, string Scope, string? Nonce);

public readonly record struct AuthCodeInvalid(string Reason);

public readonly union AuthCodeConsumeOutcome(AuthCodeGrant, AuthCodeInvalid, SystemStorageError);

public readonly record struct IssuedRefreshToken(string Token);

public readonly union RefreshTokenIssueOutcome(IssuedRefreshToken, SystemStorageError);

public readonly record struct RotatedRefreshToken(string UserId, string Scope, string Token);

public readonly record struct RefreshTokenInvalid(string Reason);

public readonly union RefreshTokenRotateOutcome(RotatedRefreshToken, RefreshTokenInvalid, SystemStorageError);

public sealed partial class AuthStore
{
    public const string PkceMethod = "S256";

    private const int MaxRedirectUris = 10;

    public async ValueTask<OAuthClientCreateOutcome> CreateOAuthClientAsync(
        string projectId,
        CreateOAuthClientRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Name is not { } rawName || rawName.Trim() is not { Length: >= 1 and <= 80 } name)
        {
            return new SystemValidation("OAuth client name must be between 1 and 80 characters.");
        }
        if (request.RedirectUris is not { Count: >= 1 and <= MaxRedirectUris } redirectUris)
        {
            return new SystemValidation($"Between 1 and {MaxRedirectUris} redirect URIs are required.");
        }
        if (!redirectUris.All(IsValidRedirectUri))
        {
            return new SystemValidation("Each redirect URI must be an absolute https URI (http only for loopback) without user info or a fragment.");
        }

        var scopes = OAuthScopes.Parse(request.Scopes is { Length: > 0 } requestedScopes ? requestedScopes : OAuthScopes.Default);
        if (!OAuthScopes.AreSupported(scopes))
        {
            return new SystemValidation($"Scopes must be a space-separated subset of: {string.Join(' ', OAuthScopes.Supported)}.");
        }

        var clientId = $"tsc_{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16))}";
        var secret = request.IsPublic ? null : crypto.GenerateSecretToken("ts_cs");
        var secretHash = secret is null ? string.Empty : crypto.HashToken(secret);
        var distinctUris = redirectUris.Distinct(StringComparer.Ordinal).ToArray();
        var payload = Payload(writer =>
        {
            writer.WriteString("project_id", projectId);
            writer.WriteString("client_id", clientId);
            writer.WriteString("client_secret_hash", secretHash);
            writer.WriteString("name", name);
            writer.WriteStartArray("redirect_uris");
            foreach (var uri in distinctUris)
            {
                writer.WriteStringValue(uri);
            }
            writer.WriteEndArray();
            writer.WriteString("scopes", OAuthScopes.Join(scopes));
            writer.WriteBoolean("is_public", request.IsPublic);
        });
        var inserted = await InsertAsync(OAuthClientsCol, payload, cancellationToken);
        return inserted switch
        {
            StoredDocument doc => new CreatedOAuthClientResponse(ToClientInfo(doc), secret),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            SystemStorageError s => s,
        };
    }

    public async ValueTask<OAuthClientListOutcome> ListOAuthClientsAsync(string projectId, CancellationToken cancellationToken)
    {
        var found = await FindManyAsync(
            OAuthClientsCol,
            new QueryRequest(Where: Eq("project_id", projectId), Sort: [new SortSpec("name")], Limit: 200),
            cancellationToken);
        return found switch
        {
            IReadOnlyList<StoredDocument> docs => (IReadOnlyList<OAuthClientInfo>)docs.Select(ToClientInfo).ToArray(),
            SystemStorageError s => s,
        };
    }

    public async ValueTask<OAuthClientLookupOutcome> GetOAuthClientByClientIdAsync(string clientId, CancellationToken cancellationToken)
    {
        var found = await FindOneAsync(OAuthClientsCol, Eq("client_id", clientId), cancellationToken);
        return found switch
        {
            StoredDocument doc => new OAuthClientRecord(ToClientInfo(doc), GetString(doc, "client_secret_hash")),
            NoMatchingDocument => new OAuthClientNotFound(clientId),
            SystemStorageError s => s,
        };
    }

    public async ValueTask<OAuthClientDeleteOutcome> DeleteOAuthClientAsync(
        string projectId,
        string clientId,
        CancellationToken cancellationToken)
    {
        var lookup = await GetOAuthClientByClientIdAsync(clientId, cancellationToken);
        return lookup switch
        {
            OAuthClientRecord client when string.Equals(client.Info.ProjectId, projectId, StringComparison.Ordinal) =>
                await RemoveOAuthClientAsync(client.Info, cancellationToken),
            OAuthClientRecord => new OAuthClientNotFound(clientId),
            OAuthClientNotFound notFound => notFound,
            SystemStorageError s => s,
        };
    }

    public bool VerifyClientSecret(OAuthClientRecord client, string secret)
    {
        if (client.SecretHash.Length == 0 || secret.Length == 0)
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(client.SecretHash),
            Encoding.ASCII.GetBytes(crypto.HashToken(secret)));
    }

    public async ValueTask<AuthCodeCreateOutcome> CreateAuthCodeAsync(PendingAuthCode pending, CancellationToken cancellationToken)
    {
        var code = crypto.GenerateUrlSafeToken(32);
        var payload = Payload(writer =>
        {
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
        var found = await FindOneAsync(OAuthCodesCol, Eq("code_hash", crypto.HashToken(code)), cancellationToken);
        return found switch
        {
            StoredDocument doc => await RedeemAuthCodeAsync(doc, clientId, redirectUri, codeVerifier, cancellationToken),
            NoMatchingDocument => new AuthCodeInvalid("Authorization code is invalid."),
            SystemStorageError s => s,
        };
    }

    public async ValueTask<RefreshTokenIssueOutcome> IssueRefreshTokenAsync(
        string clientId,
        string userId,
        string scope,
        CancellationToken cancellationToken)
    {
        var token = crypto.GenerateSecretToken("ts_rt");
        var payload = Payload(writer =>
        {
            writer.WriteString("token_hash", crypto.HashToken(token));
            writer.WriteString("client_id", clientId);
            writer.WriteString("user_id", userId);
            writer.WriteString("scope", scope);
            writer.WriteString("expires_at", FormatTimestamp(timeProvider.GetUtcNow().Add(config.Oidc.RefreshTokenLifetime)));
            writer.WriteBoolean("revoked", false);
        });
        var inserted = await InsertAsync(RefreshTokensCol, payload, cancellationToken);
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
        CancellationToken cancellationToken)
    {
        var found = await FindOneAsync(RefreshTokensCol, Eq("token_hash", crypto.HashToken(refreshToken)), cancellationToken);
        return found switch
        {
            StoredDocument doc when GetBool(doc, "revoked") => new RefreshTokenInvalid("Refresh token was revoked."),
            StoredDocument doc when IsExpired(doc) => new RefreshTokenInvalid("Refresh token expired."),
            StoredDocument doc when !string.Equals(GetString(doc, "client_id"), clientId, StringComparison.Ordinal) =>
                new RefreshTokenInvalid("Refresh token was issued to another client."),
            StoredDocument doc => await ReplaceRefreshTokenAsync(doc, clientId, cancellationToken),
            NoMatchingDocument => new RefreshTokenInvalid("Refresh token is invalid."),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<OAuthClientDeleteOutcome> RemoveOAuthClientAsync(OAuthClientInfo client, CancellationToken cancellationToken)
    {
        var removed = await RemoveAsync(OAuthClientsCol, client.Id, cancellationToken);
        return removed switch
        {
            DocumentDeleted => new OAuthClientDeleted(client.ClientId),
            DocumentNotFound => new OAuthClientNotFound(client.ClientId),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<AuthCodeConsumeOutcome> RedeemAuthCodeAsync(
        StoredDocument doc,
        string clientId,
        string redirectUri,
        string codeVerifier,
        CancellationToken cancellationToken)
    {
        var removed = await RemoveAsync(OAuthCodesCol, doc.Id, cancellationToken);
        return removed switch
        {
            DocumentDeleted => ValidateAuthCode(doc, clientId, redirectUri, codeVerifier),
            DocumentNotFound => new AuthCodeInvalid("Authorization code is invalid or was already used."),
            SystemStorageError s => s,
        };
    }

    private AuthCodeConsumeOutcome ValidateAuthCode(StoredDocument doc, string clientId, string redirectUri, string codeVerifier)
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

        return new AuthCodeGrant(GetString(doc, "user_id"), GetString(doc, "scope"), GetOptionalString(doc, "nonce"));
    }

    private async ValueTask<RefreshTokenRotateOutcome> ReplaceRefreshTokenAsync(
        StoredDocument doc,
        string clientId,
        CancellationToken cancellationToken)
    {
        var revoked = await UpdateAsync(RefreshTokensCol, doc.Id, Payload(writer => writer.WriteBoolean("revoked", true)), cancellationToken);
        return revoked switch
        {
            StoredDocument => await IssueReplacementAsync(clientId, GetString(doc, "user_id"), GetString(doc, "scope"), cancellationToken),
            DocumentNotFound => new RefreshTokenInvalid("Refresh token is invalid."),
            SystemStorageError s => s,
        };
    }

    private async ValueTask<RefreshTokenRotateOutcome> IssueReplacementAsync(
        string clientId,
        string userId,
        string scope,
        CancellationToken cancellationToken)
    {
        var issued = await IssueRefreshTokenAsync(clientId, userId, scope, cancellationToken);
        return issued switch
        {
            IssuedRefreshToken token => new RotatedRefreshToken(userId, scope, token.Token),
            SystemStorageError s => s,
        };
    }

    private static bool IsValidRedirectUri(string uri) =>
        Uri.TryCreate(uri, UriKind.Absolute, out var parsed)
        && parsed.Fragment.Length == 0
        && parsed.UserInfo.Length == 0
        && (string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
            || (string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.Ordinal) && parsed.IsLoopback));

    private static OAuthClientInfo ToClientInfo(StoredDocument doc) =>
        new(
            doc.Id,
            GetString(doc, "project_id"),
            GetString(doc, "client_id"),
            GetString(doc, "name"),
            GetStringArray(doc, "redirect_uris"),
            GetString(doc, "scopes"),
            GetBool(doc, "is_public"),
            doc.CreatedAt);
}
