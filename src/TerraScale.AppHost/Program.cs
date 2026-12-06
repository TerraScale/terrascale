using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using TerraScale.AppHost;

using var shutdown = new CancellationTokenSource();
using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);
using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);

var timeProvider = TimeProvider.System;
var options = AppHostOptions.Parse(args);
var layout = LocalCluster.Plan(options.WanLatency);
var exitCode = 1;
var nodesExited = false;
var hostStarted = false;
IReadOnlyList<NodeProcess> nodeProcesses = [];
try
{
    exitCode = await RunAsync();
}
catch (OperationCanceledException) when (shutdown.IsCancellationRequested)
{
    Console.Error.WriteLine("apphost: shutdown requested, cluster torn down");
    exitCode = 130;
}
finally
{
    var removed = await LocalCluster.DeleteRootAsync(layout, timeProvider);
    var trackedNodes = nodeProcesses.Select(static p => p.Node).Distinct(StringComparer.Ordinal).Count();
    var trackedAll = !hostStarted || trackedNodes >= layout.Nodes.Count;
    if (!trackedAll)
    {
        Console.Error.WriteLine($"teardown: only {trackedNodes} of {layout.Nodes.Count} distinct node(s) were tracked, exit cannot be confirmed");
        nodesExited = false;
    }

    Console.WriteLine($"teardown: {nodeProcesses.Count} node process(es) {(nodesExited ? "exited" : "NOT confirmed exited")}, {layout.RootDirectory} {(removed ? "removed" : "NOT removed")}");
    if (exitCode == 0 && !(removed && nodesExited))
    {
        exitCode = 1;
    }
}

return exitCode;

async Task<int> RunAsync()
{
    await using var proxy = new WanLatencyProxy(layout.WanRoutes, timeProvider);
    proxy.Start();
    await using var app = LocalCluster.Build(layout, options);
    var notifications = app.Services.GetRequiredService<ResourceNotificationService>();
    var tracker = new NodeProcessTracker(notifications, layout.Nodes.Select(static node => node.Node));
    try
    {
        hostStarted = true;
        await app.RunAsync(shutdown.Token);
        return 0;
    }
    finally
    {
        await tracker.DisposeAsync();
        nodeProcesses = tracker.Snapshot();
        nodesExited = await LocalCluster.AwaitNodeExitAsync(nodeProcesses, timeProvider);
    }
}

void Stop(PosixSignalContext context)
{
    context.Cancel = true;
    shutdown.Cancel();
}
