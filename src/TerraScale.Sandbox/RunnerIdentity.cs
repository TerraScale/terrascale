using System.Globalization;
using System.Runtime.InteropServices;

namespace TerraScale.Sandbox;

public static partial class RunnerIdentity
{
    private const uint CapabilityVersion3 = 0x20080522;
    private const int CapKill = 5;
    private const int CapSetGid = 6;
    private const int CapSetUid = 7;
    private const int PrCapAmbient = 47;
    private const int PrCapAmbientRaise = 2;
    private const int PrCapAmbientClearAll = 4;
    private const uint IdentityBits = (1u << CapSetGid) | (1u << CapSetUid);
    private const uint LauncherBits = IdentityBits | (1u << CapKill);
    private const int LimitProcesses = 6;
    private const int LimitFiles = 7;

    public const int MaxFiles = 128;
    public const int MaxThreads = 64;

    [StructLayout(LayoutKind.Sequential)]
    private struct CapabilityHeader
    {
        public uint Version;
        public int Pid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ResourceLimit
    {
        public ulong Current;
        public ulong Maximum;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CapabilityData
    {
        public uint Effective;
        public uint Permitted;
        public uint Inheritable;
    }

    public static bool CanAssign()
    {
        var header = new CapabilityHeader { Version = CapabilityVersion3 };
        var data = new CapabilityData[2];
        return CapGet(ref header, data) == 0 && (data[0].Permitted & LauncherBits) == LauncherBits && (data[0].Effective & (1u << CapKill)) != 0;
    }

    public static string? ShareWithChildren()
    {
        var header = new CapabilityHeader { Version = CapabilityVersion3 };
        var data = new CapabilityData[2];
        if (CapGet(ref header, data) != 0 || (data[0].Permitted & IdentityBits) != IdentityBits)
        {
            return "identity: the launcher has no CAP_SETUID and CAP_SETGID";
        }

        data[0].Inheritable |= IdentityBits;
        data[0].Effective |= IdentityBits;
        header.Version = CapabilityVersion3;
        if (CapSet(ref header, data) != 0)
        {
            return $"identity: capset failed (errno {Marshal.GetLastPInvokeError()})";
        }

        return Native.Prctl(PrCapAmbient, PrCapAmbientRaise, CapSetGid, 0, 0) == 0 && Native.Prctl(PrCapAmbient, PrCapAmbientRaise, CapSetUid, 0, 0) == 0
            ? null
            : $"identity: the ambient capabilities could not be raised (errno {Marshal.GetLastPInvokeError()})";
    }

    public static string? Assume(int uid, int gid)
    {
        if (uid <= 0 || gid <= 0)
        {
            return "identity: the runner uid and gid must be above 0";
        }

        if (SetGroups(0, 0) != 0)
        {
            return $"identity: setgroups failed (errno {Marshal.GetLastPInvokeError()})";
        }

        if (SetResGid((uint)gid, (uint)gid, (uint)gid) != 0)
        {
            return $"identity: setresgid failed (errno {Marshal.GetLastPInvokeError()})";
        }

        if (SetResUid((uint)uid, (uint)uid, (uint)uid) != 0)
        {
            return $"identity: setresuid failed (errno {Marshal.GetLastPInvokeError()})";
        }

        var header = new CapabilityHeader { Version = CapabilityVersion3 };
        if (CapSet(ref header, new CapabilityData[2]) != 0)
        {
            return $"identity: the capabilities could not be dropped (errno {Marshal.GetLastPInvokeError()})";
        }

        return Native.Prctl(PrCapAmbient, PrCapAmbientClearAll, 0, 0, 0) == 0 ? null : "identity: the ambient capabilities could not be cleared";
    }

    public static string? Limit(bool ownUid)
    {
        var files = new ResourceLimit { Current = MaxFiles, Maximum = MaxFiles };
        if (SetLimit(LimitFiles, ref files) != 0)
        {
            return $"identity: RLIMIT_NOFILE could not be set (errno {Marshal.GetLastPInvokeError()})";
        }

        var threads = new ResourceLimit { Current = MaxThreads, Maximum = MaxThreads };
        return !ownUid || SetLimit(LimitProcesses, ref threads) == 0 ? null : $"identity: RLIMIT_NPROC could not be set (errno {Marshal.GetLastPInvokeError()})";
    }

    public static string Execute(string path, IReadOnlyList<string> arguments, IReadOnlyList<string> environment)
    {
        var argv = Strings([path, .. arguments]);
        var envp = Strings(environment);
        try
        {
            _ = ExecVe(path, argv, envp);
            return $"identity: exec failed (errno {Marshal.GetLastPInvokeError()})";
        }
        finally
        {
            Free(argv);
            Free(envp);
        }
    }

    public static string? Verify(int uid, int gid)
    {
        string[] lines;
        try
        {
            lines = File.ReadAllLines("/proc/self/status");
        }
        catch (IOException error)
        {
            return "identity: /proc/self/status could not be read: " + error.Message;
        }

        string Field(string name) => lines.FirstOrDefault(line => line.StartsWith(name + ":", StringComparison.Ordinal))?[(name.Length + 1)..].Trim() ?? "";

        static bool All(string value, int expected) =>
            value.Split('\t', ' ', StringSplitOptions.RemoveEmptyEntries) is { Length: 4 } parts
            && parts.All(part => int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id == expected);

        if (!All(Field("Uid"), uid) || !All(Field("Gid"), gid))
        {
            return $"identity: the runner runs as uid {Field("Uid")} gid {Field("Gid")}, not {uid}:{gid}";
        }

        if (Field("Groups").Length > 0)
        {
            return "identity: the runner still has supplementary groups " + Field("Groups");
        }

        foreach (var set in new[] { "CapInh", "CapPrm", "CapEff", "CapAmb" })
        {
            if (!ulong.TryParse(Field(set), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var bits) || bits != 0)
            {
                return $"identity: the runner still holds capabilities ({set} {Field(set)})";
            }
        }

        return null;
    }

    public static int OwnerOf(int pid)
    {
        try
        {
            var line = File.ReadLines($"/proc/{pid}/status").FirstOrDefault(static line => line.StartsWith("Uid:", StringComparison.Ordinal));
            var parts = line?[4..].Split('\t', ' ', StringSplitOptions.RemoveEmptyEntries) ?? [];
            return parts.Length == 4 && parts.Distinct(StringComparer.Ordinal).Count() == 1 && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var uid) ? uid : -1;
        }
        catch (IOException)
        {
            return -1;
        }
        catch (UnauthorizedAccessException)
        {
            return -1;
        }
    }

