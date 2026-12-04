using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace TerraScale.AppHost;

internal sealed record ClusterLayout(
    string RootDirectory,
    string MasterKey,
    string PeerSecret,
    IReadOnlyList<RegionNode> Nodes,
    IReadOnlyList<WanRoute> WanRoutes,
    int ReplicationIntervalMs)
{
    public RegionNode this[string node] => Nodes.First(n => string.Equals(n.Node, node, StringComparison.Ordinal));
}

internal sealed record PeerFileEntry(string Node, string Region, string Url);

internal static class LocalCluster
{
    public const int ReplicationIntervalMs = 500;

    private const string ServerProject = "../TerraScale.Server/TerraScale.Server.csproj";

    private static readonly TimeSpan NodeStopTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan AppStopTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ProcessExitTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ProcessPollInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan DeleteSettleDelay = TimeSpan.FromMilliseconds(250);
    private const int DeleteAttempts = 8;

    public static ClusterLayout Plan(bool wanLatency)
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"terrascale-aspire-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6))}")).FullName;
        try
        {
            return Plan(root, wanLatency);
        }
        catch
        {
            Directory.Delete(root, recursive: true);
            throw;
        }
    }

    private static ClusterLayout Plan(string root, bool wanLatency)
    {
        var ports = AllocatePorts(RegionTopology.Specs.Count * (wanLatency ? RegionTopology.Specs.Count : 1));
        var nodes = new List<RegionNode>(RegionTopology.Specs.Count);
        for (var i = 0; i < RegionTopology.Specs.Count; i++)
        {
            var spec = RegionTopology.Specs[i];
            var dataDirectory = Directory.CreateDirectory(Path.Combine(root, spec.Node)).FullName;
            nodes.Add(new RegionNode(spec, ports[i], dataDirectory));
        }

        var routes = new List<WanRoute>();
        if (wanLatency)
        {
            var next = RegionTopology.Specs.Count;
            foreach (var from in nodes)
            {
                foreach (var to in nodes)
                {
                    if (!ReferenceEquals(from, to))
                    {
                        routes.Add(new WanRoute(from.Node, to.Node, ports[next++], to.ApiPort, RegionTopology.OneWay(from.Region, to.Region)));
                    }
                }
            }
        }

        var layout = new ClusterLayout(
            root,
            $"aspire-master-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24))}",
            $"aspire-peer-{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24))}",
            nodes,
            routes,
            ReplicationIntervalMs);
        WritePeerFiles(layout);
        return layout;
    }

    public static string PeersFile(ClusterLayout layout, RegionNode node) =>
        layout.WanRoutes.Count == 0
            ? Path.Combine(layout.RootDirectory, "peers.json")
            : Path.Combine(layout.RootDirectory, $"peers.{node.Node}.json");

    public static DistributedApplication Build(ClusterLayout layout, AppHostOptions options)
    {
        var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions
        {
            Args = [.. options.AspireArgs],
            DisableDashboard = options.Prove,
        });
        if (options.Prove)
        {
            builder.Services.AddLogging(static logging =>
            {
                logging.SetMinimumLevel(LogLevel.Warning);
                logging.AddFilter("Microsoft.Extensions.Diagnostics.HealthChecks", LogLevel.None);
            });
        }

        foreach (var node in layout.Nodes)
        {
            builder.AddDotnetProject(node.Node, ServerProject, static project => project.ExcludeLaunchProfile = true)
                .WithEnvironment("TS_PORT", node.ApiPort.ToString(CultureInfo.InvariantCulture))
                .WithEnvironment("TS_DATA_DIR", node.DataDirectory)
                .WithEnvironment("TS_REGION", node.Region)
                .WithEnvironment("TS_NODE", node.Node)
                .WithEnvironment("TS_PUBLIC_URL", node.ApiUrl.ToString().TrimEnd('/'))
                .WithEnvironment("TS_MASTER_KEY", layout.MasterKey)
                .WithEnvironment("TS_PEER_SECRET", layout.PeerSecret)
                .WithEnvironment("TS_PEERS_FILE", PeersFile(layout, node))
                .WithEnvironment("TS_REPLICATION_INTERVAL_MS", layout.ReplicationIntervalMs.ToString(CultureInfo.InvariantCulture))
                .WithEnvironment("DOTNET_NOLOGO", "1")
                .WithHttpEndpoint(port: node.ApiPort, targetPort: node.ApiPort, name: "http", isProxied: false)
                .WithHttpHealthCheck("/ready", endpointName: "http");
        }

        return builder.Build();
    }

    public static async Task StopNodesAsync(DistributedApplication app, ClusterLayout layout, TimeProvider timeProvider)
    {
        var commands = app.Services.GetRequiredService<ResourceCommandService>();
        var notifications = app.Services.GetRequiredService<ResourceNotificationService>();
        await Task.WhenAll(layout.Nodes.Select(node => StopNodeAsync(commands, notifications, node.Node, timeProvider)));
    }

    public static async Task StopAppAsync(DistributedApplication app, TimeProvider timeProvider)
    {
        using var timeout = new CancellationTokenSource(AppStopTimeout, timeProvider);
        try
        {
            await app.StopAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            Console.Error.WriteLine($"teardown: Aspire host did not stop within {AppStopTimeout.TotalSeconds:0}s");
        }
    }

    public static async Task<bool> AwaitNodeExitAsync(IReadOnlyList<NodeProcess> processes, TimeProvider timeProvider)
    {
        if (await WaitForExitAsync(processes, ProcessExitTimeout, timeProvider))
        {
            return true;
        }

        foreach (var process in processes.Where(NodeProcessTracker.IsAlive))
        {
            Console.Error.WriteLine($"teardown: {process.Node} pid {process.Pid} outlived Aspire shutdown, killing it");
            NodeProcessTracker.Kill(process);
        }

        return await WaitForExitAsync(processes, ProcessExitTimeout, timeProvider);
    }

    public static async Task<bool> DeleteRootAsync(ClusterLayout layout, TimeProvider timeProvider)
    {
        for (var attempt = 1; attempt <= DeleteAttempts; attempt++)
        {
            try
            {
                if (Directory.Exists(layout.RootDirectory))
                {
                    Directory.Delete(layout.RootDirectory, recursive: true);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"teardown: delete attempt {attempt} of {layout.RootDirectory} failed: {error.Message}");
            }

            await Task.Delay(DeleteSettleDelay * attempt, timeProvider);
            if (!Directory.Exists(layout.RootDirectory))
            {
                return true;
            }
        }

        Console.Error.WriteLine($"teardown: {layout.RootDirectory} still exists after {DeleteAttempts} attempts");
        return false;
    }

    private static async Task StopNodeAsync(ResourceCommandService commands, ResourceNotificationService notifications, string node, TimeProvider timeProvider)
    {
        if (notifications.TryGetCurrentState(node, out var current) && current.Snapshot.State?.Text is { } state && KnownResourceStates.TerminalStates.Contains(state))
        {
            return;
        }

        using var timeout = new CancellationTokenSource(NodeStopTimeout, timeProvider);
        try
        {
            var result = await commands.ExecuteCommandAsync(node, KnownResourceCommands.StopCommand, timeout.Token);
            if (!result.Success)
            {
                Console.Error.WriteLine($"teardown: stop {node} failed: {result.Message}");
                return;
            }

            await notifications.WaitForResourceAsync(node, KnownResourceStates.TerminalStates, timeout.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            Console.Error.WriteLine($"teardown: {node} did not reach a terminal state within {NodeStopTimeout.TotalSeconds:0}s");
        }
    }

    private static async Task<bool> WaitForExitAsync(IReadOnlyList<NodeProcess> processes, TimeSpan timeout, TimeProvider timeProvider)
    {
        var started = timeProvider.GetTimestamp();
        while (processes.Any(NodeProcessTracker.IsAlive))
        {
            if (timeProvider.GetElapsedTime(started) >= timeout)
            {
                return false;
            }

            await Task.Delay(ProcessPollInterval, timeProvider);
        }

        return true;
    }

    private static void WritePeerFiles(ClusterLayout layout)
    {
        if (layout.WanRoutes.Count == 0)
        {
            var shared = layout.Nodes.Select(static n => new PeerFileEntry(n.Node, n.Region, n.ApiUrl.ToString().TrimEnd('/'))).ToList();
            File.WriteAllText(PeersFile(layout, layout.Nodes[0]), JsonSerializer.Serialize(shared, AppHostJsonContext.Default.ListPeerFileEntry));
            return;
        }

        foreach (var node in layout.Nodes)
        {
            var entries = layout.WanRoutes
                .Where(route => string.Equals(route.FromNode, node.Node, StringComparison.Ordinal))
                .Select(route => new PeerFileEntry(route.ToNode, layout[route.ToNode].Region, $"http://127.0.0.1:{route.ListenPort.ToString(CultureInfo.InvariantCulture)}"))
                .ToList();
            File.WriteAllText(PeersFile(layout, node), JsonSerializer.Serialize(entries, AppHostJsonContext.Default.ListPeerFileEntry));
        }
    }

    private static int[] AllocatePorts(int count)
    {
        var listeners = new List<TcpListener>(count);
        var ports = new int[count];
        try
        {
            for (var i = 0; i < count; i++)
            {
                var listener = new TcpListener(IPAddress.Loopback, 0);
                listeners.Add(listener);
                listener.Start();
                ports[i] = ((IPEndPoint)listener.LocalEndpoint).Port;
            }

            return ports;
        }
        finally
        {
            foreach (var listener in listeners)
            {
                listener.Stop();
            }
        }
    }
}
