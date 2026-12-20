using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;

namespace TerraScale.Hosting;

public sealed partial class AppAuth
{
    private const int MaxGeneration = 1_000_000_000;
    private static readonly AuthProtocolError InvalidRefresh = new(400, "invalid_grant", "The refresh token is invalid, expired, revoked or already used.");

    private readonly record struct RefreshClaims(string GrantId, int Generation);

    public async ValueTask<HostingResult> LogoutAsync(AppKey key, string token, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(token);
        var session = await identity.ResolveSessionAsync(key, token, ct);
        if (session is HostingError failure)
        {
            return failure;
        }

        if (session is AppSession current)
        {
            var ended = await grants.RevokeSessionAsync(key, current.User.Id, current.SessionId, keepOffline: false, ct);
            if (ended is HostingError revokeFailure)
            {
                return revokeFailure;
            }

            var loggedOut = await identity.LogoutAsync(key, token, ct);
            if (loggedOut is HostingSuccess && ended is EndedGrants list)
            {
                await NotifyAsync(key, current.User.Id, list.Items, ct);
            }

            return loggedOut;
        }

        return await identity.LogoutAsync(key, token, ct);
    }

    private async ValueTask<AuthClaimsOutcome> RefreshAsync(AppKeyRing ring, AuthenticatedClient client, IFormCollection form, CancellationToken ct)
    {
        var key = ring.Key;
        if (ReadRefresh(key, form["refresh_token"].ToString()) is not { } refresh)
        {
            return InvalidRefresh;
        }

        var found = await grants.GetAsync(key, refresh.GrantId, ct);
        if (found is not AuthGrant grant)
        {
            return found switch
            {
                HostingError => Unavailable,
                NoAuthGrant or AuthGrant => InvalidRefresh,
            };
        }

        if (grant.ClientId != client.Id || refresh.Generation < grant.Data.Generation)
        {
            return await RevokedRefreshAsync(grant.Id, ct);
        }

        var now = time.GetUtcNow().ToUnixTimeSeconds();
        if (grant.State != AppAuthGrants.ActiveState || refresh.Generation != grant.Data.Generation
            || grant.Data.RefreshUntil <= now || grant.Data.IdleUntil <= now || grant.ExpiresAt <= now)
        {
            return InvalidRefresh;
        }

        var scope = grant.Data.Scope;
        if (form.TryGetValue("scope", out var requested) && requested.ToString() is { Length: > 0 } narrowed)
        {
            var granted = grant.Data.Scope.Split(' ');
            var asked = narrowed.Split(' ', StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal).ToArray();
            if (!asked.Contains("openid", StringComparer.Ordinal) || !asked.All(item => granted.Contains(item, StringComparer.Ordinal)))
            {
                return new AuthProtocolError(400, "invalid_scope", "Request openid plus scopes from the original grant.");
            }

            scope = string.Join(' ', granted.Where(item => asked.Contains(item, StringComparer.Ordinal)));
        }

        var alive = await AliveAsync(key, grant, ct);
        if (alive is not AppSession session)
        {
            return alive switch
            {
                HostingError => Unavailable,
                AppSignedOut or AppSession => await RevokedRefreshAsync(grant.Id, ct),
            };
        }

        var rotated = grant with
        {
            Data = grant.Data with { Generation = grant.Data.Generation + 1, IdleUntil = Math.Min(now + grant.Data.RefreshIdle, grant.Data.RefreshUntil) },
        };
        return await grants.MoveAsync(rotated, AppAuthGrants.ActiveState, Expiry(now, rotated.Data), ct) switch
        {
            HostingSuccess => Issue(ring, rotated, session.User, now, scope),
            HostingError { Code: "app_conflict" } => await RevokedRefreshAsync(grant.Id, ct),
            HostingError => Unavailable,
        };
    }

    private async ValueTask<AppSessionResult> AliveAsync(AppKey key, AuthGrant grant, CancellationToken ct) =>
        grant.Data.Offline
            ? await identity.CheckAccountAsync(key, grant.Data.Account, grant.UserId, grant.Data.Session, ct)
            : await identity.CheckSessionAsync(key, grant.Data.Account, grant.UserId, grant.Data.Session, ct);

    private async ValueTask<AuthClaimsOutcome> RevokedRefreshAsync(string grantId, CancellationToken ct) =>
        await grants.RevokeAsync(grantId, ct) switch
        {
            HostingSuccess => InvalidRefresh,
            HostingError => Unavailable,
        };

    private static long Expiry(long now, AuthGrantData data) =>
        Math.Max(now + AccessSeconds, Math.Min(now + data.RefreshIdle, data.RefreshUntil));

    private string RefreshToken(AppKey key, string grantId, int generation)
    {
        var body = grantId + "." + generation.ToString(CultureInfo.InvariantCulture);
        return body + "." + Base64Url.EncodeToString(keys.Mac(key, "refresh", body));
    }

    private RefreshClaims? ReadRefresh(AppKey key, string? token)
    {
        if (token is not { Length: > 34 and <= 120 } || token.Split('.') is not [var grantId, var counter, var signature]
            || grantId.Length != 32 || !grantId.All(char.IsAsciiHexDigitLower)
            || !int.TryParse(counter, NumberStyles.None, CultureInfo.InvariantCulture, out var generation)
            || generation is < 1 or > MaxGeneration || counter != generation.ToString(CultureInfo.InvariantCulture))
        {
            return null;
        }

        var expected = keys.Mac(key, "refresh", grantId + "." + counter);
        Span<byte> presented = stackalloc byte[64];
        return Base64Url.TryDecodeFromChars(signature, presented, out var written) && written == expected.Length
            && CryptographicOperations.FixedTimeEquals(presented[..written], expected)
                ? new RefreshClaims(grantId, generation)
                : null;
    }
}
