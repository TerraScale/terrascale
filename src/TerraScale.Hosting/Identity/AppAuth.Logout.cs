using System.Security.Cryptography;

namespace TerraScale.Hosting;

public sealed record AppAuthLogoutDelivery(string Uri, string LogoutToken)
{
    public override string ToString() => nameof(AppAuthLogoutDelivery);
}

public interface IAppAuthLogoutSink
{
    void Enqueue(AppAuthLogoutDelivery delivery);
}

internal sealed class DiscardedAppAuthLogouts : IAppAuthLogoutSink
{
    public void Enqueue(AppAuthLogoutDelivery delivery)
    {
    }
}

public sealed partial class AppAuth
{
    public const string LogoutTokenType = "logout+jwt";
    public const string LogoutEvent = "http://schemas.openid.net/event/backchannel-logout";
    private const int LogoutSeconds = 120;

    private async ValueTask NotifyAsync(AppKey key, string userId, IReadOnlyList<EndedGrant> ended, CancellationToken ct)
    {
        if (ended.Count == 0 || await keys.RingAsync(key, ct) is not AppKeyRing ring)
        {
            return;
        }

        foreach (var group in ended.Distinct().GroupBy(static item => item.ClientId, StringComparer.Ordinal))
        {
            if (await clients.LoadAsync(key, group.Key, ct) is not StoredAuthClient { Client.BackchannelLogoutUri: { } uri })
            {
                continue;
            }

            foreach (var item in group)
            {
                logouts.Enqueue(new AppAuthLogoutDelivery(uri, LogoutToken(ring, group.Key, userId, item.Session)));
            }
        }
    }

    private string LogoutToken(AppKeyRing ring, string clientId, string userId, string session)
    {
        var now = time.GetUtcNow().ToUnixTimeSeconds();
        return keys.Sign(ring, LogoutTokenType, new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["iss"] = Issuer(ring.Key),
            ["aud"] = clientId,
            ["iat"] = now,
            ["exp"] = now + LogoutSeconds,
            ["jti"] = RandomNumberGenerator.GetHexString(32, lowercase: true),
            ["sub"] = userId,
            ["sid"] = session,
            ["events"] = new Dictionary<string, object>(StringComparer.Ordinal) { [LogoutEvent] = new Dictionary<string, object>() },
        });
    }
}
