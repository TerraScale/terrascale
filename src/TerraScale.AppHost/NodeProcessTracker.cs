using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;

namespace TerraScale.AppHost;

internal readonly record struct NodeProcess(string Node, int Pid, DateTime StartTime);

internal sealed class NodeProcessTracker : IAsyncDisposable
{
    private const string PidProperty = "executable.pid";

    private readonly Lock _gate = new();
    private readonly Dictionary<(int Pid, DateTime StartTime), NodeProcess> _processes = [];
    private readonly HashSet<string> _nodes;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _watch;

    public NodeProcessTracker(ResourceNotificationService notifications, IEnumerable<string> nodes)
    {
        _nodes = new HashSet<string>(nodes, StringComparer.Ordinal);
        _watch = WatchAsync(notifications, _stop.Token);
    }

    public IReadOnlyList<NodeProcess> Snapshot()
    {
        lock (_gate)
        {
            return [.. _processes.Values];
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        await _watch;
        _stop.Dispose();
    }

    public static bool IsAlive(NodeProcess process)
    {
        using var live = Open(process.Pid, process.StartTime, out _);
        return live is not null;
    }

    public static void Kill(NodeProcess process)
    {
        using var live = Open(process.Pid, process.StartTime, out _);
        try
        {
            live?.Kill(entireProcessTree: true);
        }
        catch (Exception error) when (error is InvalidOperationException or Win32Exception)
        {
            Console.Error.WriteLine($"teardown: could not kill {process.Node} pid {process.Pid}: {error.Message}");
        }
    }

    private async Task WatchAsync(ResourceNotificationService notifications, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var update in notifications.WatchAsync(cancellationToken))
            {
                if (_nodes.Contains(update.Resource.Name))
                {
                    Record(update.Resource.Name, update.Snapshot);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private void Record(string node, CustomResourceSnapshot snapshot)
    {
        foreach (var property in snapshot.Properties)
        {
            if (string.Equals(property.Name, PidProperty, StringComparison.Ordinal) && TryParsePid(property.Value, out var pid))
            {
                Track(node, pid);
            }
        }
    }

    private void Track(string node, int pid)
    {
        using var live = Open(pid, null, out var startTime);
        if (live is null)
        {
            return;
        }

        lock (_gate)
        {
            _processes.TryAdd((pid, startTime), new NodeProcess(node, pid, startTime));
        }
    }

    private static Process? Open(int pid, DateTime? expectedStart, out DateTime startTime)
    {
        startTime = default;
        Process? live = null;
        try
        {
            live = Process.GetProcessById(pid);
            startTime = live.StartTime;
            if (!live.HasExited && (expectedStart is not { } start || startTime == start))
            {
                return live;
            }
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or Win32Exception)
        {
        }

        live?.Dispose();
        return null;
    }

    private static bool TryParsePid(object? value, out int pid)
    {
        pid = value is int number ? number
            : value is long wide && wide <= int.MaxValue ? (int)wide
            : value is string text && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed
            : 0;
        return pid > 0;
    }
}
