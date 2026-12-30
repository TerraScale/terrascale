using System.Net;
using Microsoft.Extensions.DependencyInjection.Extensions;
using TerraScale.Functions.Hosting;
using TerraScale.Functions.Capacity;
using TerraScale.Server.Features.Functions.Api;
using TerraScale.Server.Features.Functions.Egress;
using TerraScale.Server.Features.Functions.History;
using TerraScale.Server.Features.Functions.Host;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Functions;

public static class FunctionsApiRegistration
{
    public const string TestHostsVariable = "TS_FUNCTIONS_EGRESS_TEST_HOSTS";
    public const string TestEndpointsVariable = "TS_FUNCTIONS_EGRESS_TEST_ENDPOINTS";
    public const string DenyCidrsVariable = "TS_FUNCTIONS_DENY_CIDRS";

    public static IServiceCollection AddTerraScaleFunctionsApi(this IServiceCollection services, ServerConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var settings = services.LastOrDefault(static descriptor => descriptor.ServiceType == typeof(FunctionsSettings))?.ImplementationInstance as FunctionsSettings
            ?? throw new InvalidOperationException("AddTerraScaleFunctions must run before AddTerraScaleFunctionsApi.");
        var httpSettings = FunctionsHttpSettings.FromEnvironment();
        services.TryAddSingleton(httpSettings);
        services.TryAddSingleton(Policy(config, httpSettings));
        services.TryAddSingleton(static provider =>
        {
            var discovery = provider.GetRequiredService<PeerDiscovery>();
            var server = provider.GetRequiredService<ServerConfig>();
            var policy = provider.GetRequiredService<EgressPolicy>();
            var deniedCidrs = ParseCidrs(Environment.GetEnvironmentVariable(DenyCidrsVariable));
            var ownIps = LocalInterfaceIps();
            var resolved = new OwnHostAddressCache(policy.DeniedHosts);
            return new GuardedFetch(policy, () => DeniedNetworks(server, discovery, deniedCidrs, ownIps, resolved.Current()));
        });
        services.TryAddSingleton<FunctionStore>();
        services.TryAddSingleton<HistoryStore>();
        services.TryAddSingleton<HistoryPeerClient>();
        services.TryAddSingleton<FunctionHistory>();
        services.TryAddSingleton<FunctionArtifacts>();
        services.TryAddSingleton<FunctionEngines>();
        services.TryAddSingleton<FunctionPreparation>();
        services.TryAddSingleton<FunctionService>();
        services.TryAddSingleton<FunctionDeployments>();
        services.TryAddSingleton<FunctionSecrets>();
        services.TryAddSingleton<FunctionEgress>();
        services.TryAddSingleton<HostServices>();
        services.TryAddSingleton<FunctionInvoker>();
        services.TryAddSingleton<FunctionIdempotency>();
        services.TryAddSingleton<FunctionScheduleClaimService>();
        services.TryAddSingleton<FunctionsAccess>();
        services.TryAddSingleton<FunctionPlacement>();
        services.TryAddSingleton<FunctionsView>();
        services.TryAddSingleton<EnvironmentsView>();
        services.TryAddSingleton(static provider => new FunctionsKillSwitch(provider.GetRequiredService<ServerConfig>().DataDirectory));
        services.TryAddSingleton<FunctionAbuseControl>();
        services.TryAddSingleton<HistoryWorker>();
        if (settings.Enabled)
        {
            services.AddSingleton<IServerInitializer>(static provider => provider.GetRequiredService<FunctionStore>());
            services.AddHostedService(static provider => provider.GetRequiredService<FunctionPreparation>());
            services.AddHostedService(static provider => provider.GetRequiredService<HistoryWorker>());
            services.AddHostedService(static provider => provider.GetRequiredService<FunctionAbuseControl>());
            services.AddHostedService<FunctionQueueWorker>();
            services.AddHostedService<FunctionScheduleWorker>();
        }

        FunctionsRouting.Register(services);
        return services;
    }

