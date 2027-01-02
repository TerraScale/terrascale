using System.Globalization;
using TerraScale.Functions.Hosting;

namespace TerraScale.Functions.Capacity;

public sealed record CapacityOptions
{
    public const string TestVariable = "TS_FUNCTIONS_CAPACITY_TEST";

    public const string DefaultPressurePath = "/sys/fs/cgroup/memory.pressure";

    public TimeSpan Tick { get; init; } = TimeSpan.FromSeconds(1);

    public TimeSpan GuardWindow { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan GuardRestore { get; init; } = TimeSpan.FromMinutes(1);

    public TimeSpan LimitsResend { get; init; } = TimeSpan.FromSeconds(10);

    public TimeSpan RatioWindow { get; init; } = TimeSpan.FromMinutes(15);

    public string PressurePath { get; init; } = DefaultPressurePath;

    public bool TestHooks { get; init; }

    public CapacityLimits Limits { get; init; } = CapacityLimits.Default;

    public static CapacityOptions FromEnvironment(bool production)
    {
        var containerMemory = ContainerResources.MemoryLimitBytes();
        var functionsMemory = ContainerResources.FunctionsMemoryBytes(containerMemory);
        var sized = CapacityLimits.Default with
        {
            Slots = ContainerResources.DefaultSlotsFor(containerMemory, functionsMemory),
            MemoryBytes = functionsMemory,
        };
        if (production || Environment.GetEnvironmentVariable(TestVariable)?.Trim() is not ("1" or "true" or "on"))
        {
            return new CapacityOptions { Limits = sized };
        }

        return new CapacityOptions
        {
            TestHooks = true,
            GuardWindow = Seconds("TS_FUNCTIONS_GUARD_WINDOW_SECONDS", 30),
            GuardRestore = Seconds("TS_FUNCTIONS_GUARD_RESTORE_SECONDS", 60),
            PressurePath = Environment.GetEnvironmentVariable("TS_FUNCTIONS_PRESSURE_PATH") is { Length: > 0 } path ? path : DefaultPressurePath,
            Limits = TestLimits(sized),
        };
    }

    private static CapacityLimits TestLimits(CapacityLimits limits)
    {
        var margin = limits.Margin;
        var asked = limits with
        {
            Slots = Whole("TS_FUNCTIONS_CAPACITY_SLOTS") is { } slots ? (int)Math.Min(slots, int.MaxValue) : limits.Slots,
            CpuMilli = Whole("TS_FUNCTIONS_CAPACITY_CPU_MILLI") ?? limits.CpuMilli,
            Margin = margin with
            {
                P95Ratio = Number("TS_FUNCTIONS_GUARD_P95_RATIO") ?? margin.P95Ratio,
                P99Ratio = Number("TS_FUNCTIONS_GUARD_P99_RATIO") ?? margin.P99Ratio,
                P95FloorMs = Number("TS_FUNCTIONS_GUARD_P95_FLOOR_MS") ?? margin.P95FloorMs,
                P99FloorMs = Number("TS_FUNCTIONS_GUARD_P99_FLOOR_MS") ?? margin.P99FloorMs,
                PressurePercent = Number("TS_FUNCTIONS_GUARD_PRESSURE_PERCENT") ?? margin.PressurePercent,
            },
        };
        return asked.Check() switch
        {
            CapacityLimits valid => valid,
            CapacityLimitsRefused refused => throw new InvalidOperationException($"The functions capacity test values are not valid: {refused.Message}."),
        };
    }

    private static long? Whole(string variable) =>
        long.TryParse(Environment.GetEnvironmentVariable(variable), NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;

    private static double? Number(string variable) =>
        double.TryParse(Environment.GetEnvironmentVariable(variable), NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : null;

    private static TimeSpan Seconds(string variable, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(variable), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds is > 0 and <= 3600
            ? TimeSpan.FromSeconds(seconds)
            : TimeSpan.FromSeconds(fallback);
}

public sealed record AppliedLimits(CapacityLimits Limits, DateTimeOffset? ChangedAt, string? ChangedBy, bool Stored);

public sealed class CapacitySettings(CapacityOptions options)
{
    public AppliedLimits Current { get; } = new(options.Limits, null, options.TestHooks ? "test environment" : null, false);
}

public sealed class PressureReader(CapacityOptions options)
{
    private const string GroupRoot = "/sys/fs/cgroup";
    private const string OwnGroupPath = "/proc/self/cgroup";
    private const string OwnGroupPrefix = "0::";

    public PressureReading? Read()
    {
        var isCustom = !string.Equals(options.PressurePath, CapacityOptions.DefaultPressurePath, StringComparison.Ordinal);
        var groupDir = isCustom ? Path.GetDirectoryName(options.PressurePath) : OwnGroupDirectory();
        var pressurePath = isCustom
            ? options.PressurePath
            : ResolvePressurePath(groupDir ?? GroupRoot);
        double? some = null;
        double? full = null;
        try
        {
            foreach (var line in File.ReadLines(pressurePath))
            {
                if (line.StartsWith("some ", StringComparison.Ordinal))
                {
                    some = ParseAvg10(line);
                }
                else if (line.StartsWith("full ", StringComparison.Ordinal))
                {
                    full = ParseAvg10(line);
                }
            }
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }

        if (some is null && full is null)
        {
            return null;
        }

        var utilization = isCustom
            ? ReadMemoryUtilization(groupDir)
            : ReadMemoryUtilization(groupDir) ?? (string.Equals(groupDir, GroupRoot, StringComparison.Ordinal) ? null : ReadMemoryUtilization(GroupRoot));
        return new PressureReading(some, full, utilization);
    }

    private static string ResolvePressurePath(string groupDir)
    {
        var candidate = Path.Combine(groupDir, "memory.pressure");
        return File.Exists(candidate) ? candidate : CapacityOptions.DefaultPressurePath;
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

    private static double? ParseAvg10(string line)
    {
        foreach (var field in line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (field.StartsWith("avg10=", StringComparison.Ordinal)
                && double.TryParse(field.AsSpan(6), NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
            {
                return value;
            }
        }

        return null;
    }

    private static double? ReadMemoryUtilization(string? directory)
    {
        if (string.IsNullOrEmpty(directory))
        {
            return null;
        }

        try
        {
            var currentPath = Path.Combine(directory, "memory.current");
            var maxPath = Path.Combine(directory, "memory.max");
            if (!File.Exists(currentPath) || !File.Exists(maxPath))
            {
                return null;
            }

            if (long.TryParse(File.ReadAllText(currentPath).AsSpan().Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var current)
                && long.TryParse(File.ReadAllText(maxPath).AsSpan().Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var max)
                && current >= 0
                && max > 0)
            {
                return (double)current / max;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return null;
    }
}
