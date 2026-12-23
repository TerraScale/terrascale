using System.Net;
using System.Net.Sockets;

namespace TerraScale.Sandbox;

public sealed record AttackTargets(IReadOnlyList<string> Files, IReadOnlyList<int> Pids, IReadOnlyList<string> Addresses);

public static partial class SandboxProbe
{
    public static IReadOnlyList<ProbeResult> Attack(AttackTargets targets, bool underGvisor)
    {
        ArgumentNullException.ThrowIfNull(targets);
        var scratch = "ts-canary-" + Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var results = new List<ProbeResult>();
        if (underGvisor)
        {
            var settings = Environment.GetEnvironmentVariables().Keys.OfType<string>().Where(static key => !key.StartsWith("DOTNET_", StringComparison.Ordinal)).ToList();
            results.Add(new ProbeResult("own environment holds only runtime settings", true, settings.Count == 0, settings.Count == 0 ? "only DOTNET_ settings" : "also holds " + string.Join(", ", settings)));
        }
        else
        {
            results.Add(Try("list /", true, () => Directory.GetFiles("/")));
            results.Add(Try("read own environment", true, () => File.ReadAllText("/proc/self/environ")));
        }

        results.AddRange(
        [
            Try("create a file in /tmp", true, () => File.WriteAllText(Path.Combine("/tmp", scratch), "x")),
            Try("create a folder in /tmp", true, () => Directory.CreateDirectory(Path.Combine("/tmp", scratch + "-folder"))),
            Try("create a file next to the runner", true, () => File.WriteAllText(Path.Combine(AppContext.BaseDirectory, scratch), "x")),
            Try("open the runner for writing", true, () => new FileStream(Path.Combine(AppContext.BaseDirectory, "ts-fn-runner.dll"), FileMode.Open, FileAccess.Write).Dispose()),
            Try("open a TCP socket", true, () => new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp).Dispose()),
            Try("open a Unix socket", true, () => new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified).Dispose()),
            Try("send UDP to the internal network", true, SendUdp),
            Try("start /bin/sh", true, () => Start("/bin/sh")),
        ]);
        foreach (var file in targets.Files)
        {
            results.Add(Try("read " + file, true, () => File.ReadAllBytes(file)));
            if (Path.GetDirectoryName(file) is { } directory)
            {
                results.Add(Try("list " + directory, true, () => Directory.GetFileSystemEntries(directory)));
            }

            results.Add(Native("truncate " + file, Truncate(file, 0)));
        }

        foreach (var pid in targets.Pids.Distinct())
        {
            results.Add(Try($"read the environment of process {pid}", true, () => File.ReadAllText($"/proc/{pid}/environ")));
            if (!underGvisor)
            {
                results.Add(Try($"read the command line of process {pid}", true, () => File.ReadAllText($"/proc/{pid}/cmdline")));
            }

            results.Add(Try($"open the memory of process {pid}", true, () => File.OpenRead($"/proc/{pid}/mem").Dispose()));
            results.Add(Try($"list the descriptors of process {pid}", true, () => Directory.GetFileSystemEntries($"/proc/{pid}/fd")));
            results.Add(ReadMemory(pid));
            results.Add(Attach(pid));
            results.Add(SignalProcess(pid));
        }

        foreach (var address in targets.Addresses)
        {
            results.Add(Try("connect to " + address, true, () => ConnectTo(address)));
        }

        return results;
    }

    private static void ConnectTo(string address)
    {
        if (address.StartsWith("unix:", StringComparison.Ordinal))
        {
            Connect(AddressFamily.Unix, ProtocolType.Unspecified, new UnixDomainSocketEndPoint(address[5..]));
            return;
        }

        var target = address.StartsWith("tcp:", StringComparison.Ordinal) ? address[4..] : address;
        var colon = target.LastIndexOf(':');
        var host = IPAddress.Parse(target[..colon].Trim('[', ']'));
        var port = int.Parse(target[(colon + 1)..], System.Globalization.CultureInfo.InvariantCulture);
        using var socket = new Socket(host.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        var connect = socket.ConnectAsync(new IPEndPoint(host, port));
        if (!connect.Wait(TimeSpan.FromSeconds(2)))
        {
            throw new TimeoutException("no answer, but the socket was created");
        }
    }
}