    private static nint[] Strings(IReadOnlyList<string> values)
    {
        var pointers = new nint[values.Count + 1];
        for (var index = 0; index < values.Count; index++)
        {
            pointers[index] = Marshal.StringToCoTaskMemUTF8(values[index]);
        }

        return pointers;
    }

    private static void Free(nint[] pointers)
    {
        foreach (var pointer in pointers)
        {
            if (pointer != 0)
            {
                Marshal.FreeCoTaskMem(pointer);
            }
        }
    }

    [LibraryImport("libc", EntryPoint = "capget", SetLastError = true)]
    private static partial int CapGet(ref CapabilityHeader header, [Out] CapabilityData[] data);

    [LibraryImport("libc", EntryPoint = "capset", SetLastError = true)]
    private static partial int CapSet(ref CapabilityHeader header, CapabilityData[] data);

    [LibraryImport("libc", EntryPoint = "setrlimit", SetLastError = true)]
    private static partial int SetLimit(int resource, ref ResourceLimit limit);

    [LibraryImport("libc", EntryPoint = "setgroups", SetLastError = true)]
    private static partial int SetGroups(nuint size, nint list);

    [LibraryImport("libc", EntryPoint = "setresgid", SetLastError = true)]
    private static partial int SetResGid(uint real, uint effective, uint saved);

    [LibraryImport("libc", EntryPoint = "setresuid", SetLastError = true)]
    private static partial int SetResUid(uint real, uint effective, uint saved);

    [LibraryImport("libc", EntryPoint = "execve", SetLastError = true, StringMarshalling = StringMarshalling.Utf8)]
    private static partial int ExecVe(string path, nint[] argv, nint[] envp);
}
