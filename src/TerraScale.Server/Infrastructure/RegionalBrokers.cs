using System.Text.Json;
using NATS.Client.Core;

namespace TerraScale.Server.Infrastructure;

internal static class RegionalBrokers
{
    internal static NatsOpts Configure(string value, string region)
    {
        var options = NatsOpts.Default with
        {
            Name = "terrascale",
            ReconnectWaitMin = TimeSpan.FromMilliseconds(80),
            ReconnectJitter = TimeSpan.FromMilliseconds(80),
            ReconnectWaitMax = TimeSpan.FromSeconds(2),
            PingInterval = TimeSpan.FromSeconds(5),
        };
        if (value.AsSpan().TrimStart() is not ['{', ..])
        {
            return options with { Url = value };
        }

        const string invalid = "The broker map must include this region and distinct NATS endpoints with matching authentication.";
        try
        {
            using var map = JsonDocument.Parse(value);
            var regions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var servers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            string? first = null;
            string? credentials = null;
            string? scheme = null;
            var other = new List<string>();
            foreach (var entry in map.RootElement.EnumerateObject())
            {
                if (string.IsNullOrWhiteSpace(entry.Name) || !regions.Add(entry.Name)
                    || entry.Value.ValueKind != JsonValueKind.String || entry.Value.GetString() is not { Length: > 0 } url
                    || url.Contains(',') || !Uri.TryCreate(url, UriKind.Absolute, out var address)
                    || address.Scheme is not ("nats" or "tls") || address.Host.Length == 0 || address.Port is < 1
                    || address.AbsolutePath is not ("" or "/") || address.Query.Length != 0 || address.Fragment.Length != 0
                    || !servers.Add(address.Authority) || (scheme ??= address.Scheme) != address.Scheme
                    || (credentials ??= address.UserInfo) != address.UserInfo)
                {
                    throw new InvalidOperationException(invalid);
                }

                if (string.Equals(entry.Name, region, StringComparison.OrdinalIgnoreCase)) { first = url; }
                else { other.Add(url); }
            }
            if (first is null) { throw new InvalidOperationException(invalid); }
            other.Insert(0, first);
            return options with
            {
                Url = string.Join(',', other),
                NoRandomize = true,
            };
        }
        catch (JsonException)
        {
            throw new InvalidOperationException(invalid);
        }
    }
}
