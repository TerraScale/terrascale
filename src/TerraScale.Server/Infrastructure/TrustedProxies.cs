using System.Net;
using Microsoft.AspNetCore.HttpOverrides;

namespace TerraScale.Server.Infrastructure;

public sealed class TrustedProxies
{
    public const string VariableName = "TS_TRUSTED_PROXIES";

    private static readonly string[] DefaultNetworks =
    [
        "127.0.0.0/8",
        "::1/128",
        "10.0.0.0/8",
        "172.16.0.0/12",
        "192.168.0.0/16",
        "fc00::/7",
        "100.64.0.0/10",
    ];

    private TrustedProxies(bool trustAll, IReadOnlyList<System.Net.IPNetwork> networks, IReadOnlyList<IPAddress> proxies)
    {
        TrustAll = trustAll;
        Networks = networks;
        Proxies = proxies;
    }

    public bool TrustAll { get; }

    public IReadOnlyList<System.Net.IPNetwork> Networks { get; }

    public IReadOnlyList<IPAddress> Proxies { get; }

    public static TrustedProxies FromEnvironment() => Parse(System.Environment.GetEnvironmentVariable(VariableName));

    public static TrustedProxies Parse(string? configured)
    {
        var extra = (configured ?? string.Empty).Trim();
        if (string.Equals(extra, "*", StringComparison.Ordinal))
        {
            return new TrustedProxies(true, [], []);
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

        return new TrustedProxies(false, networks, proxies);
    }

    public void Apply(ForwardedHeadersOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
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
