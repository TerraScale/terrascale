using System.Runtime.InteropServices;

namespace TerraScale.Sandbox;

public static partial class RunnerLimits
{
    private const int LimitFiles = 7;

    public const int MaxFiles = 128;
    public const int MaxThreads = 64;

    [StructLayout(LayoutKind.Sequential)]
    private struct ResourceLimit
    {
        public ulong Current;
        public ulong Maximum;
    }

    public static string? Apply()
    {
        var files = new ResourceLimit { Current = MaxFiles, Maximum = MaxFiles };
        return SetLimit(LimitFiles, ref files) == 0 ? null : $"limits: RLIMIT_NOFILE could not be set (errno {Marshal.GetLastPInvokeError()})";
    }

    [LibraryImport("libc", EntryPoint = "setrlimit", SetLastError = true)]
    private static partial int SetLimit(int resource, ref ResourceLimit limit);
}
