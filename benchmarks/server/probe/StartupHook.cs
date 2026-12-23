using System.Globalization;
using System.Net.Sockets;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text;

internal static partial class StartupHook
{
    private const string SocketVariable = "TS_BENCH_PROBE_SOCKET";
    private const long PerfEventOpen = 298;
    private const uint HardwareInstructions = 1;
    private const int AttributeSize = 128;
    private const ulong InheritExcludeKernelAndHypervisor = (1UL << 1) | (1UL << 5) | (1UL << 6);

    private static readonly List<int> Counters = [];

    public static void Initialize()
    {
        if (Environment.GetEnvironmentVariable(SocketVariable) is not { Length: > 0 } path)
        {
            return;
        }

        Environment.SetEnvironmentVariable(SocketVariable, null);
        OpenCounters();
        new Thread(() => Serve(path)) { IsBackground = true, Name = "bench-probe" }.Start();
    }

    [LibraryImport("libc", EntryPoint = "syscall", SetLastError = true)]
    private static unsafe partial long Syscall(long number, void* attribute, int pid, int cpu, int group, ulong flags);

    [LibraryImport("libc", EntryPoint = "read", SetLastError = true)]
    private static unsafe partial nint Read(int descriptor, void* buffer, nuint count);

    private static unsafe void OpenCounters()
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            return;
        }

        string[] units = ["cpu_core", "cpu_atom"];
        var types = units
            .Select(static unit => $"/sys/bus/event_source/devices/{unit}/type")
            .Where(File.Exists)
            .Select(static file => ulong.Parse(File.ReadAllText(file).AsSpan().Trim(), CultureInfo.InvariantCulture))
            .DefaultIfEmpty(0UL)
            .ToArray();
        var attribute = stackalloc byte[AttributeSize];
        foreach (var task in Directory.GetDirectories("/proc/self/task"))
        {
            var thread = int.Parse(Path.GetFileName(task.AsSpan()), CultureInfo.InvariantCulture);
            foreach (var type in types)
            {
                new Span<byte>(attribute, AttributeSize).Clear();
                *(uint*)(attribute + 4) = AttributeSize;
                *(ulong*)(attribute + 8) = (type << 32) | HardwareInstructions;
                *(ulong*)(attribute + 40) = InheritExcludeKernelAndHypervisor;
                var descriptor = Syscall(PerfEventOpen, attribute, thread, -1, -1, 0);
                if (descriptor >= 0)
                {
                    Counters.Add((int)descriptor);
                }
            }
        }
    }

    private static unsafe long ReadInstructions()
    {
        var total = 0L;
        foreach (var descriptor in Counters)
        {
            long value;
            if (Read(descriptor, &value, sizeof(long)) == sizeof(long))
            {
                total += value;
            }
        }

        return total;
    }

    private static void Serve(string path)
    {
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(path));
        listener.Listen(1);
        var command = new byte[1];
        while (true)
        {
            using var client = listener.Accept();
            while (client.Receive(command) == 1)
            {
                if (command[0] == (byte)'c')
                {
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
                    GC.WaitForPendingFinalizers();
                    GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
                }

                client.Send(Encoding.UTF8.GetBytes(Snapshot()));
            }
        }
    }

    private static string Snapshot()
    {
        var instructions = ReadInstructions();
        var usage = Environment.CpuUsage;
        return string.Create(
            CultureInfo.InvariantCulture,
            $$"""{"instructions":{{instructions}},"allocated":{{GC.GetTotalAllocatedBytes(precise: true)}},"gen0":{{GC.CollectionCount(0)}},"gen1":{{GC.CollectionCount(1)}},"gen2":{{GC.CollectionCount(2)}},"pauseMs":{{GC.GetTotalPauseDuration().TotalMilliseconds:F3}},"heap":{{GC.GetTotalMemory(false)}},"userMs":{{usage.UserTime.TotalMilliseconds:F3}},"systemMs":{{usage.PrivilegedTime.TotalMilliseconds:F3}},"contention":{{Monitor.LockContentionCount}},"jitted":{{JitInfo.GetCompiledMethodCount()}},"serverGc":{{(GCSettings.IsServerGC ? "true" : "false")}}}""") + "\n";
    }
}
