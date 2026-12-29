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

    public static IServiceCollection AddTerraScaleFunctionsApi(this IServiceCollection services, ServerConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var settings = services.LastOrDefault(static descriptor => descriptor.ServiceType == typeof(FunctionsSettings))?.ImplementationInstance as FunctionsSettings
            ?? throw new InvalidOperationException("AddTerraScaleFunctions must run before AddTerraScaleFunctionsApi.");
        services.TryAddSingleton(FunctionsHttpSettings.FromEnvironment());
        services.TryAddSingleton(Policy(config.IsProduction));
        services.TryAddSingleton(static provider =>
        {
            var discovery = provider.GetRequiredService<PeerDiscovery>();
            var replication = provider.GetRequiredService<ReplicationConfig>();
            return new GuardedFetch(provider.GetRequiredService<EgressPolicy>(), () => PeerNetworks(discovery, replication.PublicUrl));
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
        services.TryAddSingleton<FunctionsAccess>();
        services.TryAddSingleton<FunctionPlacement>();
        services.TryAddSingleton<FunctionsView>();
        services.TryAddSingleton<EnvironmentsView>();
        services.TryAddSingleton<HistoryWorker>();
        if (settings.Enabled)
        {
            services.AddSingleton<IServerInitializer>(static provider => provider.GetRequiredService<FunctionStore>());
            services.AddHostedService(static provider => provider.GetRequiredService<FunctionPreparation>());
            services.AddHostedService(static provider => provider.GetRequiredService<HistoryWorker>());
        }
        else
        {
            FunctionsOffRouting.Register(services);
        }

        return services;
    }

    private static EgressPolicy Policy(bool production) => production ? EgressPolicy.Production : TestPolicy();

    public static EgressPolicy TestPolicy()
    {
        var hosts = new Dictionary<string, IPAddress>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in Split(Environment.GetEnvironmentVariable(TestHostsVariable)))
        {
            if (pair.Split('=', 2) is [var name, var address] && IPAddress.TryParse(address, out var ip))
            {
                hosts[name] = ip;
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

        return EgressPolicy.Production with { TestHosts = hosts, TestEndpoints = endpoints };
    }

    private static string[] Split(string? value) =>
        value?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];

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
