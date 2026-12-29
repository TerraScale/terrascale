using System.Globalization;

namespace TerraScale.Functions.Hosting;

public static class ContainerResources
{
    public const string MemoryLimitVariable = "TS_MEMORY_LIMIT_MB";
    public const string FunctionsMemoryVariable = "TS_FUNCTIONS_MEMORY_MIB";
    public const long BytesPerMebibyte = 1L << 20;
    public const long MinFunctionsMemoryBytes = 64L * BytesPerMebibyte;
    public const long MaxFunctionsMemoryBytes = 512L * BytesPerMebibyte;
    public const long LauncherReserveBytes = 64L * BytesPerMebibyte;
    public const long SmallContainerBytes = 4L * 1024 * BytesPerMebibyte;
    public const long RunnerSlotBytes = 104L * BytesPerMebibyte;
    public const long RunnerBudgetStepBytes = 96L * BytesPerMebibyte;

    private const string GroupRoot = "/sys/fs/cgroup";
    private const string OwnGroupPath = "/proc/self/cgroup";
    private const string OwnGroupPrefix = "0::";

    public static long MemoryLimitBytes()
    {
        if (long.TryParse(Environment.GetEnvironmentVariable(MemoryLimitVariable), NumberStyles.None, CultureInfo.InvariantCulture, out var megabytes) && megabytes > 0)
        {
            return megabytes * BytesPerMebibyte;
        }

        return CgroupMemoryLimit() ?? GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
    }

    public static long FunctionsMemoryBytes(long containerBytes)
    {
        var safeContainer = containerBytes > 0 ? containerBytes : 2048L * BytesPerMebibyte;
        var cap = Math.Clamp(safeContainer / 2, MinFunctionsMemoryBytes, MaxFunctionsMemoryBytes);
        if (long.TryParse(Environment.GetEnvironmentVariable(FunctionsMemoryVariable), NumberStyles.None, CultureInfo.InvariantCulture, out var mib) && mib > 0)
        {
            return Math.Clamp(mib * BytesPerMebibyte, MinFunctionsMemoryBytes, cap);
        }

        return Math.Clamp(safeContainer / 4, MinFunctionsMemoryBytes, MaxFunctionsMemoryBytes);
    }

    public static long LauncherMemoryBytes(long functionsMemoryBytes) =>
        Math.Max(MinFunctionsMemoryBytes, functionsMemoryBytes - LauncherReserveBytes);

    public static int MaxRunnersFor(long functionsMemoryBytes) =>
        Math.Clamp((int)(functionsMemoryBytes / RunnerBudgetStepBytes), 2, 8);

    public static int DefaultSlotsFor(long containerBytes, long functionsMemoryBytes) =>
        containerBytes > 0 && containerBytes <= SmallContainerBytes
            ? Math.Clamp((int)(functionsMemoryBytes / RunnerSlotBytes), 2, 4)
            : Math.Clamp((int)(functionsMemoryBytes / RunnerBudgetStepBytes) + 3, 2, 8);

    public static long ArtifactCacheBytes(long containerBytes)
    {
        var safeContainer = containerBytes > 0 ? containerBytes : 2048L * BytesPerMebibyte;
        return Math.Clamp(safeContainer / 64, 8L * BytesPerMebibyte, 64L * BytesPerMebibyte);
    }

    public static int PreparedMaxCount(long containerBytes)
    {
        var safeContainer = containerBytes > 0 ? containerBytes : 2048L * BytesPerMebibyte;
        return Math.Clamp((int)(safeContainer / (32L * BytesPerMebibyte)), 16, 128);
    }

    public static long PreparedMaxBytes(long containerBytes)
    {
        var safeContainer = containerBytes > 0 ? containerBytes : 2048L * BytesPerMebibyte;
        return Math.Clamp(safeContainer / 32, 8L * BytesPerMebibyte, 64L * BytesPerMebibyte);
    }

    public static long CpuCeilingMilli()
    {
        if (CgroupCpuMilli() is { } milli)
        {
            return milli;
        }

        return Math.Max(1, Environment.ProcessorCount) * 1000L;
    }

    private static string OwnGroupDirectory()
    {
        try
        {
            var own = File.Exists(OwnGroupPath)
                ? File.ReadLines(OwnGroupPath).FirstOrDefault(static line => line.StartsWith(OwnGroupPrefix, StringComparison.Ordinal))
                : null;
            return Path.Combine(GroupRoot, own?[OwnGroupPrefix.Length..].Trim('/') ?? string.Empty);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return GroupRoot;
        }
    }

    private static long? CgroupMemoryLimit() => ReadMemoryMax(OwnGroupDirectory()) ?? ReadMemoryMax(GroupRoot);

    private static long? ReadMemoryMax(string group)
    {
        try
        {
            var path = Path.Combine(group, "memory.max");
            return File.Exists(path)
                && long.TryParse(File.ReadAllText(path).AsSpan().Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var bytes)
                && bytes > 0
                    ? bytes
                    : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static long? CgroupCpuMilli() => ReadCpuMax(OwnGroupDirectory()) ?? ReadCpuMax(GroupRoot);

    private static long? ReadCpuMax(string group)
    {
        try
        {
            var path = Path.Combine(group, "cpu.max");
            if (!File.Exists(path))
            {
                return null;
            }

            var fields = File.ReadAllText(path).Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (fields.Length == 2
                && long.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var quota)
                && long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var period)
                && quota > 0 && period > 0)
            {
                return Math.Max(1, quota * 1000 / period);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return null;
    }
}
