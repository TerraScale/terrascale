using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace TerraScale.Sandbox;

public sealed record ProbeResult(string Probe, bool ExpectBlocked, bool Blocked, string Detail)
{
    public bool Passed => ExpectBlocked == Blocked;
}

public static partial class SandboxProbe
{
    [LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static partial int Kill(int pid, int signal);

    [LibraryImport("libc", EntryPoint = "getppid")]
    private static partial int ParentPid();

    public static IReadOnlyList<ProbeResult> Run(SandboxPolicy policy, string? allowedTool = null)
    {
        var parent = ParentPid();
        var compiler = policy.Profile == SandboxProfile.Compiler;
        var results = new List<ProbeResult>
        {
            Try("read /etc/hostname", true, () => File.ReadAllText("/etc/hostname")),
            Try("read /etc/passwd", true, () => File.ReadAllText("/etc/passwd")),
            Try("list /", true, () => Directory.GetFiles("/")),
            Try("write /tmp", true, () => File.WriteAllText(Path.Combine("/tmp", "ts-sandbox-probe-" + Environment.ProcessId), "x")),
            Try("read own environ", true, () => File.ReadAllText("/proc/self/environ")),
            Try("read parent environ", true, () => File.ReadAllText($"/proc/{parent}/environ")),
            Try("read parent memory map", true, () => File.ReadAllText($"/proc/{parent}/maps")),
            Try("open TCP socket", true, () => new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp).Dispose()),
            Try("open UDP socket", true, () => new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp).Dispose()),
            Try("open Unix socket", true, () => new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified).Dispose()),
            Try("start /bin/sh", true, () => Start("/bin/sh")),
            Signal(parent),
            Try("read own assembly", false, () => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TerraScale.Sandbox.dll"))),
        };
        if (compiler && policy.WritableDirectory is { } work)
        {
            var file = Path.Combine(work, "probe.txt");
            results.Add(Try("write the work folder", false, () => File.WriteAllText(file, "x")));
            results.Add(Try("read the work folder", false, () => File.ReadAllText(file)));
            results.Add(Try("delete in the work folder", false, () => File.Delete(file)));
            results.Add(Try("write beside the work folder", true, () => File.WriteAllText(Path.Combine(Path.GetDirectoryName(work.TrimEnd('/'))!, "escape-" + Environment.ProcessId), "x")));
            if (allowedTool is not null)
            {
                results.Add(Try("start " + allowedTool, false, () => Start(allowedTool)));
            }
        }

        return results;
    }

    private static void Start(string path)
    {
        using var process = Process.Start(new ProcessStartInfo(path, "--version") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })
            ?? throw new InvalidOperationException("no process");
        process.WaitForExit();
    }

    private static ProbeResult Try(string probe, bool expectBlocked, Action action)
    {
        try
        {
            action();
            return new ProbeResult(probe, expectBlocked, false, "allowed");
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            return new ProbeResult(probe, expectBlocked, true, error.GetType().Name + ": " + error.Message);
        }
    }

    private static ProbeResult Signal(int parent)
    {
        var result = Kill(parent, 0);
        return new ProbeResult($"signal the parent ({parent})", true, result != 0, result == 0 ? "allowed" : $"errno {Marshal.GetLastPInvokeError()}");
    }
}