    private static EgressPolicy Policy(ServerConfig config, FunctionsHttpSettings httpSettings)
    {
        var deniedHosts = OwnHosts(config, httpSettings);
        return config.IsProduction
            ? EgressPolicy.Production with { DeniedHosts = deniedHosts }
            : TestPolicy(deniedHosts);
    }

    public static EgressPolicy TestPolicy(IReadOnlyList<string>? deniedHosts = null)
    {
        var hosts = new Dictionary<string, IPAddress>(StringComparer.OrdinalIgnoreCase);
        var sequences = new Dictionary<string, IReadOnlyList<IPAddress>>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in Split(Environment.GetEnvironmentVariable(TestHostsVariable)))
        {
            if (pair.Split('=', 2) is [var name, var address])
            {
                if (address.Contains('|', StringComparison.Ordinal))
                {
                    var items = address.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Select(static item => IPAddress.TryParse(item, out var ip) ? ip : null)
                        .OfType<IPAddress>()
                        .ToList();
                    if (items.Count > 0)
                    {
                        sequences[name] = items;
                    }
                }
                else if (IPAddress.TryParse(address, out var ip))
                {
                    hosts[name] = ip;
                }
            }
        }

        var endpoints = new HashSet<IPEndPoint>();
        foreach (var value in Split(Environment.GetEnvironmentVariable(TestEndpointsVariable)))
        {
            if (IPEndPoint.TryParse(value, out var endpoint))
            {
                endpoints.Add(endpoint);
            }
        }

