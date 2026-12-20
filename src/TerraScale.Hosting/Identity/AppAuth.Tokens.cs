using System.Buffers;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace TerraScale.Hosting;

public sealed record AuthProtocolError(int Status, string Error, string Description);
public sealed record AuthClaims(Dictionary<string, object> Values);
public sealed record AuthJwks(Dictionary<string, object> Values);
public readonly record struct AuthenticatedClient(string Id, int RefreshLifetime, int RefreshIdle);

public readonly union AuthClaimsOutcome(AuthClaims, AuthProtocolError);
public readonly union AuthClientOutcome(AuthenticatedClient, AuthProtocolError);
public readonly union AuthJwksResult(AuthJwks, HostingError);

public sealed partial class AppAuth
{
    public const string AccessTokenType = "at+jwt";
    public const string IdTokenType = "JWT";
    private static readonly SearchValues<char> VerifierChars = SearchValues.Create(
        "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-._~");
    private static readonly AuthProtocolError InvalidGrant = new(400, "invalid_grant", "The authorization code is invalid, expired or already used.");
    private static readonly AuthProtocolError InvalidToken = new(401, "invalid_token", "The access token is invalid, expired or revoked.");
    private static readonly AuthProtocolError Unavailable = new(503, "temporarily_unavailable", "Sign-in storage is unavailable. Try again.");

    private sealed record AccessClaims(string Subject, string ClientId, string GrantId, string Scope, long IssuedAt, long Expires, long AuthTime);

    public async ValueTask<AuthClientOutcome> AuthenticateClientAsync(AppKey key, string clientId, string secret, CancellationToken ct) =>
        await clients.AuthenticateAsync(key, clientId, secret, ct) switch
        {
            StoredAuthClient stored => new AuthenticatedClient(stored.Client.Id, stored.Client.RefreshTokenLifetimeSeconds, stored.Client.RefreshTokenIdleSeconds),
            HostingError { Status: 404 } => new AuthProtocolError(401, "invalid_client", "Client authentication failed."),
            HostingError => Unavailable,
        };

