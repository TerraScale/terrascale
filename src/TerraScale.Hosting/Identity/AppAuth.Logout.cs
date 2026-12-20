namespace TerraScale.Hosting;

public sealed record AppAuthLogoutDelivery(Uri Uri, string LogoutToken)
{
    public override string ToString() => nameof(AppAuthLogoutDelivery);
}

public sealed record AppAuthLogoutSkipped;

public readonly union AppAuthLogoutPrepared(AppAuthLogoutDelivery, AppAuthLogoutSkipped, HostingError);

public sealed partial class AppAuth
{
    public const string LogoutTokenType = "logout+jwt";
    public const string LogoutEvent = "http://schemas.openid.net/event/backchannel-logout";
    private const int LogoutSeconds = 120;

    public async ValueTask<AppAuthLogoutPrepared> PrepareLogoutAsync(PendingLogout pending, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(pending);
        var stored = await clients.LoadAsync(pending.Key, pending.ClientId, ct);
        if (stored is not StoredAuthClient { Client.BackchannelLogoutUri: { Length: > 0 } uri })
        {
            return stored switch
            {
                StoredAuthClient or HostingError { Status: 404 } => new AppAuthLogoutSkipped(),
                HostingError error => error,
            };
        }

        return await keys.RingAsync(pending.Key, ct) switch
        {
            AppKeyRing ring => new AppAuthLogoutDelivery(new Uri(uri), LogoutToken(ring, pending)),
            HostingError error => error,
        };
    }

    public async ValueTask SessionsEndedAsync(AppKey key, string userId, IReadOnlyList<string> sessions, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sessions);
        foreach (var session in sessions)
        {
            if (await grants.RevokeSessionAsync(key, userId, session, keepOffline: true, ct) is EndedGrants ended)
            {
                await NotifyAsync(key, userId, ended.Items, ct);
            }
        }
    }

    private async ValueTask NotifyAsync(AppKey key, string userId, IReadOnlyList<EndedGrant> ended, CancellationToken ct)
    {
        var queued = false;
        foreach (var item in ended.Distinct())
        {
            if (await clients.LoadAsync(key, item.ClientId, ct) is StoredAuthClient { Client.BackchannelLogoutUri: { Length: > 0 } })
            {
                queued |= await logouts.AddAsync(key, item.ClientId, userId, item.Session, ct) is HostingSuccess;
            }
        }

        if (queued)
        {
            signal.Wake();
        }
    }

    private string LogoutToken(AppKeyRing ring, PendingLogout pending)
    {
        var now = time.GetUtcNow().ToUnixTimeSeconds();
        return keys.Sign(ring, LogoutTokenType, new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["iss"] = Issuer(ring.Key),
            ["aud"] = pending.ClientId,
            ["iat"] = now,
            ["exp"] = now + LogoutSeconds,
            ["jti"] = pending.Id,
            ["sub"] = pending.UserId,
            ["sid"] = pending.Sid,
            ["events"] = new Dictionary<string, object>(StringComparer.Ordinal) { [LogoutEvent] = new Dictionary<string, object>() },
        });
    }
}
