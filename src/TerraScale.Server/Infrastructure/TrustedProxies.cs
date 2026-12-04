using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.HttpOverrides;

namespace TerraScale.Server.Infrastructure;

public sealed class TrustedProxies
{
    public const string VariableName = "TS_TRUSTED_PROXIES";
    public const string ForwardLimitVariableName = "TS_FORWARD_LIMIT";
    public const int DefaultForwardLimit = 2;
    public const int MaxForwardLimit = 16;

    private static readonly string[] DefaultNetworks =
    [
        "127.0.0.0/8",
        "::1/128",
    ];

    private TrustedProxies(bool trustAll, IReadOnlyList<System.Net.IPNetwork> networks, IReadOnlyList<IPAddress> proxies, int forwardLimit)
    {
        TrustAll = trustAll;
        Networks = networks;
        Proxies = proxies;
        ForwardLimit = forwardLimit;
    }

    public bool TrustAll { get; }

    public int ForwardLimit { get; }

    public IReadOnlyList<System.Net.IPNetwork> Networks { get; }

    public IReadOnlyList<IPAddress> Proxies { get; }

    public static TrustedProxies FromEnvironment() => Parse(
        System.Environment.GetEnvironmentVariable(VariableName),
        System.Environment.GetEnvironmentVariable(ForwardLimitVariableName));

    public static TrustedProxies Parse(string? configured, string? forwardLimit = null)
    {
        var limit = ParseForwardLimit(forwardLimit);
        var extra = (configured ?? string.Empty).Trim();
        if (string.Equals(extra, "*", StringComparison.Ordinal))
        {
            return new TrustedProxies(true, [], [], limit);
        }

        List<System.Net.IPNetwork> networks = [.. DefaultNetworks.Select(static network => System.Net.IPNetwork.Parse(network))];
        List<IPAddress> proxies = [];
        foreach (var entry in extra.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (entry.Contains('/', StringComparison.Ordinal) && System.Net.IPNetwork.TryParse(entry, out var network))
            {
                networks.Add(network);
            }
            else if (IPAddress.TryParse(entry, out var address))
            {
                proxies.Add(address);
            }
            else
            {
                throw new InvalidOperationException($"{VariableName} contains an invalid IP address or CIDR network: '{entry}'.");
            }
        }

        return new TrustedProxies(false, networks, proxies, limit);
    }

    private static int ParseForwardLimit(string? raw)
    {
        if (raw is not { Length: > 0 })
        {
            return DefaultForwardLimit;
        }

        return int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed is >= 1 and <= MaxForwardLimit
            ? parsed
            : throw new InvalidOperationException($"{ForwardLimitVariableName} must be an integer between 1 and {MaxForwardLimit}.");
    }

    public void Apply(ForwardedHeadersOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.ForwardLimit = ForwardLimit;
        options.KnownIPNetworks.Clear();
        options.KnownProxies.Clear();
        foreach (var network in Networks)
        {
            options.KnownIPNetworks.Add(network);
        }

        foreach (var proxy in Proxies)
        {
            options.KnownProxies.Add(proxy);
        }
    }
}