    public async ValueTask<AuthClaimsOutcome> ExchangeAsync(AppKey key, AuthenticatedClient client, IFormCollection form, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(form);
        if (form.Any(static pair => pair.Value.Count != 1))
        {
            return new AuthProtocolError(400, "invalid_request", "Send each parameter once.");
        }

        if (await keys.RingAsync(key, ct) is not AppKeyRing ring)
        {
            return Unavailable;
        }

        if (form["grant_type"] == "refresh_token")
        {
            return await RefreshAsync(ring, client, form, ct);
        }

        if (form["grant_type"] != "authorization_code")
        {
            return new AuthProtocolError(400, "unsupported_grant_type", "Use grant_type=authorization_code or refresh_token.");
        }

        var code = form["code"].ToString();
        var redirect = form["redirect_uri"].ToString();
        var verifier = form["code_verifier"].ToString();
        if (verifier is not { Length: >= 43 and <= 128 } || verifier.AsSpan().ContainsAnyExcept(VerifierChars))
        {
            return new AuthProtocolError(400, "invalid_request", "Send the PKCE code_verifier.");
        }

        if (code is not { Length: 76 } || code[32] != '.')
        {
            return InvalidGrant;
        }

        var found = await grants.GetAsync(key, code[..32], ct);
        if (found is not AuthGrant grant)
        {
            return found switch
            {
                HostingError => Unavailable,
                NoAuthGrant or AuthGrant => InvalidGrant,
            };
        }

        var now = time.GetUtcNow().ToUnixTimeSeconds();
        if (!Same(grant.Data.Code, Hash(code)))
        {
            return InvalidGrant;
        }

        if (grant.State != AppAuthGrants.CodeState || grant.ClientId != client.Id)
        {
            return await RevokedAsync(grant.Id, ct);
        }

        if (grant.ExpiresAt < now || !Same(grant.Data.RedirectUri, redirect)
            || !Same(grant.Data.Challenge, Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)))))
        {
            return InvalidGrant;
        }

        var offline = grant.Data.Scope.Split(' ').Contains(AppAuthClients.OfflineScope);
        var active = grant with
        {
            Data = grant.Data with
            {
                Generation = 1,
                RefreshUntil = offline ? now + client.RefreshLifetime : Math.Min(now + client.RefreshLifetime, grant.Data.AuthTime + SessionSeconds),
                RefreshIdle = client.RefreshIdle,
                Offline = offline,
            },
        };
        active = active with { Data = active.Data with { IdleUntil = Math.Min(now + client.RefreshIdle, active.Data.RefreshUntil) } };
        var moved = await grants.MoveAsync(active, AppAuthGrants.ActiveState, Expiry(now, active.Data), ct);
        if (moved is HostingError movedError)
        {
            return movedError.Code == "app_conflict" ? await RevokedAsync(grant.Id, ct) : Unavailable;
        }

        return await identity.CheckSessionAsync(key, grant.Data.Account, grant.UserId, grant.Data.Session, ct) switch
        {
            AppSession session => Issue(ring, active, session.User, now, active.Data.Scope),
            AppSignedOut => await RevokedAsync(grant.Id, ct),
            HostingError => Unavailable,
        };
    }

    public async ValueTask<AuthClaimsOutcome> UserInfoAsync(AppKey key, string? token, CancellationToken ct)
    {
        var checkedToken = await CheckAccessAsync(key, token, null, ct);
        if (checkedToken is not AuthClaims claims)
        {
            return checkedToken;
        }

        var scope = (string)claims.Values["scope"];
        var info = new Dictionary<string, object>(StringComparer.Ordinal) { ["sub"] = claims.Values["sub"] };
        if (scope.Split(' ').Contains("email") && claims.Values.TryGetValue("email", out var email))
        {
            info["email"] = email;
            info["email_verified"] = false;
        }

        return new AuthClaims(info);
    }

    public async ValueTask<AuthClaims> IntrospectAsync(AppKey key, AuthenticatedClient client, string? token, CancellationToken ct) =>
        await CheckAccessAsync(key, token, client.Id, ct) switch
        {
            AuthClaims claims => new AuthClaims(new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["active"] = true,
                ["iss"] = Issuer(key),
                ["sub"] = claims.Values["sub"],
                ["client_id"] = client.Id,
                ["scope"] = claims.Values["scope"],
                ["token_type"] = "Bearer",
                ["iat"] = claims.Values["iat"],
                ["exp"] = claims.Values["exp"],
                ["auth_time"] = claims.Values["auth_time"],
                ["sid"] = claims.Values["sid"],
            }),
            AuthProtocolError => new AuthClaims(new Dictionary<string, object>(StringComparer.Ordinal) { ["active"] = false }),
        };

    public async ValueTask<HostingResult> RevokeAsync(AppKey key, AuthenticatedClient client, string? token, CancellationToken ct)
    {
        if (ReadRefresh(key, token) is { } refresh)
        {
            return await grants.GetAsync(key, refresh.GrantId, ct) switch
            {
                AuthGrant grant when grant.ClientId == client.Id => await grants.RevokeAsync(grant.Id, ct),
                AuthGrant or NoAuthGrant => new HostingSuccess(),
                HostingError error => error,
            };
        }

        if (await keys.RingAsync(key, ct) is not AppKeyRing ring)
        {
            return HostingError.Storage();
        }

        if (ReadAccess(ring, token, ignoreExpiry: true) is not { } claims || claims.ClientId != client.Id)
        {
            return new HostingSuccess();
        }

        return await grants.GetAsync(key, claims.GrantId, ct) switch
        {
            AuthGrant grant when grant.ClientId == client.Id && grant.UserId == claims.Subject => await grants.RevokeAsync(grant.Id, ct),
            AuthGrant or NoAuthGrant => new HostingSuccess(),
            HostingError error => error,
        };
    }

    public async ValueTask<AppUserInfoResult> SignOutUserAsync(AppKey key, string userId, CancellationToken ct) =>
        await Revoking(key, await identity.SignOutUserAsync(key, userId, ct), ct);

    public async ValueTask<AppUserInfoResult> DisableUserAsync(AppKey key, string userId, CancellationToken ct) =>
        await Revoking(key, await identity.DisableUserAsync(key, userId, ct), ct);

    public ValueTask<AppUserInfoResult> EnableUserAsync(AppKey key, string userId, CancellationToken ct) =>
        identity.EnableUserAsync(key, userId, ct);

    private async ValueTask<AppUserInfoResult> Revoking(AppKey key, AppUserInfoResult result, CancellationToken ct) =>
        result switch
        {
            AppUserInfo user => await grants.DeleteForUserAsync(key, user.Id, ct) switch
            {
                EndedGrants ended => await NotifiedAsync(key, user, ended, ct),
                HostingError error => error,
            },
            HostingError error => error,
        };

    private async ValueTask<AppUserInfo> NotifiedAsync(AppKey key, AppUserInfo user, EndedGrants ended, CancellationToken ct)
    {
        await NotifyAsync(key, user.Id, ended.Items, ct);
        return user;
    }

    private async ValueTask<AuthClaimsOutcome> CheckAccessAsync(AppKey key, string? token, string? clientId, CancellationToken ct)
    {
        var loaded = await keys.RingAsync(key, ct);
        if (loaded is not AppKeyRing ring)
        {
            return Unavailable;
        }

        if (ReadAccess(ring, token, ignoreExpiry: false) is not { } claims || clientId is not null && claims.ClientId != clientId)
        {
            return InvalidToken;
        }

        var now = time.GetUtcNow().ToUnixTimeSeconds();
        var found = await grants.GetAsync(key, claims.GrantId, ct);
        if (found is not AuthGrant grant)
        {
            return found switch
            {
                HostingError => Unavailable,
                NoAuthGrant or AuthGrant => InvalidToken,
            };
        }

        if (grant.State != AppAuthGrants.ActiveState || grant.ExpiresAt < now || grant.ClientId != claims.ClientId || grant.UserId != claims.Subject)
        {
            return InvalidToken;
        }

        return await AliveAsync(key, grant, ct) switch
        {
            AppSession session => new AuthClaims(new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["sub"] = session.User.Id,
                ["email"] = session.User.Email,
                ["scope"] = claims.Scope,
                ["iat"] = claims.IssuedAt,
                ["exp"] = claims.Expires,
                ["auth_time"] = claims.AuthTime,
                ["sid"] = grant.Data.Session,
            }),
            AppSignedOut => InvalidToken,
            HostingError => Unavailable,
        };
    }

    private AccessClaims? ReadAccess(AppKeyRing ring, string? token, bool ignoreExpiry)
    {
        if (keys.Verify(ring, AccessTokenType, token) is not { } claims)
        {
            return null;
        }

        var now = time.GetUtcNow().ToUnixTimeSeconds();
        var issuer = Issuer(ring.Key);
        if (!Text(claims, "iss", out var iss) || iss != issuer || !Text(claims, "aud", out var aud) || aud != issuer
            || !Text(claims, "sub", out var sub) || !Text(claims, "client_id", out var client) || !Text(claims, "jti", out var jti)
            || !Text(claims, "scope", out var scope) || !Number(claims, "exp", out var exp) || !Number(claims, "iat", out var iat)
            || !Number(claims, "auth_time", out var authTime) || !ignoreExpiry && exp <= now)
        {
            return null;
        }

        return new AccessClaims(sub, client, jti, scope, iat, exp, authTime);
    }

    private AuthClaims Issue(AppKeyRing ring, AuthGrant grant, AppUser user, long now, string scope)
    {
        var key = ring.Key;
        var issuer = Issuer(key);
        var access = keys.Sign(ring, AccessTokenType, new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["iss"] = issuer,
            ["aud"] = issuer,
            ["sub"] = user.Id,
            ["client_id"] = grant.ClientId,
            ["scope"] = scope,
            ["jti"] = grant.Id,
            ["iat"] = now,
            ["exp"] = now + AccessSeconds,
            ["auth_time"] = grant.Data.AuthTime,
            ["sid"] = grant.Data.Session,
        });
        var identityClaims = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["iss"] = issuer,
            ["aud"] = grant.ClientId,
            ["sub"] = user.Id,
            ["iat"] = now,
            ["exp"] = now + AccessSeconds,
            ["auth_time"] = grant.Data.AuthTime,
            ["nonce"] = grant.Data.Nonce,
            ["sid"] = grant.Data.Session,
            ["at_hash"] = Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(access)).AsSpan(0, 16)),
        };
        if (scope.Split(' ').Contains("email"))
        {
            identityClaims["email"] = user.Email;
            identityClaims["email_verified"] = false;
        }

        var response = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["access_token"] = access,
            ["token_type"] = "Bearer",
            ["expires_in"] = AccessSeconds,
            ["id_token"] = keys.Sign(ring, IdTokenType, identityClaims),
            ["scope"] = scope,
        };
        if (grant.Data.Generation > 0)
        {
            response["refresh_token"] = RefreshToken(key, grant.Id, grant.Data.Generation);
            response["refresh_token_expires_in"] = Math.Max(0, Math.Min(grant.Data.RefreshUntil, now + grant.Data.RefreshIdle) - now);
        }

        return new AuthClaims(response);
    }

    private async ValueTask<AuthClaimsOutcome> RevokedAsync(string grantId, CancellationToken ct) =>
        await grants.RevokeAsync(grantId, ct) switch
        {
            HostingSuccess => InvalidGrant,
            HostingError => Unavailable,
        };

    private static bool Same(string left, string right) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(left), Encoding.UTF8.GetBytes(right));

    private static bool Text(JsonElement claims, string name, out string value)
    {
        value = claims.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.String ? element.GetString() ?? "" : "";
        return value.Length != 0;
    }

    private static bool Number(JsonElement claims, string name, out long value)
    {
        value = 0;
        return claims.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out value);
    }
}
