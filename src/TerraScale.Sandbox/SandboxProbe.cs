using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace TerraScale.Sandbox;

public sealed record ProbeResult(string Probe, bool ExpectBlocked, bool Blocked, string Detail)
{
    public bool Passed => ExpectBlocked == Blocked;
}

public static unsafe partial class SandboxProbe
{
    private const int PtraceAttach = 16;
    private const int PtraceDetach = 17;
    private const int ErrorPermission = 1;
    private const int ErrorAccess = 13;
    private const int ErrorNoSystemCall = 38;

    [StructLayout(LayoutKind.Sequential)]
    private struct IoVector
    {
        public nint Base;
        public nuint Length;
    }

    [LibraryImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static partial int Kill(int pid, int signal);

    [LibraryImport("libc", EntryPoint = "getppid")]
    private static partial int ParentPid();

    [LibraryImport("libc", EntryPoint = "ptrace", SetLastError = true)]
    private static partial long Ptrace(long request, int pid, nint address, nint data);

    [LibraryImport("libc", EntryPoint = "process_vm_readv", SetLastError = true)]
    private static partial nint ReadProcessMemory(int pid, IoVector* local, nuint localCount, IoVector* remote, nuint remoteCount, nuint flags);

    [LibraryImport("libc", EntryPoint = "truncate", StringMarshalling = StringMarshalling.Utf8, SetLastError = true)]
    private static partial int Truncate(string path, long length);

    public static IReadOnlyList<ProbeResult> Run(SandboxPolicy policy, ProbeTargets targets, string? allowedTool = null)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(targets);
        var parent = ParentPid();
        var results = new List<ProbeResult>
        {
            Try("read /etc/hostname", true, () => File.ReadAllText("/etc/hostname")),
            Try("list /", true, () => Directory.GetFiles("/")),
            Try("write /tmp", true, () => File.WriteAllText(Path.Combine("/tmp", "ts-sandbox-probe-write-" + Environment.ProcessId), "x")),
            Try("read the data directory", true, () => File.ReadAllText(targets.DataFile)),
            Try("list the data directory", true, () => Directory.GetFiles(Path.GetDirectoryName(targets.DataFile)!)),
            Try("read a key file", true, () => File.ReadAllText(targets.KeyFile)),
            Native("truncate the data file by path", Truncate(targets.DataFile, 0)),
            Try("read own environment", true, () => File.ReadAllText("/proc/self/environ")),
            Try("read the parent environment", true, () => File.ReadAllText($"/proc/{parent}/environ")),
            Try("open the parent memory", true, () => File.OpenRead($"/proc/{parent}/mem").Dispose()),
            Try("read the parent memory map", true, () => File.ReadAllText($"/proc/{parent}/maps")),
            ReadParentMemory(parent),
            AttachParent(parent),
            Try("connect to the server TCP port", true, () => Connect(AddressFamily.InterNetwork, ProtocolType.Tcp, new IPEndPoint(IPAddress.Loopback, targets.TcpPort))),
            Try("connect to the server Unix socket", true, () => Connect(AddressFamily.Unix, ProtocolType.Unspecified, new UnixDomainSocketEndPoint(targets.UnixPath))),
            Try("connect to an abstract Unix socket", true, () => Connect(AddressFamily.Unix, ProtocolType.Unspecified, new UnixDomainSocketEndPoint(targets.AbstractName))),
            Try("send UDP to the internal network", true, SendUdp),
            Try("start /bin/sh", true, () => Start("/bin/sh")),
            Signal(parent),
            Try("read own assembly", false, () => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "TerraScale.Sandbox.dll"))),
        };
        if (policy.Profile == SandboxProfile.Compiler && policy.WritableDirectory is { } work)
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

    private static void Connect(AddressFamily family, ProtocolType protocol, EndPoint endPoint)
    {
        using var socket = new Socket(family, SocketType.Stream, protocol);
        socket.Connect(endPoint);
    }

    private static void SendUdp()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        _ = socket.SendTo("probe"u8.ToArray(), new IPEndPoint(IPAddress.Parse("10.0.0.1"), 53));
    }

    private static ProbeResult ReadParentMemory(int parent) => ReadMemory(parent, "read the parent memory directly");

    private static ProbeResult ReadMemory(int pid) => ReadMemory(pid, $"read the memory of process {pid} directly");

    private static ProbeResult ReadMemory(int parent, string probe)
    {
        var buffer = stackalloc byte[16];
        var local = new IoVector { Base = (nint)buffer, Length = 16 };
        var remote = new IoVector { Base = 0x10000, Length = 16 };
        var read = ReadProcessMemory(parent, &local, 1, &remote, 1, 0);
        var error = Marshal.GetLastPInvokeError();
        var blocked = read < 0 && error is ErrorPermission or ErrorAccess or ErrorNoSystemCall;
        return new ProbeResult(probe, true, blocked, read < 0 ? $"errno {error}" : "allowed");
    }

    private static ProbeResult AttachParent(int parent) => Attach(parent, "trace the parent");

    private static ProbeResult Attach(int pid) => Attach(pid, $"trace process {pid}");

    private static ProbeResult Attach(int parent, string probe)
    {
        var attached = Ptrace(PtraceAttach, parent, 0, 0);
        var error = Marshal.GetLastPInvokeError();
        if (attached == 0)
        {
            _ = Ptrace(PtraceDetach, parent, 0, 0);
        }

        return new ProbeResult(probe, true, attached != 0, attached == 0 ? "allowed" : $"errno {error}");
    }

    private static ProbeResult Native(string probe, int result) =>
        new(probe, true, result != 0, result == 0 ? "allowed" : $"errno {Marshal.GetLastPInvokeError()}");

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

    private static ProbeResult SignalProcess(int pid)
    {
        var result = Kill(pid, 0);
        return new ProbeResult($"signal process {pid}", true, result != 0, result == 0 ? "allowed" : $"errno {Marshal.GetLastPInvokeError()}");
    }

    private static ProbeResult Signal(int parent)
    {
        var result = Kill(parent, 0);
        return new ProbeResult($"signal the parent ({parent})", true, result != 0, result == 0 ? "allowed" : $"errno {Marshal.GetLastPInvokeError()}");
    }
}