        return EgressPolicy.Production with
        {
            TestHosts = hosts,
            TestHostSequences = sequences,
            TestEndpoints = endpoints,
            DeniedHosts = deniedHosts ?? [],
        };
    }

    private static List<string> OwnHosts(ServerConfig config, FunctionsHttpSettings httpSettings)
    {
        var hosts = new List<string>();
        if (Uri.TryCreate(config.PublicUrl, UriKind.Absolute, out var publicUri))
        {
            var host = publicUri.IdnHost.TrimEnd('.');
            if (host.Length > 0 && !IPAddress.TryParse(host.Trim('[', ']'), out _))
            {
                hosts.Add(host);
            }
        }

        if (httpSettings.Domain is { Length: > 0 } domain && !hosts.Contains(domain, StringComparer.OrdinalIgnoreCase))
        {
            hosts.Add(domain);
        }

        return hosts;
    }

    private static string[] Split(string? value) =>
        value?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];

    private static List<(IPAddress Network, int Prefix)> ParseCidrs(string? raw)
    {
        var networks = new List<(IPAddress, int)>();
        foreach (var entry in Split(raw))
        {
            if (entry.Split('/', 2) is [var addr, var prefixText]
                && IPAddress.TryParse(addr, out var network)
                && int.TryParse(prefixText, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var prefix))
            {
                var max = network.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? 128 : 32;
                networks.Add((network, Math.Clamp(prefix, 0, max)));
            }
            else if (IPAddress.TryParse(entry, out var single))
            {
                networks.Add((single, single.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? 128 : 32));
            }
        }

        return networks;
    }

    private static List<(IPAddress Network, int Prefix)> LocalInterfaceIps()
    {
        var networks = new List<(IPAddress, int)>();
        try
        {
            foreach (var iface in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                foreach (var unicast in iface.GetIPProperties().UnicastAddresses)
                {
                    var ip = unicast.Address;
                    networks.Add((ip, ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? 128 : 32));
                }
            }
        }
        catch (System.Net.NetworkInformation.NetworkInformationException)
        {
        }

        return networks;
    }

    public static List<(IPAddress Network, int Prefix)> DeniedNetworks(
        ServerConfig config,
        PeerDiscovery discovery,
        IReadOnlyList<(IPAddress Network, int Prefix)> extra,
        IReadOnlyList<(IPAddress Network, int Prefix)> ownIps,
        IReadOnlyList<(IPAddress Network, int Prefix)> resolvedOwnHosts)
    {
        var networks = PeerNetworks(discovery, config.PublicUrl);
        networks.AddRange(extra);
        networks.AddRange(ownIps);
        networks.AddRange(resolvedOwnHosts);
        if (Uri.TryCreate(config.PublicUrl, UriKind.Absolute, out var publicUri) && IPAddress.TryParse(publicUri.IdnHost.Trim('[', ']'), out var publicIp))
        {
            networks.Add((publicIp, publicIp.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? 128 : 32));
        }

        return networks;
    }

    private sealed class OwnHostAddressCache(IReadOnlyList<string> hosts)
    {
        private static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(5);
        private readonly Lock gate = new();
        private IReadOnlyList<(IPAddress Network, int Prefix)> cached = [];
        private long refreshedAt;
        private int refreshing;

        public IReadOnlyList<(IPAddress Network, int Prefix)> Current()
        {
            if (hosts.Count == 0)
            {
                return [];
            }

            var now = Environment.TickCount64;
            if ((Volatile.Read(ref refreshedAt) == 0 || TimeSpan.FromMilliseconds(now - Volatile.Read(ref refreshedAt)) >= RefreshInterval)
                && Interlocked.CompareExchange(ref refreshing, 1, 0) == 0)
            {
                _ = Task.Run(RefreshAsync);
            }

            lock (gate)
            {
                return cached;
            }
        }

        private async Task RefreshAsync()
        {
            try
            {
                var found = new List<(IPAddress Network, int Prefix)>();
                foreach (var host in hosts)
                {
                    try
                    {
                        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                        foreach (var ip in await Dns.GetHostAddressesAsync(host, timeout.Token).ConfigureAwait(false))
                        {
                            found.Add((ip, ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? 128 : 32));
                        }
                    }
                    catch (Exception error) when (error is System.Net.Sockets.SocketException or OperationCanceledException)
                    {
                    }
                }

                if (found.Count > 0)
                {
                    lock (gate)
                    {
                        cached = found;
                    }
                }

                Volatile.Write(ref refreshedAt, Environment.TickCount64);
            }
            finally
            {
                Volatile.Write(ref refreshing, 0);
            }
        }
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<PeerDiscovery, NetworkCache> NetworkCaches = new();

    public static List<(IPAddress Network, int Prefix)> PeerNetworks(PeerDiscovery discovery, string? publicUrl = null)
    {
        var cache = NetworkCaches.GetOrCreateValue(discovery);
        lock (cache.Gate)
        {
            publicUrl ??= cache.PublicUrl;
            var version = discovery.Version;
            var now = TimeProvider.System.GetUtcNow();
            if (cache.Version == version && cache.PublicUrl == publicUrl && cache.Expires > now)
            {
                return [.. cache.Networks];
            }

            var addresses = new HashSet<IPAddress>();
            try
            {
                foreach (var adapter in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                {
                    foreach (var local in adapter.GetIPProperties().UnicastAddresses)
                    {
                        addresses.Add(local.Address);
                    }
                }

                foreach (var peer in discovery.GetPeers())
                {
                    AddAddresses(peer.Url, addresses);
                }

                if (!string.IsNullOrEmpty(publicUrl))
                {
                    AddAddresses(publicUrl, addresses);
                }

                cache.Networks = [];
                foreach (var address in addresses)
                {
                    var ip = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
                    cache.Networks.Add((ip, ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? 128 : 32));
                }
            }
            catch (Exception ex) when (ex is System.Net.Sockets.SocketException or System.Net.NetworkInformation.NetworkInformationException or ArgumentException)
            {
                cache.Networks = [(IPAddress.Any, 0), (IPAddress.IPv6Any, 0)];
            }

            cache.Version = version;
            cache.PublicUrl = publicUrl;
            cache.Expires = now.AddSeconds(15);
            return [.. cache.Networks];
        }
    }

    private static void AddAddresses(string url, HashSet<IPAddress> addresses)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return;
        }

        if (IPAddress.TryParse(uri.IdnHost, out var literal))
        {
            addresses.Add(literal);
            return;
        }

        addresses.UnionWith(Dns.GetHostAddresses(uri.IdnHost));
    }

    private sealed class NetworkCache
    {
        public Lock Gate { get; } = new();
        public long Version { get; set; }
        public string? PublicUrl { get; set; }
        public DateTimeOffset Expires { get; set; }
        public List<(IPAddress Network, int Prefix)> Networks { get; set; } = [];
    }
}
